namespace LifeTracker.Api.Models;

public interface IUserRecord
{
    Guid Id { get; set; }
    Guid UserId { get; set; }
    long Version { get; set; }
    DateTimeOffset CreatedAt { get; set; }
    DateTimeOffset UpdatedAt { get; set; }
    DateTimeOffset? DeletedAt { get; set; }
}

public sealed class Category : IUserRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid? ParentCategoryId { get; set; }
    public required string Name { get; set; }
    public string? Description { get; set; }
    public string? Color { get; set; }
    public string? Icon { get; set; }
    public int SortOrder { get; set; }
    public bool IsArchived { get; set; }
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public enum ProjectStatus { Active, OnHold, Completed, Archived }
public enum TaskStatus { Pending, InProgress, Completed, Cancelled }
public enum Priority { Low, Normal, High, Urgent }
public enum TimeEntrySource { Timer, Manual, Imported }
public enum TimerStatus { Running, Paused, Stopped, Cancelled }

public sealed class Project : IUserRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid? CategoryId { get; set; }
    public required string Name { get; set; }
    public string? Description { get; set; }
    public string? Color { get; set; }
    public string? Icon { get; set; }
    public ProjectStatus Status { get; set; }
    public Priority Priority { get; set; }
    public long? EstimatedDurationSeconds { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? DueDate { get; set; }
    public int SortOrder { get; set; }
    /// <summary>Billable rate per hour in <see cref="Currency"/>; numeric(12,2).</summary>
    public decimal? HourlyRate { get; set; }
    /// <summary>ISO 4217 code (three uppercase letters); required when <see cref="HourlyRate"/> is set.</summary>
    public string? Currency { get; set; }
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class ProjectTask : IUserRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid ProjectId { get; set; }
    public Guid? ParentTaskId { get; set; }
    public required string Title { get; set; }
    public string? Description { get; set; }
    public TaskStatus Status { get; set; }
    public Priority Priority { get; set; }
    public long? EstimatedDurationSeconds { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? DueDate { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public int SortOrder { get; set; }
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class TimeEntry : IUserRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid? ProjectTaskId { get; set; }
    public Guid? CategoryId { get; set; }
    public string? Description { get; set; }
    public string[] Tags { get; set; } = [];
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndedAt { get; set; }
    public long DurationSeconds { get; set; }
    public TimeEntrySource Source { get; set; }
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class TimerSession : IUserRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid? ProjectTaskId { get; set; }
    public Guid? CategoryId { get; set; }
    public string? Description { get; set; }
    public string[] Tags { get; set; } = [];
    public TimerStatus Status { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public Guid? TimeEntryId { get; set; }
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class TimerSegment
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid TimerSessionId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
}

public sealed class SyncChange
{
    public long Cursor { get; set; }
    public Guid UserId { get; set; }
    public Guid EntityId { get; set; }
    public required string EntityType { get; set; }
    public long Version { get; set; }
    public bool Deleted { get; set; }
    public required string Payload { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class MutationReceipt
{
    public Guid UserId { get; set; }
    public Guid MutationId { get; set; }
    public Guid DeviceId { get; set; }
    public required string Fingerprint { get; set; }
    public required string Result { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
