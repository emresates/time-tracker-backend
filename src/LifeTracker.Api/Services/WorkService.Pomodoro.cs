using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace LifeTracker.Api.Services;

/// <summary>Finished pomodoro sessions.</summary>
public sealed partial class WorkService
{
    public const long MaxPomodoroSeconds = 604_800;
    private static readonly TimeSpan MaxPomodoroSpan = TimeSpan.FromDays(7);
    private static readonly TimeSpan PomodoroClockSkew = TimeSpan.FromMinutes(5);

    public Task<Page<PomodoroSessionView>> PomodoroSessionsAsync(Guid user, PomodoroQuery query, CancellationToken ct)
    {
        var rows = Read<PomodoroSession>(user);
        if (query.From is { } from)
            rows = rows.Where(x => x.StartedAt >= from.ToUniversalTime());
        if (query.To is { } to)
            rows = rows.Where(x => x.StartedAt < to.ToUniversalTime());
        var ordered = rows.OrderBy(x => x.StartedAt);
        return PomodoroPageAsync(ordered, query, ct);
    }

    public Task<PomodoroSessionView> SavePomodoroSessionAsync(Guid user, Guid id, long version, PomodoroSessionInput input, CancellationToken ct) =>
        WriteAsync(user, () => ApplyPomodoroSessionAsync(user, id, version, input, ct), ct);

    /// <summary>
    /// Creating a session whose id was used before and deleted revives that row with a higher version, so an undone
    /// delete on a device converges on the same record everywhere.
    /// </summary>
    public async Task<PomodoroSessionView> ApplyPomodoroSessionAsync(Guid user, Guid id, long version, PomodoroSessionInput input, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var start = PostgresInstant(input.StartedAt);
        var end = PostgresInstant(input.EndedAt);
        if (start < DateTimeOffset.UnixEpoch || end <= start)
            throw ApiException.Invalid("EndedAt must be after StartedAt, and StartedAt after 1970.");
        if (end - start > MaxPomodoroSpan)
            throw ApiException.Invalid("A pomodoro session can span at most 7 days.");
        if (end > now + PomodoroClockSkew)
            throw ApiException.Invalid("EndedAt cannot be more than 5 minutes after the current server time.");
        if (input.FocusSeconds is < 0 or > MaxPomodoroSeconds || input.BreakSeconds is < 0 or > MaxPomodoroSeconds)
            throw ApiException.Invalid("FocusSeconds and BreakSeconds must be between 0 and 604800.");
        if (input.FocusSeconds + input.BreakSeconds > (end - start).Ticks / TimeSpan.TicksPerSecond + 60)
            throw ApiException.Invalid("FocusSeconds + BreakSeconds cannot exceed the session span by more than 60 seconds.");
        if (input.CompletedRounds is < 0 or > 1000 || input.InterruptedRounds is < 0 or > 1000)
            throw ApiException.Invalid("CompletedRounds and InterruptedRounds must be between 0 and 1000.");
        if (input.FocusMinutes is < 1 or > 180)
            throw ApiException.Invalid("FocusMinutes must be between 1 and 180.");
        if (input.ShortBreakMinutes is < 1 or > 60)
            throw ApiException.Invalid("ShortBreakMinutes must be between 1 and 60.");
        if (input.LongBreakMinutes is < 1 or > 120)
            throw ApiException.Invalid("LongBreakMinutes must be between 1 and 120.");
        await EnsureQuotaAsync<PomodoroSession>(user, version, ct);

        PomodoroSession row;
        var tombstone = version == 0 && id != Guid.Empty
            ? await db.Set<PomodoroSession>().SingleOrDefaultAsync(x => x.Id == id && x.UserId == user && x.DeletedAt != null, ct)
            : null;
        if (tombstone is not null)
        {
            row = tombstone;
            row.DeletedAt = null;
        }
        else
        {
            row = await LoadAsync(user, id, version, () => new PomodoroSession(), ct);
        }

        // Same activity rules as time entries: a task implies its project; archived links only if unchanged.
        var activity = await ValidateActivityAsync(user, new ActivityInput(input.ProjectId, input.ProjectTaskId, input.CategoryId, input.Description),
            row.ProjectId, row.ProjectTaskId, row.CategoryId, ct);
        row.ProjectId = activity.ProjectId;
        row.ProjectTaskId = activity.ProjectTaskId;
        row.CategoryId = activity.CategoryId;
        row.Description = activity.Description;
        row.StartedAt = start;
        row.EndedAt = end;
        row.FocusSeconds = input.FocusSeconds;
        row.BreakSeconds = input.BreakSeconds;
        row.CompletedRounds = input.CompletedRounds;
        row.InterruptedRounds = input.InterruptedRounds;
        row.FocusMinutes = input.FocusMinutes;
        row.ShortBreakMinutes = input.ShortBreakMinutes;
        row.LongBreakMinutes = input.LongBreakMinutes;
        db.RecordChange(row, () => PomodoroSessionView.From(row), now);
        return PomodoroSessionView.From(row);
    }

    private static async Task<Page<PomodoroSessionView>> PomodoroPageAsync(IOrderedQueryable<PomodoroSession> rows, PomodoroQuery query,
        CancellationToken ct)
    {
        var count = await rows.CountAsync(ct);
        var page = await rows.ThenBy(x => x.Id).Skip((query.PageNumber - 1) * query.PageSize).Take(query.PageSize).ToListAsync(ct);
        return new(page.Select(PomodoroSessionView.From).ToArray(), query.PageNumber, query.PageSize, count);
    }
}
