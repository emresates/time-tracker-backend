using LifeTracker.Api.Data;
using LifeTracker.Api.DTOs;
using Microsoft.EntityFrameworkCore;

namespace LifeTracker.Api.Services;

/// <summary>
/// Read-only time reports. Personal data volumes are small, so the report is computed in memory by
/// <see cref="AnalyticsCalculator"/> from a projection of the user's live entries and the sessions in the range.
/// </summary>
public sealed class AnalyticsService(AppDbContext db, TimeProvider clock)
{
    public async Task<AnalyticsReport> ReportAsync(Guid user, AnalyticsQuery query, CancellationToken ct)
    {
        var parameters = AnalyticsCalculator.Parameters(query);
        var rangeStart = AnalyticsCalculator.LocalMidnight(parameters.From, parameters.TimeZone);
        var rangeEnd = AnalyticsCalculator.LocalMidnight(parameters.To.AddDays(1), parameters.TimeZone);
        var projects = parameters.ProjectIds.ToArray();
        var categories = parameters.CategoryIds.ToArray();

        // All-time records need every entry; only the columns the report uses are read. Tags are filtered in memory.
        var entries = db.TimeEntries.AsNoTracking().Where(x => x.UserId == user && x.DeletedAt == null);
        if (projects.Length > 0)
            entries = entries.Where(x => x.ProjectId != null && projects.Contains(x.ProjectId.Value));
        if (categories.Length > 0)
            entries = entries.Where(x => x.CategoryId != null && categories.Contains(x.CategoryId.Value));
        var entryRows = await entries
            .Select(x => new AnalyticsEntry(x.Id, x.ProjectId, x.CategoryId, x.Tags, x.StartedAt, x.EndedAt, x.DurationSeconds))
            .ToListAsync(ct);

        var sessions = db.PomodoroSessions.AsNoTracking()
            .Where(x => x.UserId == user && x.DeletedAt == null && x.StartedAt >= rangeStart && x.StartedAt < rangeEnd);
        if (projects.Length > 0)
            sessions = sessions.Where(x => x.ProjectId != null && projects.Contains(x.ProjectId.Value));
        if (categories.Length > 0)
            sessions = sessions.Where(x => x.CategoryId != null && categories.Contains(x.CategoryId.Value));
        var sessionRows = await sessions
            .Select(x => new AnalyticsSession(x.Id, x.ProjectId, x.CategoryId, x.StartedAt, x.FocusSeconds, x.BreakSeconds,
                x.CompletedRounds, x.InterruptedRounds))
            .ToListAsync(ct);

        return AnalyticsCalculator.Compute(entryRows, sessionRows, parameters, clock.GetUtcNow());
    }
}
