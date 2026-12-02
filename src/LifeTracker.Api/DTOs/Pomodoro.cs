using System.ComponentModel.DataAnnotations;
using LifeTracker.Api.Models;

namespace LifeTracker.Api.DTOs;

/// <summary>
/// A finished pomodoro session. EndedAt is after StartedAt, at most 7 days later and at most 5 minutes past the server
/// time; FocusSeconds + BreakSeconds may exceed the session span by at most 60 seconds.
/// </summary>
public sealed record PomodoroSessionInput(
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    [Range(0d, 604_800d)] long FocusSeconds,
    [Range(0d, 604_800d)] long BreakSeconds,
    [Range(0, 1000)] int CompletedRounds,
    [Range(0, 1000)] int InterruptedRounds,
    [Range(1, 180)] int FocusMinutes,
    [Range(1, 60)] int ShortBreakMinutes,
    [Range(1, 120)] int LongBreakMinutes,
    Guid? ProjectId = null,
    Guid? ProjectTaskId = null,
    Guid? CategoryId = null,
    [MaxLength(4000)] string? Description = null);

public sealed record PomodoroSessionView(Guid Id, PomodoroSessionInput Data, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static PomodoroSessionView From(PomodoroSession x) => new(x.Id,
        new(x.StartedAt, x.EndedAt, x.FocusSeconds, x.BreakSeconds, x.CompletedRounds, x.InterruptedRounds,
            x.FocusMinutes, x.ShortBreakMinutes, x.LongBreakMinutes, x.ProjectId, x.ProjectTaskId, x.CategoryId, x.Description),
        x.Version, x.CreatedAt, x.UpdatedAt);
}

public sealed class PomodoroQuery
{
    [Range(1, 10_000)] public int PageNumber { get; init; } = 1;
    [Range(1, 250)] public int PageSize { get; init; } = 100;
    /// <summary>Sessions that started at or after this instant.</summary>
    public DateTimeOffset? From { get; init; }
    /// <summary>Sessions that started before this instant.</summary>
    public DateTimeOffset? To { get; init; }
}
