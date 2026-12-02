namespace LifeTracker.Api.Models;

/// <summary>
/// One finished pomodoro session, written by the client when the user ends a pomodoro. Focus time itself is recorded
/// as ordinary time entries (tagged "pomodoro"); the session keeps the rounds, the break time and the settings used.
/// </summary>
public sealed class PomodoroSession : IUserRecord
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid? ProjectTaskId { get; set; }
    public Guid? CategoryId { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndedAt { get; set; }
    public long FocusSeconds { get; set; }
    public long BreakSeconds { get; set; }
    public int CompletedRounds { get; set; }
    public int InterruptedRounds { get; set; }
    public int FocusMinutes { get; set; }
    public int ShortBreakMinutes { get; set; }
    public int LongBreakMinutes { get; set; }
    public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}
