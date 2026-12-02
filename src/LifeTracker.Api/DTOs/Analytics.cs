using System.ComponentModel.DataAnnotations;

namespace LifeTracker.Api.DTOs;

/// <summary>
/// Report window and filters. From and To are inclusive local calendar days in TimeZone (an IANA id). Repeated
/// projectIds, categoryIds and tags values are ORed within a kind and ANDed across kinds.
/// </summary>
public sealed class AnalyticsQuery
{
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
    [MaxLength(100)] public string? TimeZone { get; init; }
    /// <summary>day, week or month; by default day up to 31 days, week up to 183 days, otherwise month.</summary>
    [MaxLength(10)] public string? Bucket { get; init; }
    /// <summary>First day of the week, 0 = Sunday … 6 = Saturday. Default 1 (Monday).</summary>
    public int? WeekStartsOn { get; init; }
    [MaxLength(100)] public Guid[]? ProjectIds { get; init; }
    [MaxLength(100)] public Guid[]? CategoryIds { get; init; }
    [MaxLength(30)] public string[]? Tags { get; init; }
}

public sealed record AnalyticsReport(
    DateOnly From, DateOnly To, string TimeZone, string Bucket, int WeekStartsOn,
    AnalyticsTotals Totals,
    IReadOnlyList<AnalyticsTrendPoint> Trend,
    IReadOnlyList<AnalyticsBreakdown> Categories,
    IReadOnlyList<AnalyticsBreakdown> Projects,
    AnalyticsPomodoro Pomodoro,
    AnalyticsRecords Records,
    AnalyticsAverages Averages,
    AnalyticsHourly Hourly);

public sealed record AnalyticsTotals(long Seconds, long PreviousSeconds, double? Change, int Entries, int ActiveDays, int Days,
    long AveragePerDay, long AveragePerActiveDay);

public sealed record AnalyticsTrendPoint(DateOnly Start, long Seconds, int Entries);

/// <summary>Time of one category or project (Id null = none) in the range and in the previous range.</summary>
public sealed record AnalyticsBreakdown(Guid? Id, long Seconds, long PreviousSeconds, double? Change, double Share);

public sealed record AnalyticsDay(DateOnly Date, long Seconds);

public sealed record AnalyticsPeriod(DateOnly Start, long Seconds);

public sealed record AnalyticsLongestEntry(Guid Id, long Seconds, DateTimeOffset StartedAt);

public sealed record AnalyticsPomodoro(int Sessions, int CompletedRounds, int InterruptedRounds, double? CompletionRate,
    long FocusSeconds, long BreakSeconds, long AverageSessionFocusSeconds, double AverageRoundsPerSession,
    int ActiveDays, int LongestStreakDays, AnalyticsDay? BestDay, long[] ByHour, double ShareOfTotal);

public sealed record AnalyticsRecords(AnalyticsLongestEntry? LongestEntry, AnalyticsDay? BestDay, AnalyticsPeriod? BestWeek,
    AnalyticsPeriod? BestMonth, int LongestStreakDays, int CurrentStreakDays, long TotalSeconds, int TotalEntries,
    DateOnly? FirstEntryDate);

public sealed record AnalyticsAverages(long[] PerWeekday, long AverageEntrySeconds, int? AverageStartMinute, int? AverageEndMinute);

public sealed record AnalyticsHourly(long[][] Matrix, long[] ByHour, int? PeakHour, int? PeakWeekday, AnalyticsPartsOfDay PartsOfDay);

public sealed record AnalyticsPartsOfDay(long Night, long Morning, long Afternoon, long Evening);
