using LifeTracker.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace LifeTracker.Api.Synchronization;

/// <summary>
/// Deletes mutation receipts (sync push and timer idempotency records) older than <see cref="Retention"/>. A client that
/// retries a mutation after that long gets a version conflict or duplicate error instead of the stored result.
/// The change feed (SyncChanges) is not pruned: bootstrap replays it from the start, so it is the only full resync path.
/// </summary>
public sealed class ReceiptCleanup(IServiceScopeFactory scopes, TimeProvider clock, ILogger<ReceiptCleanup> logger)
    : BackgroundService
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstRun, stoppingToken);
            using var timer = new PeriodicTimer(Interval);
            do
            {
                await PruneAsync(stoppingToken);
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task<int> PruneAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var cutoff = clock.GetUtcNow() - Retention;
            var deleted = await db.MutationReceipts.Where(x => x.CreatedAt < cutoff).ExecuteDeleteAsync(ct);
            if (deleted > 0)
                logger.LogInformation("Deleted {Count} mutation receipts older than {Days} days.", deleted, Retention.TotalDays);
            return deleted;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Mutation receipt cleanup failed.");
            return 0;
        }
    }
}
