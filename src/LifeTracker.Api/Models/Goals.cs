namespace LifeTracker.Api.Models;

public enum GoalPeriod { Daily, Weekly }

/// <summary>
/// A time target per day or week, optionally limited to one category or one project. Progress and streaks are computed
/// on the device from time entries; the server only stores and syncs the goal.
/// </summary>
public sealed class Goal : IUserRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public required string Title { get; set; }
    public GoalPeriod Period { get; set; }
    public int TargetMinutes { get; set; }
    public Guid? CategoryId { get; set; }
    public Guid? ProjectId { get; set; }
    public string? Color { get; set; }
    public bool IsArchived { get; set; }
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}
