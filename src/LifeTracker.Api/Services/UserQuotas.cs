using LifeTracker.Api.Models;

namespace LifeTracker.Api.Services;

/// <summary>
/// Per-account caps on live (not deleted) records, checked on create through REST, sync and the timer.
/// They are far above normal use and only bound storage and list/sync cost for a single account.
/// </summary>
public static class UserQuotas
{
    public const int Categories = 500;
    public const int Projects = 2_000;
    public const int Tasks = 20_000;
    public const int TimeEntries = 200_000;
    public const int PlannerItems = 50_000;
    public const int PlannerSeries = 5_000;
    public const int PlannerOccurrences = 100_000;
    public const int PomodoroSessions = 50_000;
    public const int Goals = 100;

    public static (int Limit, string Label) For<T>() where T : IUserRecord => typeof(T).Name switch
    {
        nameof(Category) => (Categories, "categories"),
        nameof(Project) => (Projects, "projects"),
        nameof(ProjectTask) => (Tasks, "tasks"),
        nameof(TimeEntry) => (TimeEntries, "time entries"),
        nameof(PlannerItem) => (PlannerItems, "planner items"),
        nameof(Models.PlannerSeries) => (PlannerSeries, "planner series"),
        nameof(PlannerOccurrence) => (PlannerOccurrences, "planner occurrence changes"),
        nameof(PomodoroSession) => (PomodoroSessions, "pomodoro sessions"),
        nameof(Goal) => (Goals, "goals"),
        _ => throw new InvalidOperationException($"No quota is defined for {typeof(T).Name}.")
    };
}
