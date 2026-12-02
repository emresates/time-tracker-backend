using System.Text.Json;
using LifeTracker.Api.Authentication;
using LifeTracker.Api.Common;
using LifeTracker.Api.Data;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using LifeTracker.Api.Validators;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LifeTracker.Api.Synchronization;

public sealed class SyncService(AppDbContext db, WorkService work, TimeProvider clock, ILogger<SyncService> logger)
{
    public async Task<IReadOnlyList<MutationResult>> PushAsync(Guid user, Guid device,
        IEnumerable<SyncMutation> mutations, CancellationToken ct)
    {
        var results = new List<MutationResult>();
        foreach (var mutation in mutations)
        {
            try
            {
                results.Add(await ApplyAsync(user, device, mutation, ct));
            }
            catch (ApiException ex)
            {
                results.Add(new(mutation.MutationId, false, null, ex.Code, ex.Message));
            }
            catch (DbUpdateConcurrencyException)
            {
                results.Add(new(mutation.MutationId, false, null, "version_conflict", "Resource changed. Pull the latest version and retry."));
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException
                { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                results.Add(new(mutation.MutationId, false, null, "duplicate_resource", "A conflicting resource already exists."));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // ApplyAsync commits only after every write succeeded, so disposing its transaction rolled this mutation
                // back. One faulty mutation must not discard the results of the ones already applied in this batch.
                logger.LogError(ex, "Sync mutation {MutationId} for entity type {EntityType} failed.",
                    mutation.MutationId, mutation.EntityType);
                results.Add(new(mutation.MutationId, false, null, "internal_error", "An unexpected error occurred."));
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
        return results;
    }

    public async Task<SyncPage> PullAsync(Guid user, long after, int size, CancellationToken ct)
    {
        var feed = db.SyncChanges.AsNoTracking().Where(x => x.UserId == user);
        // Compaction may have removed the change a client's cursor points at, so any cursor up to the user's latest one is
        // valid: the latest change of every entity changed after it is still in the feed. A cursor beyond the user's feed
        // was never issued to this user (or the feed was reset) and needs a bootstrap. The query is filtered by user, so a
        // cursor cannot expose other users' changes.
        if (after < 0 || (after > 0 && after > (await feed.MaxAsync(x => (long?)x.Cursor, ct) ?? 0)))
            throw ApiException.Conflict("invalid_cursor", "Restart synchronization with bootstrap.");

        var rows = await feed.Where(x => x.Cursor > after).OrderBy(x => x.Cursor).Take(size + 1).ToListAsync(ct);
        var items = rows.Take(size).Select(x => new SyncItem(x.Cursor, x.EntityId, x.EntityType, x.Version,
            x.Deleted, JsonSerializer.Deserialize<JsonElement>(x.Payload))).ToArray();
        return new(items, items.Length == 0 ? after : items[^1].Cursor, rows.Count > size);
    }

    public async Task<SyncStatus> StatusAsync(Guid user, Guid device, CancellationToken ct)
    {
        var cursor = await db.SyncChanges.Where(x => x.UserId == user).MaxAsync(x => (long?)x.Cursor, ct) ?? 0;
        return new(cursor, device, clock.GetUtcNow());
    }

    private async Task<MutationResult> ApplyAsync(Guid user, Guid device, SyncMutation mutation, CancellationToken ct)
    {
        if (mutation.DeviceId != device || mutation.MutationId == Guid.Empty || mutation.EntityId == Guid.Empty)
            throw ApiException.Invalid("Use the authenticated DeviceId and non-empty mutation and entity identifiers.");

        var creates = mutation.Operation == MutationOperation.Create;
        if ((creates && mutation.BaseVersion != 0) || (!creates && mutation.BaseVersion < 1))
            throw ApiException.Invalid("Create requires version zero. Updates and deletes require a positive version.");

        var fingerprint = TokenIssuer.Hash("sync:" + JsonSerializer.Serialize(mutation, ApiJson.Options));
        await using var transaction = await db.BeginUserWriteAsync(user, ct);
        var previous = await db.MutationReceipts.FindAsync([user, mutation.MutationId], ct);
        if (previous is not null)
        {
            if (previous.Fingerprint != fingerprint || previous.DeviceId != device)
                throw ApiException.Conflict("mutation_id_reused", "MutationId has already been used for another request.");
            return JsonSerializer.Deserialize<MutationResult>(previous.Result, ApiJson.Options)!;
        }

        var id = mutation.EntityId;
        var version = mutation.BaseVersion;
        object dto;
        if (mutation.Operation == MutationOperation.Delete)
        {
            if (mutation.Payload.HasValue)
                throw ApiException.Invalid("Delete does not take a payload.");
            dto = await work.ApplyDeleteAsync(user, mutation.EntityType, id, version, ct);
        }
        else
        {
            dto = mutation.EntityType switch
            {
                nameof(Category) => await work.ApplyCategoryAsync(user, id, version, Read<CategoryInput>(mutation), ct),
                nameof(Project) => await work.ApplyProjectAsync(user, id, version, Read<ProjectInput>(mutation), ct),
                nameof(ProjectTask) => await work.ApplyTaskAsync(user, id, version, Read<TaskInput>(mutation), ct),
                nameof(TimeEntry) => await work.ApplyEntryAsync(user, id, version, Read<TimeEntryInput>(mutation), ct),
                nameof(PlannerItem) => await work.ApplyPlannerItemAsync(user, id, version, Read<PlannerItemInput>(mutation), ct),
                nameof(PlannerSeries) => await work.ApplyPlannerSeriesAsync(user, id, version, Read<PlannerSeriesInput>(mutation), ct),
                nameof(PlannerOccurrence) => await work.ApplyPlannerOccurrenceAsync(user, id, version, Read<PlannerOccurrenceInput>(mutation), ct),
                nameof(DayTemplate) => await work.ApplyDayTemplateAsync(user, id, version, Read<DayTemplateInput>(mutation), ct),
                nameof(PomodoroSession) => await work.ApplyPomodoroSessionAsync(user, id, version, Read<PomodoroSessionInput>(mutation), ct),
                nameof(Goal) => await work.ApplyGoalAsync(user, id, version, Read<GoalInput>(mutation), ct),
                _ => throw ApiException.Invalid("This entity type cannot be written through sync.")
            };
        }
        var result = new MutationResult(mutation.MutationId, true, JsonSerializer.SerializeToElement(dto, ApiJson.Options));
        db.MutationReceipts.Add(new MutationReceipt
        {
            UserId = user, DeviceId = device, MutationId = mutation.MutationId, Fingerprint = fingerprint,
            Result = JsonSerializer.Serialize(result, ApiJson.Options), CreatedAt = clock.GetUtcNow()
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    private static T Read<T>(SyncMutation mutation) where T : class
    {
        T? input;
        try
        {
            input = mutation.Payload?.Deserialize<T>(ApiJson.Options);
        }
        catch (JsonException)
        {
            throw ApiException.Invalid("The payload does not match the entity schema.");
        }
        // Same data-annotation rules MVC applies to the REST bodies, including nested DTOs such as Activity and Blocks.
        RecordValidator.ThrowIfInvalid(input);
        return input;
    }
}
