using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace LifeTracker.Api.Services;

/// <summary>Daily and weekly time goals. Progress and streaks are computed on the device.</summary>
public sealed partial class WorkService
{
    public const int MaxGoalTitle = 80;
    public const int MaxDailyGoalMinutes = 1440;
    public const int MaxWeeklyGoalMinutes = 10_080;

    public Task<Page<GoalView>> GoalsAsync(Guid user, GoalQuery query, CancellationToken ct)
    {
        var rows = Read<Goal>(user);
        if (!query.IncludeArchived)
            rows = rows.Where(x => !x.IsArchived);
        return GoalPageAsync(rows.OrderBy(x => x.Title), query, ct);
    }

    public Task<GoalView> SaveGoalAsync(Guid user, Guid id, long version, GoalInput input, CancellationToken ct) =>
        WriteAsync(user, () => ApplyGoalAsync(user, id, version, input, ct), ct);

    /// <summary>
    /// Linked projects and categories follow the planner rules: they must belong to the user and not be deleted, and an
    /// archived one is accepted only when the link does not change. Deleting a linked project or category leaves the id in
    /// place, as for planner blocks and day templates; clients ignore links that no longer exist.
    /// </summary>
    public async Task<GoalView> ApplyGoalAsync(Guid user, Guid id, long version, GoalInput input, CancellationToken ct)
    {
        var title = ValidateGoal(input);
        await EnsureQuotaAsync<Goal>(user, version, ct);
        var row = await LoadAsync(user, id, version, () => new Goal { Title = "" }, ct);
        await ValidatePlannerLinksAsync(user, input.ProjectId, input.CategoryId, row.ProjectId, row.CategoryId, ct);
        row.Title = title;
        row.Period = input.Period;
        row.TargetMinutes = input.TargetMinutes;
        row.CategoryId = input.CategoryId;
        row.ProjectId = input.ProjectId;
        row.Color = input.Color;
        row.IsArchived = input.IsArchived;
        db.RecordChange(row, () => GoalView.From(row), clock.GetUtcNow());
        return GoalView.From(row);
    }

    /// <summary>Field rules of a goal; returns the trimmed title.</summary>
    public static string ValidateGoal(GoalInput input)
    {
        var title = input.Title?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > MaxGoalTitle)
            throw ApiException.Invalid($"Title must contain 1 to {MaxGoalTitle} characters.");
        if (!Enum.IsDefined(input.Period))
            throw ApiException.Invalid("Period must be Daily or Weekly.");
        var limit = input.Period == GoalPeriod.Daily ? MaxDailyGoalMinutes : MaxWeeklyGoalMinutes;
        if (input.TargetMinutes < 1 || input.TargetMinutes > limit)
            throw ApiException.Invalid($"TargetMinutes must be between 1 and {limit} for a {input.Period} goal.");
        if (input.CategoryId.HasValue && input.ProjectId.HasValue)
            throw ApiException.Invalid("A goal can link a category or a project, not both.");
        if (input.Color?.Length > 20)
            throw ApiException.Invalid("Color must be at most 20 characters.");
        return title;
    }

    private static async Task<Page<GoalView>> GoalPageAsync(IOrderedQueryable<Goal> rows, GoalQuery query, CancellationToken ct)
    {
        var count = await rows.CountAsync(ct);
        var page = await rows.ThenBy(x => x.Id).Skip((query.PageNumber - 1) * query.PageSize).Take(query.PageSize).ToListAsync(ct);
        return new(page.Select(GoalView.From).ToArray(), query.PageNumber, query.PageSize, count);
    }
}
