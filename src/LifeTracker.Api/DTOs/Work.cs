using System.ComponentModel.DataAnnotations;
using LifeTracker.Api.Models;
using TaskStatus = LifeTracker.Api.Models.TaskStatus;

namespace LifeTracker.Api.DTOs;

public sealed record CategoryInput(
    [Required, MaxLength(120)] string Name,
    [MaxLength(4000)] string? Description = null, Guid? ParentCategoryId = null,
    [MaxLength(20)] string? Color = null, [MaxLength(80)] string? Icon = null,
    int SortOrder = 0, bool IsArchived = false);

public sealed record ProjectInput(
    [Required, MaxLength(120)] string Name,
    [MaxLength(4000)] string? Description = null, Guid? CategoryId = null,
    [MaxLength(20)] string? Color = null, [MaxLength(80)] string? Icon = null,
    ProjectStatus Status = ProjectStatus.Active, Priority Priority = Priority.Normal,
    [Range(0, long.MaxValue)] long? EstimatedDurationSeconds = null,
    DateOnly? StartDate = null, DateOnly? DueDate = null, int SortOrder = 0,
    decimal? HourlyRate = null,
    [RegularExpression("^[A-Z]{3}$", ErrorMessage = "Currency must be an ISO 4217 code of three uppercase letters.")] string? Currency = null);

public sealed record TaskInput(
    [Required, MaxLength(200)] string Title, Guid ProjectId,
    [MaxLength(4000)] string? Description = null, Guid? ParentTaskId = null,
    TaskStatus Status = TaskStatus.Pending, Priority Priority = Priority.Normal,
    [Range(0, long.MaxValue)] long? EstimatedDurationSeconds = null,
    DateOnly? StartDate = null, DateOnly? DueDate = null, int SortOrder = 0);

public sealed record ActivityInput(
    Guid? ProjectId = null, Guid? ProjectTaskId = null, Guid? CategoryId = null,
    [MaxLength(4000)] string? Description = null, [MaxLength(30)] string[]? Tags = null);

/// <summary>
/// DurationSeconds is the tracked time inside the interval. Null keeps the default: the whole span for manual entries and
/// the recorded (or proportionally narrowed) duration for timer entries. It lets a client merge entries with gaps or keep
/// paused time out of a split part.
/// </summary>
public sealed record TimeEntryInput(DateTimeOffset StartedAt, DateTimeOffset EndedAt,
    [Required] ActivityInput Activity, long? DurationSeconds = null);

public sealed record CreateResource<T>(Guid? Id, [Required] T Data);
public sealed record UpdateResource<T>([Range(1, long.MaxValue)] long Version, [Required] T Data);

public sealed record CategoryView(Guid Id, CategoryInput Data, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static CategoryView From(Category x) => new(x.Id,
        new(x.Name, x.Description, x.ParentCategoryId, x.Color, x.Icon, x.SortOrder, x.IsArchived),
        x.Version, x.CreatedAt, x.UpdatedAt);
}

public sealed record ProjectView(Guid Id, ProjectInput Data, bool IsArchived, long Version,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static ProjectView From(Project x) => new(x.Id,
        new(x.Name, x.Description, x.CategoryId, x.Color, x.Icon, x.Status, x.Priority,
            x.EstimatedDurationSeconds, x.StartDate, x.DueDate, x.SortOrder, x.HourlyRate, x.Currency),
        x.Status == ProjectStatus.Archived, x.Version, x.CreatedAt, x.UpdatedAt);
}

public sealed record TaskView(Guid Id, TaskInput Data, DateTimeOffset? CompletedAt, long Version,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static TaskView From(ProjectTask x) => new(x.Id,
        new(x.Title, x.ProjectId, x.Description, x.ParentTaskId, x.Status, x.Priority,
            x.EstimatedDurationSeconds, x.StartDate, x.DueDate, x.SortOrder),
        x.CompletedAt, x.Version, x.CreatedAt, x.UpdatedAt);
}

public sealed record TimeEntryView(Guid Id, ActivityInput Activity, DateTimeOffset StartedAt, DateTimeOffset EndedAt,
    long DurationSeconds, TimeEntrySource Source, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static TimeEntryView From(TimeEntry x) => new(x.Id,
        new(x.ProjectId, x.ProjectTaskId, x.CategoryId, x.Description, x.Tags),
        x.StartedAt, x.EndedAt, x.DurationSeconds, x.Source, x.Version, x.CreatedAt, x.UpdatedAt);
}

public sealed record TimerStart(Guid Id, Guid MutationId, [Required] ActivityInput Activity);
public sealed record TimerCommand(Guid Id, Guid MutationId, [Range(1, long.MaxValue)] long Version);
/// <summary>Stops the active session <c>Id</c> and starts <c>NewId</c> with <c>Activity</c> at the same instant.</summary>
public sealed record TimerSwitch(Guid Id, [Range(1, long.MaxValue)] long Version, Guid MutationId, Guid NewId,
    [Required] ActivityInput Activity);
public sealed record TimerRepeat(Guid Id, Guid MutationId, Guid TimeEntryId);
public sealed record TimerView(Guid Id, ActivityInput Activity, TimerStatus Status, DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt, Guid? TimeEntryId, long Version, long ElapsedSeconds, DateTimeOffset? RunningSince,
    DateTimeOffset ServerTime);

public sealed class ListQuery
{
    [Range(1, 10_000)] public int PageNumber { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 25;
    [MaxLength(120)] public string? Search { get; init; }
    public bool Descending { get; init; }
    public Guid? CategoryId { get; init; }
    public Guid? ProjectId { get; init; }
    public bool IncludeArchived { get; init; }
    public ProjectStatus? ProjectStatus { get; init; }
    public TaskStatus? TaskStatus { get; init; }
    public Priority? Priority { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? Until { get; init; }
}

public sealed record ProjectSummary(Guid Id, int TaskCount, int CompletedTasks, decimal ProgressPercent,
    long DurationSeconds, long? EstimatedDurationSeconds, long? EstimateVarianceSeconds);
