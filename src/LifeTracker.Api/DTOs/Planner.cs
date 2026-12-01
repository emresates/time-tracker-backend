using System.ComponentModel.DataAnnotations;
using LifeTracker.Api.Models;

namespace LifeTracker.Api.DTOs;

/// <summary>Recurrence rule. ByWeekday uses 0 = Sunday … 6 = Saturday and applies to weekly rules only.</summary>
public sealed record RecurrenceRuleInput(
    RecurrenceFrequency Frequency,
    [Range(1, 365)] int Interval = 1,
    int[]? ByWeekday = null,
    DateOnly? Until = null,
    [Range(1, 10_000)] int? Count = null);

public sealed record PlannerItemInput(
    [Required, MaxLength(120)] string Title,
    DateOnly Date,
    [Range(0, 1439)] int StartMinute,
    [Range(5, 1440)] int DurationMinutes,
    [MaxLength(2000)] string? Notes = null,
    [MaxLength(20)] string? Color = null,
    Guid? ProjectId = null,
    Guid? CategoryId = null,
    bool Completed = false);

public sealed record PlannerSeriesInput(
    [Required, MaxLength(120)] string Title,
    DateOnly StartDate,
    [Range(0, 1439)] int StartMinute,
    [Range(5, 1440)] int DurationMinutes,
    [Required] RecurrenceRuleInput Rule,
    [MaxLength(2000)] string? Notes = null,
    [MaxLength(20)] string? Color = null,
    Guid? ProjectId = null,
    Guid? CategoryId = null);

/// <summary>Null StartMinute, DurationMinutes or Title means "as in the series".</summary>
public sealed record PlannerOccurrenceInput(
    Guid SeriesId,
    DateOnly Date,
    bool Skipped = false,
    bool Completed = false,
    [Range(0, 1439)] int? StartMinute = null,
    [Range(5, 1440)] int? DurationMinutes = null,
    [MaxLength(120)] string? Title = null);

public sealed record PlannerItemView(Guid Id, PlannerItemInput Data, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static PlannerItemView From(PlannerItem x) => new(x.Id,
        new(x.Title, x.Date, x.StartMinute, x.DurationMinutes, x.Notes, x.Color, x.ProjectId, x.CategoryId, x.Completed),
        x.Version, x.CreatedAt, x.UpdatedAt);
}

public sealed record PlannerSeriesView(Guid Id, PlannerSeriesInput Data, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static PlannerSeriesView From(PlannerSeries x) => new(x.Id,
        new(x.Title, x.StartDate, x.StartMinute, x.DurationMinutes,
            new(x.Frequency, x.Interval, x.Frequency == RecurrenceFrequency.Weekly ? x.ByWeekday : null, x.Until, x.Count),
            x.Notes, x.Color, x.ProjectId, x.CategoryId),
        x.Version, x.CreatedAt, x.UpdatedAt);
}

public sealed record PlannerOccurrenceView(Guid Id, PlannerOccurrenceInput Data, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static PlannerOccurrenceView From(PlannerOccurrence x) => new(x.Id,
        new(x.SeriesId, x.Date, x.Skipped, x.Completed, x.StartMinute, x.DurationMinutes, x.Title),
        x.Version, x.CreatedAt, x.UpdatedAt);
}

public sealed class PlannerQuery
{
    [Range(1, 1_000_000)] public int PageNumber { get; init; } = 1;
    [Range(1, 250)] public int PageSize { get; init; } = 100;
    /// <summary>First day of the window (inclusive).</summary>
    public DateOnly? From { get; init; }
    /// <summary>Last day of the window (inclusive).</summary>
    public DateOnly? To { get; init; }
    public Guid? SeriesId { get; init; }
}

public sealed record DayTemplateBlockInput(
    [Required, MaxLength(120)] string Title,
    [Range(0, 1439)] int StartMinute,
    [Range(5, 1440)] int DurationMinutes,
    [MaxLength(2000)] string? Notes = null,
    [MaxLength(20)] string? Color = null,
    Guid? ProjectId = null,
    Guid? CategoryId = null);

/// <summary>A named day plan. Blocks are kept in start-time order; 1 to 50 blocks.</summary>
public sealed record DayTemplateInput(
    [Required, MaxLength(60)] string Name,
    [Required, MinLength(1), MaxLength(50)] DayTemplateBlockInput[] Blocks);

public sealed record DayTemplateView(Guid Id, DayTemplateInput Data, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static DayTemplateView From(DayTemplate x) => new(x.Id,
        new(x.Name, x.Blocks.Select(b => new DayTemplateBlockInput(b.Title, b.StartMinute, b.DurationMinutes, b.Notes, b.Color,
            b.ProjectId, b.CategoryId)).ToArray()),
        x.Version, x.CreatedAt, x.UpdatedAt);
}
