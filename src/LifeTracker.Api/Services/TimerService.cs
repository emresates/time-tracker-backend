using System.Text.Json;
using LifeTracker.Api.Authentication;
using LifeTracker.Api.Common;
using LifeTracker.Api.Data;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace LifeTracker.Api.Services;

public sealed class TimerService(AppDbContext db, WorkService work, TimeProvider clock)
{
    public async Task<TimerView?> ActiveAsync(Guid user, CancellationToken ct)
    {
        // One consistent snapshot for the timer row and its segments.
        await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var timer = await db.Timers.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user &&
            (x.Status == TimerStatus.Running || x.Status == TimerStatus.Paused), ct);
        if (timer is null)
            return null;
        var segments = await SegmentsAsync(timer.Id, ct);
        return View(timer, segments, clock.GetUtcNow());
    }

    public Task<TimerView> StartAsync(Guid user, Guid device, TimerStart request, CancellationToken ct) =>
        ExecuteAsync(user, device, request.MutationId, "timer.start", request,
            () => StartCoreAsync(user, request.Id, request.Activity, ct), ct);

    public Task<TimerView> RepeatAsync(Guid user, Guid device, TimerRepeat request, CancellationToken ct) =>
        ExecuteAsync(user, device, request.MutationId, "timer.repeat", request, async () =>
        {
            var entry = await work.GetAsync<TimeEntry, TimeEntryView>(user, request.TimeEntryId, TimeEntryView.From, ct);
            return await StartCoreAsync(user, request.Id, entry.Activity, ct);
        }, ct);

    public Task<TimerView> TransitionAsync(Guid user, Guid device, TimerCommand request, TimerStatus target, CancellationToken ct) =>
        ExecuteAsync(user, device, request.MutationId, "timer." + target, request,
            () => TransitionCoreAsync(user, request, target, ct), ct);

    public Task<TimerView> SwitchAsync(Guid user, Guid device, TimerSwitch request, CancellationToken ct) =>
        ExecuteAsync(user, device, request.MutationId, "timer.switch", request,
            () => SwitchCoreAsync(user, request, ct), ct);

    /// <summary>
    /// Stops the active session exactly like the stop command and starts the next one at the same instant, so the
    /// stopped entry ends where the new session begins. Both happen in the caller's single transaction.
    /// </summary>
    private async Task<TimerView> SwitchCoreAsync(Guid user, TimerSwitch request, CancellationToken ct)
    {
        if (request.NewId == Guid.Empty)
            throw ApiException.Invalid("NewId must be a non-empty UUID.");
        var timer = await db.Timers.SingleOrDefaultAsync(x => x.UserId == user && x.Id == request.Id, ct)
            ?? throw ApiException.Missing();
        if (timer.Version != request.Version)
            throw ApiException.Conflict("version_conflict", "Timer changed. Reload its current state.");
        if (timer.Status is not (TimerStatus.Running or TimerStatus.Paused))
            throw ApiException.Conflict("invalid_timer_transition", "Only an active timer can be switched.");

        var stopped = await TransitionCoreAsync(user, new TimerCommand(request.Id, request.MutationId, request.Version),
            TimerStatus.Stopped, ct);
        // The start checks below query the database, which must already see the stopped session.
        await db.SaveChangesAsync(ct);
        return await StartCoreAsync(user, request.NewId, request.Activity, ct, stopped.EndedAt!.Value);
    }

    private async Task<TimerView> StartCoreAsync(Guid user, Guid id, ActivityInput input, CancellationToken ct,
        DateTimeOffset? at = null)
    {
        if (id == Guid.Empty)
            throw ApiException.Invalid("Id must be a non-empty UUID.");
        if (await db.Timers.AnyAsync(x => x.UserId == user &&
            (x.Id == id || x.Status == TimerStatus.Running || x.Status == TimerStatus.Paused), ct))
            throw ApiException.Conflict("timer_conflict", "A timer is already active or this identifier has been used.");

        var activity = await work.ValidateActivityAsync(user, input, null, null, null, ct);
        // Stopping the timer creates a time entry.
        await work.EnsureQuotaAsync<TimeEntry>(user, 0, ct);
        var now = at ?? WorkService.PostgresInstant(clock.GetUtcNow());
        var timer = new TimerSession
        {
            Id = id, UserId = user, ProjectId = activity.ProjectId, ProjectTaskId = activity.ProjectTaskId,
            CategoryId = activity.CategoryId, Description = activity.Description, Tags = activity.Tags!,
            StartedAt = now, Status = TimerStatus.Running
        };
        var segment = new TimerSegment { TimerSessionId = id, StartedAt = now };
        db.Add(timer);
        db.Add(segment);
        db.RecordChange(timer, () => View(timer, [segment], now), now);
        return View(timer, [segment], now);
    }

    private async Task<TimerView> TransitionCoreAsync(Guid user, TimerCommand request, TimerStatus target, CancellationToken ct)
    {
        var timer = await db.Timers.SingleOrDefaultAsync(x => x.UserId == user && x.Id == request.Id, ct)
            ?? throw ApiException.Missing();
        var segments = await SegmentsAsync(timer.Id, ct);
        var last = segments[^1];
        var now = WorkService.PostgresInstant(clock.GetUtcNow());
        var lowerBound = last.EndedAt ?? last.StartedAt;
        if (now < lowerBound)
            now = lowerBound;

        if (timer.Status == TimerStatus.Stopped && target == TimerStatus.Stopped)
            return View(timer, segments, now);

        if (timer.Version != request.Version)
            throw ApiException.Conflict("version_conflict", "Timer changed. Reload its current state.");
        if (timer.Status is TimerStatus.Stopped or TimerStatus.Cancelled ||
            (target == TimerStatus.Running && timer.Status != TimerStatus.Paused) ||
            (target == TimerStatus.Paused && timer.Status != TimerStatus.Running))
            throw ApiException.Conflict("invalid_timer_transition", "This transition is invalid for the current timer status.");

        if (target == TimerStatus.Running)
        {
            var segment = new TimerSegment { TimerSessionId = timer.Id, StartedAt = now };
            db.Add(segment);
            segments.Add(segment);
        }
        else if (last.EndedAt is null)
        {
            last.EndedAt = now;
        }

        timer.Status = target;
        if (target is TimerStatus.Stopped or TimerStatus.Cancelled)
            timer.EndedAt = now;

        if (target == TimerStatus.Stopped)
        {
            var entry = new TimeEntry
            {
                Id = Guid.CreateVersion7(), UserId = user, ProjectId = timer.ProjectId, ProjectTaskId = timer.ProjectTaskId,
                CategoryId = timer.CategoryId, Description = timer.Description, Tags = timer.Tags,
                StartedAt = timer.StartedAt, EndedAt = now, DurationSeconds = Elapsed(segments, now),
                Source = TimeEntrySource.Timer
            };
            db.Add(entry);
            db.RecordChange(entry, () => TimeEntryView.From(entry), now);
            timer.TimeEntryId = entry.Id;
        }

        db.RecordChange(timer, () => View(timer, segments, now), now);
        return View(timer, segments, now);
    }

    private async Task<TimerView> ExecuteAsync<T>(Guid user, Guid device, Guid mutationId, string operation, T request,
        Func<Task<TimerView>> action, CancellationToken ct)
    {
        if (mutationId == Guid.Empty)
            throw ApiException.Invalid("MutationId must be a non-empty UUID.");

        var fingerprint = TokenIssuer.Hash(operation + ":" + JsonSerializer.Serialize(request, ApiJson.Options));
        await using var transaction = await db.BeginUserWriteAsync(user, ct);
        var previous = await db.MutationReceipts.FindAsync([user, mutationId], ct);
        if (previous is not null)
        {
            if (previous.Fingerprint != fingerprint || previous.DeviceId != device)
                throw ApiException.Conflict("mutation_id_reused", "MutationId has already been used for another request.");
            return JsonSerializer.Deserialize<TimerView>(previous.Result, ApiJson.Options)!;
        }

        var result = await action();
        db.MutationReceipts.Add(new MutationReceipt
        {
            UserId = user, DeviceId = device, MutationId = mutationId, Fingerprint = fingerprint,
            Result = JsonSerializer.Serialize(result, ApiJson.Options), CreatedAt = clock.GetUtcNow()
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    private Task<List<TimerSegment>> SegmentsAsync(Guid id, CancellationToken ct) =>
        db.TimerSegments.Where(x => x.TimerSessionId == id).OrderBy(x => x.StartedAt).ThenBy(x => x.EndedAt == null)
            .ThenBy(x => x.Id).ToListAsync(ct);

    private static TimerView View(TimerSession timer, List<TimerSegment> segments, DateTimeOffset now) =>
        new(timer.Id, new(timer.ProjectId, timer.ProjectTaskId, timer.CategoryId, timer.Description, timer.Tags),
            timer.Status, timer.StartedAt, timer.EndedAt, timer.TimeEntryId, timer.Version, Elapsed(segments, now),
            timer.Status == TimerStatus.Running ? segments[^1].StartedAt : null, now);

    private static long Elapsed(List<TimerSegment> segments, DateTimeOffset now) =>
        segments.Sum(x => Math.Max(0, ((x.EndedAt ?? now) - x.StartedAt).Ticks)) / TimeSpan.TicksPerSecond;
}
