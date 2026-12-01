namespace LifeTracker.Api.Models;

public enum RecurrenceFrequency { Daily, Weekly, Monthly, Yearly }

/// <summary>A one-off planned time block on a calendar day (local wall-clock time of the user).</summary>
public sealed class PlannerItem : IUserRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string Title { get; set; }
    public string? Notes { get; set; }
    public DateOnly Date { get; set; }
    public int StartMinute { get; set; }
    public int DurationMinutes { get; set; }
    public string? Color { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid? CategoryId { get; set; }
    public bool Completed { get; set; }
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

/// <summary>
/// A recurring planned block. The rule is the RFC 5545 RRULE subset FREQ, INTERVAL, BYDAY (weekly only), UNTIL and COUNT,
/// with weeks starting on Monday. Occurrences are expanded by clients; per-date changes live in <see cref="PlannerOccurrence"/>.
/// </summary>
public sealed class PlannerSeries : IUserRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string Title { get; set; }
    public string? Notes { get; set; }
    public DateOnly StartDate { get; set; }
    public int StartMinute { get; set; }
    public int DurationMinutes { get; set; }
    public string? Color { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid? CategoryId { get; set; }
    public RecurrenceFrequency Frequency { get; set; }
    public int Interval { get; set; } = 1;
    /// <summary>Weekdays 0 (Sunday) to 6 (Saturday); weekly rules only.</summary>
    public int[] ByWeekday { get; set; } = [];
    public DateOnly? Until { get; set; }
    public int? Count { get; set; }
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

/// <summary>
/// Per-date state of one occurrence of a series ("only this event" changes): skipped, completed,
/// or a different start, length or title. At most one live row exists per series and date.
/// </summary>
public sealed class PlannerOccurrence : IUserRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid SeriesId { get; set; }
    public DateOnly Date { get; set; }
    public bool Skipped { get; set; }
    public bool Completed { get; set; }
    public int? StartMinute { get; set; }
    public int? DurationMinutes { get; set; }
    public string? Title { get; set; }
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

/// <summary>
/// A named day plan ("day template") the user can apply to any date. Applying creates ordinary
/// <see cref="PlannerItem"/> rows on the client, so a template has no date and no completion state.
/// </summary>
public sealed class DayTemplate : IUserRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string Name { get; set; }
    /// <summary>Stored as one jsonb column; blocks are always read and written with their template.</summary>
    public List<DayTemplateBlock> Blocks { get; set; } = [];
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class DayTemplateBlock
{
    public required string Title { get; set; }
    public string? Notes { get; set; }
    public int StartMinute { get; set; }
    public int DurationMinutes { get; set; }
    public string? Color { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid? CategoryId { get; set; }
}
