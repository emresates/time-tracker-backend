using FluentValidation;
using LifeTracker.Api.Common;
using LifeTracker.Api.Data;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using Microsoft.EntityFrameworkCore;
using TaskStatus = LifeTracker.Api.Models.TaskStatus;

namespace LifeTracker.Api.Services;

public sealed partial class WorkService(AppDbContext db, TimeProvider clock, IValidator<ActivityInput> activityValidator)
{
    public Task<Page<CategoryView>> CategoriesAsync(Guid user, ListQuery query, CancellationToken ct)
    {
        var rows = Read<Category>(user);
        if (!query.IncludeArchived)
            rows = rows.Where(x => !x.IsArchived);
        if (query.Search is { Length: > 0 } search)
        {
            var pattern = Pattern(search);
            rows = rows.Where(x => EF.Functions.ILike(x.Name, pattern, "\\"));
        }
        return PageAsync(query.Descending ? rows.OrderByDescending(x => x.SortOrder) : rows.OrderBy(x => x.SortOrder),
            query, CategoryView.From, ct);
    }

    public Task<Page<ProjectView>> ProjectsAsync(Guid user, ListQuery query, CancellationToken ct)
    {
        var rows = Read<Project>(user);
        if (!query.IncludeArchived && query.ProjectStatus is null)
            rows = rows.Where(x => x.Status != ProjectStatus.Archived);
        if (query.CategoryId is { } category)
            rows = rows.Where(x => x.CategoryId == category);
        if (query.ProjectStatus is { } status)
            rows = rows.Where(x => x.Status == status);
        if (query.Priority is { } priority)
            rows = rows.Where(x => x.Priority == priority);
        if (query.Search is { Length: > 0 } search)
        {
            var pattern = Pattern(search);
            rows = rows.Where(x => EF.Functions.ILike(x.Name, pattern, "\\"));
        }
        return PageAsync(query.Descending ? rows.OrderByDescending(x => x.SortOrder) : rows.OrderBy(x => x.SortOrder),
            query, ProjectView.From, ct);
    }

    public Task<Page<TaskView>> TasksAsync(Guid user, ListQuery query, CancellationToken ct)
    {
        var rows = Read<ProjectTask>(user);
        if (!query.IncludeArchived)
            rows = rows.Where(x => db.Projects.Any(p => p.Id == x.ProjectId && p.Status != ProjectStatus.Archived && p.DeletedAt == null));
        if (query.ProjectId is { } project)
            rows = rows.Where(x => x.ProjectId == project);
        if (query.TaskStatus is { } status)
            rows = rows.Where(x => x.Status == status);
        if (query.Priority is { } priority)
            rows = rows.Where(x => x.Priority == priority);
        if (query.Search is { Length: > 0 } search)
        {
            var pattern = Pattern(search);
            rows = rows.Where(x => EF.Functions.ILike(x.Title, pattern, "\\"));
        }
        return PageAsync(query.Descending ? rows.OrderByDescending(x => x.SortOrder) : rows.OrderBy(x => x.SortOrder),
            query, TaskView.From, ct);
    }

    public Task<Page<TimeEntryView>> EntriesAsync(Guid user, ListQuery query, CancellationToken ct)
    {
        var rows = Read<TimeEntry>(user);
        if (query.ProjectId is { } project)
            rows = rows.Where(x => x.ProjectId == project);
        if (query.CategoryId is { } category)
            rows = rows.Where(x => x.CategoryId == category);
        if (query.From is { } from)
            rows = rows.Where(x => x.EndedAt > from.ToUniversalTime());
        if (query.Until is { } until)
            rows = rows.Where(x => x.StartedAt < until.ToUniversalTime());
        if (query.Search is { Length: > 0 } search)
        {
            var pattern = Pattern(search);
            rows = rows.Where(x => x.Description != null && EF.Functions.ILike(x.Description, pattern, "\\"));
        }
        return PageAsync(query.Descending ? rows.OrderByDescending(x => x.StartedAt) : rows.OrderBy(x => x.StartedAt),
            query, TimeEntryView.From, ct);
    }

    public async Task<TView> GetAsync<TEntity, TView>(Guid user, Guid id, Func<TEntity, TView> map, CancellationToken ct)
        where TEntity : class, IUserRecord =>
        map(await Read<TEntity>(user).SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw ApiException.Missing());

    public Task<CategoryView> SaveCategoryAsync(Guid user, Guid id, long version, CategoryInput input, CancellationToken ct) =>
        WriteAsync(user, () => ApplyCategoryAsync(user, id, version, input, ct), ct);

    public Task<ProjectView> SaveProjectAsync(Guid user, Guid id, long version, ProjectInput input, CancellationToken ct) =>
        WriteAsync(user, () => ApplyProjectAsync(user, id, version, input, ct), ct);

    public Task<TaskView> SaveTaskAsync(Guid user, Guid id, long version, TaskInput input, CancellationToken ct) =>
        WriteAsync(user, () => ApplyTaskAsync(user, id, version, input, ct), ct);

    public Task<TimeEntryView> SaveEntryAsync(Guid user, Guid id, long version, TimeEntryInput input, CancellationToken ct) =>
        WriteAsync(user, () => ApplyEntryAsync(user, id, version, input, ct), ct);

    public async Task<CategoryView> ApplyCategoryAsync(Guid user, Guid id, long version, CategoryInput input, CancellationToken ct)
    {
        await EnsureQuotaAsync<Category>(user, version, ct);
        var row = await LoadAsync(user, id, version, () => new Category { Name = "" }, ct);
        await ValidateTreeAsync(Read<Category>(user).Where(x => !x.IsArchived || x.Id == row.ParentCategoryId),
            id, input.ParentCategoryId, x => x.ParentCategoryId, ct);
        row.ParentCategoryId = input.ParentCategoryId;
        row.Name = input.Name.Trim();
        row.Description = input.Description;
        row.Color = input.Color;
        row.Icon = input.Icon;
        row.SortOrder = input.SortOrder;
        row.IsArchived = input.IsArchived;
        db.RecordChange(row, () => CategoryView.From(row), clock.GetUtcNow());
        return CategoryView.From(row);
    }

    public async Task<ProjectView> ApplyProjectAsync(Guid user, Guid id, long version, ProjectInput input, CancellationToken ct)
    {
        ValidateDates(input.StartDate, input.DueDate);
        ValidateRate(input.HourlyRate, input.Currency);
        await EnsureQuotaAsync<Project>(user, version, ct);
        var row = await LoadAsync(user, id, version, () => new Project { Name = "" }, ct);
        await ValidateCategoryAsync(user, input.CategoryId, row.CategoryId, ct);
        row.Name = input.Name.Trim();
        row.Description = input.Description;
        row.CategoryId = input.CategoryId;
        row.Color = input.Color;
        row.Icon = input.Icon;
        row.Status = input.Status;
        row.Priority = input.Priority;
        row.EstimatedDurationSeconds = input.EstimatedDurationSeconds;
        row.StartDate = input.StartDate;
        row.DueDate = input.DueDate;
        row.SortOrder = input.SortOrder;
        row.HourlyRate = input.HourlyRate;
        row.Currency = input.Currency;
        db.RecordChange(row, () => ProjectView.From(row), clock.GetUtcNow());
        return ProjectView.From(row);
    }

    public async Task<TaskView> ApplyTaskAsync(Guid user, Guid id, long version, TaskInput input, CancellationToken ct)
    {
        ValidateDates(input.StartDate, input.DueDate);
        await EnsureQuotaAsync<ProjectTask>(user, version, ct);
        var row = await LoadAsync(user, id, version, () => new ProjectTask { Title = "", ProjectId = input.ProjectId }, ct);
        if (row.ProjectId != input.ProjectId)
            throw ApiException.Invalid("A task cannot change projects.");
        if (!await Read<Project>(user).AnyAsync(x => x.Id == input.ProjectId &&
            (version > 0 || x.Status != ProjectStatus.Archived), ct))
            throw ApiException.Missing();

        await ValidateTreeAsync(Read<ProjectTask>(user).Where(x => x.ProjectId == input.ProjectId),
            id, input.ParentTaskId, x => x.ParentTaskId, ct);
        row.Title = input.Title.Trim();
        row.Description = input.Description;
        row.ParentTaskId = input.ParentTaskId;
        row.Status = input.Status;
        row.Priority = input.Priority;
        row.EstimatedDurationSeconds = input.EstimatedDurationSeconds;
        row.StartDate = input.StartDate;
        row.DueDate = input.DueDate;
        row.SortOrder = input.SortOrder;
        var now = clock.GetUtcNow();
        row.CompletedAt = input.Status == TaskStatus.Completed ? row.CompletedAt ?? now : null;
        db.RecordChange(row, () => TaskView.From(row), now);
        return TaskView.From(row);
    }

    public async Task<TimeEntryView> ApplyEntryAsync(Guid user, Guid id, long version, TimeEntryInput input, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var start = PostgresInstant(input.StartedAt);
        var end = PostgresInstant(input.EndedAt);
        if (start < DateTimeOffset.UnixEpoch || end < start || end > now)
            throw ApiException.Invalid("Provide a valid interval between 1970 and the current server time.");
        await EnsureQuotaAsync<TimeEntry>(user, version, ct);

        var row = await LoadAsync(user, id, version, () => new TimeEntry { Source = TimeEntrySource.Manual }, ct);
        if (row.Source != TimeEntrySource.Timer && (end == start || end - start > TimeSpan.FromDays(31)))
            throw ApiException.Invalid("Manual entries must have a positive interval of at most 31 days.");
        var duration = EntryDuration(row, start, end, input.DurationSeconds);

        var activity = await ValidateActivityAsync(user, input.Activity, row.ProjectId, row.ProjectTaskId, row.CategoryId, ct);
        row.ProjectId = activity.ProjectId;
        row.ProjectTaskId = activity.ProjectTaskId;
        row.CategoryId = activity.CategoryId;
        row.Description = activity.Description;
        row.Tags = activity.Tags!;
        row.StartedAt = start;
        row.EndedAt = end;
        row.DurationSeconds = duration;
        db.RecordChange(row, () => TimeEntryView.From(row), now);
        return TimeEntryView.From(row);
    }

    /// <summary>
    /// Tracked seconds for an entry saved with the interval [start, end]. Manual entries take the requested duration
    /// (1..span) or the whole span. Timer entries may only be narrowed inside their recorded interval and their duration
    /// never grows: an explicit value must fit 1..min(span, current), otherwise the current duration is scaled by the
    /// share of the old span that remains.
    /// </summary>
    public static long EntryDuration(TimeEntry row, DateTimeOffset start, DateTimeOffset end, long? requested)
    {
        var span = Seconds(end - start);
        if (row.Source != TimeEntrySource.Timer)
        {
            if (requested is { } manual && (manual < 1 || manual > span))
                throw ApiException.Invalid($"DurationSeconds must be between 1 and the interval length ({span} seconds).");
            return requested ?? span;
        }

        if (row.StartedAt == start && row.EndedAt == end)
        {
            if (requested is { } same && same != row.DurationSeconds)
                throw ApiException.Invalid("A timer entry's duration can change only when its interval is narrowed.");
            return row.DurationSeconds;
        }
        if (start < row.StartedAt || end > row.EndedAt || end <= start)
            throw ApiException.Invalid("Timer entry timestamps are fixed. They can only be narrowed within the recorded " +
                "interval; create a manual entry to correct its interval.");
        if (span < 1)
            throw ApiException.Invalid("A narrowed timer entry must span at least one second.");

        var limit = Math.Min(span, row.DurationSeconds);
        if (requested is { } narrowed)
        {
            if (narrowed < 1 || narrowed > limit)
                throw ApiException.Invalid($"DurationSeconds must be between 1 and {limit} seconds for this timer entry.");
            return narrowed;
        }
        var oldSpan = Seconds(row.EndedAt - row.StartedAt);
        var scaled = oldSpan <= 0 ? row.DurationSeconds : (long)((Int128)row.DurationSeconds * span / oldSpan);
        return Math.Min(Math.Max(1, scaled), row.DurationSeconds);
    }

    private static long Seconds(TimeSpan value) => value.Ticks / TimeSpan.TicksPerSecond;

    public Task<object> DeleteAsync(Guid user, string type, Guid id, long version, CancellationToken ct) =>
        WriteAsync(user, () => ApplyDeleteAsync(user, type, id, version, ct), ct);

    public async Task<object> ApplyDeleteAsync(Guid user, string type, Guid id, long version, CancellationToken ct)
    {
        IUserRecord row;
        switch (type)
        {
            case nameof(Category):
                row = await ExistingAsync<Category>(user, id, version, ct);
                if (await Read<Category>(user).AnyAsync(x => x.ParentCategoryId == id, ct))
                    throw ApiException.Conflict("has_children", "Move or delete child categories before deleting this category.");
                break;
            case nameof(Project):
                row = await ExistingAsync<Project>(user, id, version, ct);
                if (await Read<ProjectTask>(user).AnyAsync(x => x.ProjectId == id, ct))
                    throw ApiException.Conflict("has_children", "Archive the project or delete its tasks first.");
                break;
            case nameof(ProjectTask):
                row = await ExistingAsync<ProjectTask>(user, id, version, ct);
                if (await Read<ProjectTask>(user).AnyAsync(x => x.ParentTaskId == id, ct))
                    throw ApiException.Conflict("has_children", "Move or delete subtasks before deleting this task.");
                break;
            case nameof(TimeEntry):
                row = await ExistingAsync<TimeEntry>(user, id, version, ct);
                break;
            case nameof(PlannerItem):
                row = await ExistingAsync<PlannerItem>(user, id, version, ct);
                break;
            case nameof(PlannerSeries):
                row = await ExistingAsync<PlannerSeries>(user, id, version, ct);
                await DeleteSeriesOccurrencesAsync(user, id, clock.GetUtcNow(), ct);
                break;
            case nameof(PlannerOccurrence):
                row = await ExistingAsync<PlannerOccurrence>(user, id, version, ct);
                break;
            case nameof(DayTemplate):
                row = await ExistingAsync<DayTemplate>(user, id, version, ct);
                break;
            case nameof(PomodoroSession):
                row = await ExistingAsync<PomodoroSession>(user, id, version, ct);
                break;
            case nameof(Goal):
                row = await ExistingAsync<Goal>(user, id, version, ct);
                break;
            default:
                throw ApiException.Invalid("Unsupported entity type.");
        }

        if (await Read<TimerSession>(user).AnyAsync(x =>
            (x.Status == TimerStatus.Running || x.Status == TimerStatus.Paused) &&
            ((type == nameof(Category) && x.CategoryId == id) ||
             (type == nameof(Project) && x.ProjectId == id) ||
             (type == nameof(ProjectTask) && x.ProjectTaskId == id)), ct))
            throw ApiException.Conflict("active_timer", "Stop or cancel the linked timer before deleting this resource.");

        var now = clock.GetUtcNow();
        row.DeletedAt = now;
        db.RecordChange(row, () => new { row.Id }, now);
        return new { row.Id, row.Version, row.DeletedAt };
    }

    public async Task<ProjectSummary> SummaryAsync(Guid user, Guid id, CancellationToken ct)
    {
        var project = await Read<Project>(user).SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw ApiException.Missing();
        var counts = await Read<ProjectTask>(user).Where(x => x.ProjectId == id).GroupBy(_ => 1)
            .Select(g => new { Total = g.Count(), Completed = g.Count(t => t.Status == TaskStatus.Completed) })
            .SingleOrDefaultAsync(ct);
        var actual = await Read<TimeEntry>(user).Where(x => x.ProjectId == id).SumAsync(x => x.DurationSeconds, ct);
        return new(id, counts?.Total ?? 0, counts?.Completed ?? 0,
            counts is null ? 0 : Math.Round(100m * counts.Completed / counts.Total, 2), actual,
            project.EstimatedDurationSeconds, actual - project.EstimatedDurationSeconds);
    }

    public async Task<ActivityInput> ValidateActivityAsync(Guid user, ActivityInput input,
        Guid? existingProject, Guid? existingTask, Guid? existingCategory, CancellationToken ct)
    {
        var validation = await activityValidator.ValidateAsync(input, ct);
        if (!validation.IsValid)
            throw ApiException.Invalid(string.Join(" ", validation.Errors.Select(x => x.ErrorMessage)));
        var project = input.ProjectId;
        if (input.ProjectTaskId is { } taskId)
        {
            var task = await Read<ProjectTask>(user).Where(x => x.Id == taskId).Select(x => (Guid?)x.ProjectId)
                .SingleOrDefaultAsync(ct) ?? throw ApiException.Missing();
            if (project.HasValue && project != task)
                throw ApiException.Invalid("The task belongs to a different project.");
            project = task;
        }

        if (project is { } projectId && !await Read<Project>(user).AnyAsync(x => x.Id == projectId &&
            (x.Status != ProjectStatus.Archived || (project == existingProject && input.ProjectTaskId == existingTask)), ct))
            throw ApiException.Missing();

        await ValidateCategoryAsync(user, input.CategoryId, existingCategory, ct);
        string[] tags = input.Tags ?? [];

        return input with { ProjectId = project, Tags = tags.Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
    }

    /// <summary>Rejects creating a record (version zero) once the account holds its quota of live records of that type.</summary>
    public async Task EnsureQuotaAsync<T>(Guid user, long version, CancellationToken ct) where T : class, IUserRecord
    {
        if (version != 0)
            return;
        var (limit, label) = UserQuotas.For<T>();
        if (await Read<T>(user).CountAsync(ct) >= limit)
            throw ApiException.QuotaExceeded($"An account can keep up to {limit} {label}.");
    }

    public static DateTimeOffset PostgresInstant(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks % 10));
    }

    private async Task<T> WriteAsync<T>(Guid user, Func<Task<T>> operation, CancellationToken ct)
    {
        await using var transaction = await db.BeginUserWriteAsync(user, ct);
        var result = await operation();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    private async Task<T> LoadAsync<T>(Guid user, Guid id, long version, Func<T> create, CancellationToken ct)
        where T : class, IUserRecord
    {
        if (id == Guid.Empty)
            throw ApiException.Invalid("Id must be a non-empty UUID.");
        if (version > 0)
            return await ExistingAsync<T>(user, id, version, ct);

        if (await db.Set<T>().AsNoTracking().AnyAsync(x => x.UserId == user && x.Id == id, ct))
            throw ApiException.Conflict("duplicate_resource", "This identifier has already been used.");
        var row = create();
        row.Id = id;
        row.UserId = user;
        db.Add(row);
        return row;
    }

    private async Task<T> ExistingAsync<T>(Guid user, Guid id, long version, CancellationToken ct) where T : class, IUserRecord
    {
        var row = await db.Set<T>().SingleOrDefaultAsync(x => x.Id == id && x.UserId == user && x.DeletedAt == null, ct)
            ?? throw ApiException.Missing();
        if (row.Version != version)
            throw ApiException.Conflict("version_conflict", "Resource changed. Pull the latest version and retry.");
        return row;
    }

    private IQueryable<T> Read<T>(Guid user) where T : class, IUserRecord =>
        db.Set<T>().AsNoTracking().Where(x => x.UserId == user && x.DeletedAt == null);

    private async Task ValidateCategoryAsync(Guid user, Guid? id, Guid? existing, CancellationToken ct)
    {
        if (id.HasValue && !await Read<Category>(user).AnyAsync(x => x.Id == id && (!x.IsArchived || x.Id == existing), ct))
            throw ApiException.Missing();
    }

    private static async Task ValidateTreeAsync<T>(IQueryable<T> rows, Guid id, Guid? parent, Func<T, Guid?> next,
        CancellationToken ct) where T : class, IUserRecord
    {
        var seen = new HashSet<Guid> { id };
        while (parent is { } parentId)
        {
            if (!seen.Add(parentId) || seen.Count > 32)
                throw ApiException.Invalid("The hierarchy would contain a cycle or exceed 31 ancestors.");
            var row = await rows.SingleOrDefaultAsync(x => x.Id == parentId, ct) ?? throw ApiException.Missing();
            parent = next(row);
        }
    }

    public const decimal MaxHourlyRate = 1_000_000m;

    /// <summary>
    /// HourlyRate is 0 to 1,000,000 with at most two decimals (stored as numeric(12,2)). Currency is an ISO 4217 code of
    /// three uppercase ASCII letters and is required when a rate is set.
    /// </summary>
    public static void ValidateRate(decimal? rate, string? currency)
    {
        if (rate is { } value && (value < 0 || value > MaxHourlyRate || decimal.Round(value, 2) != value))
            throw ApiException.Invalid("HourlyRate must be between 0 and 1000000 with at most two decimals.");
        if (currency is not null && (currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper)))
            throw ApiException.Invalid("Currency must be an ISO 4217 code of three uppercase letters.");
        if (rate.HasValue && currency is null)
            throw ApiException.Invalid("Currency is required when HourlyRate is set.");
    }

    private static void ValidateDates(DateOnly? start, DateOnly? due)
    {
        if (start is { } first && due is { } last && last < first)
            throw ApiException.Invalid("DueDate must be on or after StartDate.");
    }

    private static async Task<Page<TView>> PageAsync<T, TView>(IOrderedQueryable<T> rows, ListQuery query,
        Func<T, TView> map, CancellationToken ct) where T : class, IUserRecord
    {
        var count = await rows.CountAsync(ct);
        var page = await rows.ThenBy(x => x.Id).Skip((query.PageNumber - 1) * query.PageSize).Take(query.PageSize).ToListAsync(ct);
        return new(page.Select(map).ToArray(), query.PageNumber, query.PageSize, count);
    }

    private static string Pattern(string search) => "%" + search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
}
