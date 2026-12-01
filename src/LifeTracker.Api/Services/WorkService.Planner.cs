using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace LifeTracker.Api.Services;

/// <summary>Planner blocks, recurring series and per-date occurrence changes.</summary>
public sealed partial class WorkService
{
    private static readonly DateOnly FirstPlannerDate = new(1970, 1, 1);
    private static readonly DateOnly LastPlannerDate = new(2200, 12, 31);

    public Task<Page<PlannerItemView>> PlannerItemsAsync(Guid user, PlannerQuery query, CancellationToken ct)
    {
        var rows = Read<PlannerItem>(user);
        if (query.From is { } from)
            rows = rows.Where(x => x.Date >= from);
        if (query.To is { } to)
            rows = rows.Where(x => x.Date <= to);
        return PlannerPageAsync(rows.OrderBy(x => x.Date).ThenBy(x => x.StartMinute), query, PlannerItemView.From, ct);
    }

    /// <summary>Series that can have occurrences in the window: started by its end and not ended (by UNTIL) before its start.</summary>
    public Task<Page<PlannerSeriesView>> PlannerSeriesAsync(Guid user, PlannerQuery query, CancellationToken ct)
    {
        var rows = Read<PlannerSeries>(user);
        if (query.To is { } to)
            rows = rows.Where(x => x.StartDate <= to);
        if (query.From is { } from)
            rows = rows.Where(x => x.Until == null || x.Until >= from);
        return PlannerPageAsync(rows.OrderBy(x => x.StartDate), query, PlannerSeriesView.From, ct);
    }

    public Task<Page<PlannerOccurrenceView>> PlannerOccurrencesAsync(Guid user, PlannerQuery query, CancellationToken ct)
    {
        var rows = Read<PlannerOccurrence>(user);
        if (query.SeriesId is { } series)
            rows = rows.Where(x => x.SeriesId == series);
        if (query.From is { } from)
            rows = rows.Where(x => x.Date >= from);
        if (query.To is { } to)
            rows = rows.Where(x => x.Date <= to);
        return PlannerPageAsync(rows.OrderBy(x => x.Date), query, PlannerOccurrenceView.From, ct);
    }

    public Task<PlannerItemView> SavePlannerItemAsync(Guid user, Guid id, long version, PlannerItemInput input, CancellationToken ct) =>
        WriteAsync(user, () => ApplyPlannerItemAsync(user, id, version, input, ct), ct);

    public Task<PlannerSeriesView> SavePlannerSeriesAsync(Guid user, Guid id, long version, PlannerSeriesInput input, CancellationToken ct) =>
        WriteAsync(user, () => ApplyPlannerSeriesAsync(user, id, version, input, ct), ct);

    public Task<PlannerOccurrenceView> SavePlannerOccurrenceAsync(Guid user, Guid id, long version, PlannerOccurrenceInput input, CancellationToken ct) =>
        WriteAsync(user, () => ApplyPlannerOccurrenceAsync(user, id, version, input, ct), ct);

    public async Task<PlannerItemView> ApplyPlannerItemAsync(Guid user, Guid id, long version, PlannerItemInput input, CancellationToken ct)
    {
        var title = PlannerTitle(input.Title);
        ValidatePlannerDate(input.Date, "Date");
        ValidateBlock(input.StartMinute, input.DurationMinutes);
        ValidateNotes(input.Notes, input.Color);
        await EnsureQuotaAsync<PlannerItem>(user, version, ct);
        var row = await LoadAsync(user, id, version, () => new PlannerItem { Title = "" }, ct);
        await ValidatePlannerLinksAsync(user, input.ProjectId, input.CategoryId, row.ProjectId, row.CategoryId, ct);
        row.Title = title;
        row.Notes = Blank(input.Notes);
        row.Date = input.Date;
        row.StartMinute = input.StartMinute;
        row.DurationMinutes = input.DurationMinutes;
        row.Color = input.Color;
        row.ProjectId = input.ProjectId;
        row.CategoryId = input.CategoryId;
        row.Completed = input.Completed;
        db.RecordChange(row, () => PlannerItemView.From(row), clock.GetUtcNow());
        return PlannerItemView.From(row);
    }

    public async Task<PlannerSeriesView> ApplyPlannerSeriesAsync(Guid user, Guid id, long version, PlannerSeriesInput input, CancellationToken ct)
    {
        var title = PlannerTitle(input.Title);
        ValidatePlannerDate(input.StartDate, "StartDate");
        ValidateBlock(input.StartMinute, input.DurationMinutes);
        ValidateNotes(input.Notes, input.Color);
        var rule = input.Rule ?? throw ApiException.Invalid("Rule is required.");
        if (!Enum.IsDefined(rule.Frequency))
            throw ApiException.Invalid("Rule.Frequency must be Daily, Weekly, Monthly or Yearly.");
        if (rule.Interval is < 1 or > 365)
            throw ApiException.Invalid("Rule.Interval must be between 1 and 365.");
        if (rule.Count is < 1 or > 10_000)
            throw ApiException.Invalid("Rule.Count must be between 1 and 10000.");
        if (rule.Until is { } until && (until < input.StartDate || until > LastPlannerDate))
            throw ApiException.Invalid("Rule.Until must be on or after StartDate.");
        var weekdays = rule.ByWeekday ?? [];
        if (weekdays.Any(day => day is < 0 or > 6))
            throw ApiException.Invalid("Rule.ByWeekday values must be 0 (Sunday) to 6 (Saturday).");
        if (rule.Frequency != RecurrenceFrequency.Weekly && weekdays.Length > 0)
            throw ApiException.Invalid("Rule.ByWeekday applies to weekly rules only.");
        await EnsureQuotaAsync<PlannerSeries>(user, version, ct);

        var row = await LoadAsync(user, id, version, () => new PlannerSeries { Title = "" }, ct);
        await ValidatePlannerLinksAsync(user, input.ProjectId, input.CategoryId, row.ProjectId, row.CategoryId, ct);
        row.Title = title;
        row.Notes = Blank(input.Notes);
        row.StartDate = input.StartDate;
        row.StartMinute = input.StartMinute;
        row.DurationMinutes = input.DurationMinutes;
        row.Color = input.Color;
        row.ProjectId = input.ProjectId;
        row.CategoryId = input.CategoryId;
        row.Frequency = rule.Frequency;
        row.Interval = rule.Interval;
        // A weekly rule without days repeats on the start date's weekday (RFC 5545 default).
        row.ByWeekday = rule.Frequency != RecurrenceFrequency.Weekly ? []
            : weekdays.Length > 0 ? weekdays.Distinct().Order().ToArray() : [(int)input.StartDate.DayOfWeek];
        row.Until = rule.Until;
        row.Count = rule.Count;
        db.RecordChange(row, () => PlannerSeriesView.From(row), clock.GetUtcNow());
        return PlannerSeriesView.From(row);
    }

    /// <summary>
    /// Creating an occurrence whose id was used before and deleted revives that row, so clients can derive the id
    /// from (series, date) and every device converges on the same record.
    /// </summary>
    public async Task<PlannerOccurrenceView> ApplyPlannerOccurrenceAsync(Guid user, Guid id, long version, PlannerOccurrenceInput input, CancellationToken ct)
    {
        ValidatePlannerDate(input.Date, "Date");
        if (input.StartMinute is { } start && (start is < 0 or > 1439))
            throw ApiException.Invalid("StartMinute must be between 0 and 1439.");
        if (input.DurationMinutes is { } length && (length is < 5 or > 1440))
            throw ApiException.Invalid("DurationMinutes must be between 5 and 1440.");
        var title = input.Title is null ? null : PlannerTitle(input.Title);
        await EnsureQuotaAsync<PlannerOccurrence>(user, version, ct);

        PlannerOccurrence row;
        var tombstone = version == 0 && id != Guid.Empty
            ? await db.Set<PlannerOccurrence>().SingleOrDefaultAsync(x => x.Id == id && x.UserId == user && x.DeletedAt != null, ct)
            : null;
        if (tombstone is not null)
        {
            row = tombstone;
            row.DeletedAt = null;
        }
        else
        {
            row = await LoadAsync(user, id, version, () => new PlannerOccurrence { SeriesId = input.SeriesId }, ct);
        }
        if (row.Version > 0 && tombstone is null && row.SeriesId != input.SeriesId)
            throw ApiException.Invalid("An occurrence cannot move to another series.");
        var series = await Read<PlannerSeries>(user).Where(x => x.Id == input.SeriesId)
            .Select(x => (DateOnly?)x.StartDate).SingleOrDefaultAsync(ct) ?? throw ApiException.Missing();
        if (input.Date < series)
            throw ApiException.Invalid("Date must be on or after the series start date.");

        row.SeriesId = input.SeriesId;
        row.Date = input.Date;
        row.Skipped = input.Skipped;
        row.Completed = input.Completed;
        row.StartMinute = input.StartMinute;
        row.DurationMinutes = input.DurationMinutes;
        row.Title = title;
        db.RecordChange(row, () => PlannerOccurrenceView.From(row), clock.GetUtcNow());
        return PlannerOccurrenceView.From(row);
    }

    /// <summary>Deleting a series also deletes its per-date changes, each with its own tombstone in the change feed.</summary>
    private async Task DeleteSeriesOccurrencesAsync(Guid user, Guid seriesId, DateTimeOffset now, CancellationToken ct)
    {
        var rows = await db.Set<PlannerOccurrence>()
            .Where(x => x.UserId == user && x.SeriesId == seriesId && x.DeletedAt == null).ToListAsync(ct);
        foreach (var row in rows)
        {
            row.DeletedAt = now;
            db.RecordChange(row, () => new { row.Id }, now);
        }
    }

    private async Task ValidatePlannerLinksAsync(Guid user, Guid? projectId, Guid? categoryId,
        Guid? existingProject, Guid? existingCategory, CancellationToken ct)
    {
        if (projectId is { } project && !await Read<Project>(user).AnyAsync(x => x.Id == project &&
            (x.Status != ProjectStatus.Archived || project == existingProject), ct))
            throw ApiException.Missing();
        await ValidateCategoryAsync(user, categoryId, existingCategory, ct);
    }

    private static string PlannerTitle(string? value)
    {
        var title = value?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > 120)
            throw ApiException.Invalid("Title must contain 1 to 120 characters.");
        return title;
    }

    private static void ValidatePlannerDate(DateOnly date, string field)
    {
        if (date < FirstPlannerDate || date > LastPlannerDate)
            throw ApiException.Invalid($"{field} must be between 1970-01-01 and 2200-12-31.");
    }

    private static void ValidateBlock(int startMinute, int durationMinutes)
    {
        if (startMinute is < 0 or > 1439)
            throw ApiException.Invalid("StartMinute must be between 0 and 1439.");
        if (durationMinutes is < 5 or > 1440)
            throw ApiException.Invalid("DurationMinutes must be between 5 and 1440.");
    }

    private static void ValidateNotes(string? notes, string? color)
    {
        if (notes?.Length > 2000)
            throw ApiException.Invalid("Notes must be at most 2000 characters.");
        if (color?.Length > 20)
            throw ApiException.Invalid("Color must be at most 20 characters.");
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static async Task<Page<TView>> PlannerPageAsync<T, TView>(IOrderedQueryable<T> rows, PlannerQuery query,
        Func<T, TView> map, CancellationToken ct) where T : class, IUserRecord
    {
        var count = await rows.CountAsync(ct);
        var page = await rows.ThenBy(x => x.Id).Skip((query.PageNumber - 1) * query.PageSize).Take(query.PageSize).ToListAsync(ct);
        return new(page.Select(map).ToArray(), query.PageNumber, query.PageSize, count);
    }
}
