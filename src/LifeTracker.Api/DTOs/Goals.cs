using System.ComponentModel.DataAnnotations;
using LifeTracker.Api.Models;

namespace LifeTracker.Api.DTOs;

/// <summary>
/// A daily or weekly time target. TargetMinutes is 1–1440 for Daily and 1–10080 for Weekly goals. At most one of
/// CategoryId and ProjectId may be set.
/// </summary>
public sealed record GoalInput(
    [Required, MaxLength(80)] string Title,
    GoalPeriod Period,
    [Range(1, 10_080)] int TargetMinutes,
    Guid? CategoryId = null,
    Guid? ProjectId = null,
    [MaxLength(20)] string? Color = null,
    bool IsArchived = false);

public sealed record GoalView(Guid Id, GoalInput Data, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static GoalView From(Goal x) => new(x.Id,
        new(x.Title, x.Period, x.TargetMinutes, x.CategoryId, x.ProjectId, x.Color, x.IsArchived),
        x.Version, x.CreatedAt, x.UpdatedAt);
}

public sealed class GoalQuery
{
    [Range(1, 10_000)] public int PageNumber { get; init; } = 1;
    [Range(1, 250)] public int PageSize { get; init; } = 100;
    public bool IncludeArchived { get; init; }
}
