using LifeTracker.Api.Authentication;
using LifeTracker.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace LifeTracker.Api.Services;

public sealed record MaintenanceResult(int Receipts, int Sessions, int AccountTokens, int Throttles, int EmailOutbox,
    int SyncChanges, int WebhookEvents);

/// <summary>
/// Periodic cleanup. Every step deletes in batches of <c>Maintenance:BatchSize</c> rows (one statement and implicit
/// transaction each), and a failing step is logged without stopping the others. Safe to run on several instances at once:
/// every statement only removes rows that no request can still use.
/// <list type="bullet">
/// <item>Mutation receipts older than <see cref="ReceiptRetention"/>. A client that retries a mutation after that long gets a
/// version conflict or duplicate error instead of the stored result.</item>
/// <item>Sessions revoked or expired more than <see cref="SessionRetention"/> ago, with their refresh tokens (FK cascade).
/// Refresh with any token of such a session already fails, and reuse detection only matters for live sessions.</item>
/// <item>Account tokens redeemed or expired more than <see cref="AccountTokenRetention"/> ago. Redeeming one gives the same
/// "invalid or expired" error whether the row exists or not.</item>
/// <item>Throttle rows whose window and lockout have ended.</item>
/// <item>Outbox rows older than <see cref="EmailDispatcher.Retention"/>. Their links were cleared when they were sent or
/// failed, and every account token they could carry has expired.</item>
/// <item>Sync change compaction: see <see cref="CompactSyncChangesAsync"/>.</item>
/// <item>Processed RevenueCat webhook event ids older than <see cref="WebhookEventRetention"/>. RevenueCat stops retrying a
/// delivery long before that, and a later replay is still ignored if it is older than the user's last applied event.</item>
/// </list>
/// </summary>
public sealed class MaintenanceService(IServiceScopeFactory scopes, TimeProvider clock, IConfiguration config,
    ILogger<MaintenanceService> logger) : BackgroundService
{
    public static readonly TimeSpan ReceiptRetention = TimeSpan.FromDays(30);
    public static readonly TimeSpan SessionRetention = TimeSpan.FromDays(7);
    public static readonly TimeSpan AccountTokenRetention = TimeSpan.FromDays(1);
    public static readonly TimeSpan SyncCompactionAge = TimeSpan.FromDays(30);
    public static readonly TimeSpan WebhookEventRetention = TimeSpan.FromDays(30);
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(5);

    private readonly TimeSpan interval = TimeSpan.FromMinutes(Math.Max(1, config.GetValue("Maintenance:IntervalMinutes", 360)));
    private readonly int batchSize = Math.Clamp(config.GetValue("Maintenance:BatchSize", 1000), 1, 100_000);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstRun, stoppingToken);
            using var timer = new PeriodicTimer(interval);
            do
            {
                await RunAsync(stoppingToken);
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task<MaintenanceResult> RunAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var receiptCutoff = now - ReceiptRetention;
        var sessionCutoff = now - SessionRetention;
        var tokenCutoff = now - AccountTokenRetention;
        var outboxCutoff = now - EmailDispatcher.Retention;
        var webhookCutoff = now - WebhookEventRetention;

        var result = new MaintenanceResult(
            await StepAsync("mutation receipts", db => DeleteBatchesAsync(() =>
                db.MutationReceipts.Where(x => x.CreatedAt < receiptCutoff).OrderBy(x => x.CreatedAt), ct), ct),
            await StepAsync("sessions", db => DeleteBatchesAsync(() =>
                db.Sessions.Where(x => x.RevokedAt < sessionCutoff || x.ExpiresAt < sessionCutoff).OrderBy(x => x.Id), ct), ct),
            await StepAsync("account tokens", db => DeleteBatchesAsync(() =>
                db.AccountTokens.Where(x => x.RedeemedAt < tokenCutoff || x.ExpiresAt < tokenCutoff).OrderBy(x => x.Id), ct), ct),
            await StepAsync("account throttles", db => DeleteBatchesAsync(() =>
                db.AccountThrottles.Where(x => x.ExpiresAt <= now).OrderBy(x => x.ExpiresAt), ct), ct),
            await StepAsync("email outbox", db => DeleteBatchesAsync(() =>
                db.EmailOutbox.Where(x => x.CreatedAt < outboxCutoff).OrderBy(x => x.CreatedAt), ct), ct),
            await StepAsync("sync changes", db => CompactSyncChangesAsync(db, now - SyncCompactionAge, ct), ct),
            await StepAsync("webhook events", db => DeleteBatchesAsync(() =>
                db.RevenueCatEvents.Where(x => x.ReceivedAt < webhookCutoff).OrderBy(x => x.ReceivedAt), ct), ct));

        if (result != new MaintenanceResult(0, 0, 0, 0, 0, 0, 0))
            logger.LogInformation("Maintenance removed {Result}.", result);
        return result;
    }

    /// <summary>
    /// Deletes a change older than <paramref name="cutoff"/> when the same entity (user, type, id) has a newer change.
    /// Tombstones are never deleted. For any cursor c, every entity changed after c still has its latest change after c
    /// (the latest change of an entity is never removed), so a pull from any cursor, including bootstrap from 0, still ends
    /// at the same state; it only skips intermediate versions, which clients ignore anyway because they keep the highest
    /// version. Pull therefore accepts any cursor up to the user's latest one, since a client's own cursor row may be gone.
    /// Walks cursor ranges of the batch size so each statement stays small.
    /// </summary>
    public async Task<int> CompactSyncChangesAsync(AppDbContext db, DateTimeOffset cutoff, CancellationToken ct)
    {
        // Cursors follow commit order, so the newest old change bounds the walk. A change committed out of order with an
        // older timestamp above this bound is left for the next run.
        var upper = await db.SyncChanges.Where(x => x.CreatedAt < cutoff).OrderByDescending(x => x.CreatedAt)
            .Select(x => (long?)x.Cursor).FirstOrDefaultAsync(ct);
        var lower = await db.SyncChanges.MinAsync(x => (long?)x.Cursor, ct);
        if (upper is null || lower is null)
            return 0;

        var deleted = 0;
        for (var from = lower.Value - 1; from < upper.Value && !ct.IsCancellationRequested; from += batchSize)
        {
            var start = from;
            var end = Math.Min(from + batchSize, upper.Value);
            deleted += await db.SyncChanges
                .Where(x => x.Cursor > start && x.Cursor <= end && x.CreatedAt < cutoff && !x.Deleted &&
                    db.SyncChanges.Any(n => n.UserId == x.UserId && n.EntityType == x.EntityType &&
                        n.EntityId == x.EntityId && n.Cursor > x.Cursor))
                .ExecuteDeleteAsync(ct);
        }
        return deleted;
    }

    private async Task<int> DeleteBatchesAsync<T>(Func<IQueryable<T>> rows, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            var deleted = await rows().Take(batchSize).ExecuteDeleteAsync(ct);
            total += deleted;
            if (deleted < batchSize)
                return total;
        }
    }

    private async Task<int> StepAsync(string name, Func<AppDbContext, Task<int>> step, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await step(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Maintenance step {Step} failed.", name);
            return 0;
        }
    }
}
