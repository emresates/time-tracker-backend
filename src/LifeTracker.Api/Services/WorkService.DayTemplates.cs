using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace LifeTracker.Api.Services;

/// <summary>Day templates: named day plans that clients apply to a date as one-off planner blocks.</summary>
public sealed partial class WorkService
{
    public const int MaxDayTemplates = 50;
    public const int MaxDayTemplateBlocks = 50;
    private const int MaxDayTemplateName = 60;

    public Task<Page<DayTemplateView>> DayTemplatesAsync(Guid user, PlannerQuery query, CancellationToken ct) =>
        PlannerPageAsync(Read<DayTemplate>(user).OrderBy(x => x.Name), query, DayTemplateView.From, ct);

    public Task<DayTemplateView> SaveDayTemplateAsync(Guid user, Guid id, long version, DayTemplateInput input, CancellationToken ct) =>
        WriteAsync(user, () => ApplyDayTemplateAsync(user, id, version, input, ct), ct);

    public async Task<DayTemplateView> ApplyDayTemplateAsync(Guid user, Guid id, long version, DayTemplateInput input, CancellationToken ct)
    {
        var name = input.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > MaxDayTemplateName)
            throw ApiException.Invalid($"Name must contain 1 to {MaxDayTemplateName} characters.");
        var blocks = input.Blocks ?? [];
        if (blocks.Length is < 1 or > MaxDayTemplateBlocks)
            throw ApiException.Invalid($"Blocks must contain 1 to {MaxDayTemplateBlocks} blocks.");
        foreach (var block in blocks)
        {
            if (block is null)
                throw ApiException.Invalid("Blocks cannot contain null.");
            PlannerTitle(block.Title);
            ValidateBlock(block.StartMinute, block.DurationMinutes);
            ValidateNotes(block.Notes, block.Color);
        }

        var row = await LoadAsync(user, id, version, () => new DayTemplate { Name = "" }, ct);
        if (row.Version == 0 && await Read<DayTemplate>(user).CountAsync(ct) >= MaxDayTemplates)
            throw ApiException.Invalid($"An account can keep up to {MaxDayTemplates} day templates.");
        await ValidateTemplateLinksAsync(user, blocks, ct);

        row.Name = name;
        row.Blocks = blocks
            .OrderBy(x => x.StartMinute).ThenBy(x => x.DurationMinutes)
            .Select(x => new DayTemplateBlock
            {
                Title = PlannerTitle(x.Title), Notes = Blank(x.Notes), StartMinute = x.StartMinute, DurationMinutes = x.DurationMinutes,
                Color = x.Color, ProjectId = x.ProjectId, CategoryId = x.CategoryId,
            })
            .ToList();
        db.RecordChange(row, () => DayTemplateView.From(row), clock.GetUtcNow());
        return DayTemplateView.From(row);
    }

    /// <summary>
    /// Linked projects and categories must belong to the user. Archived ones are allowed: a template outlives the
    /// state of what it links to, and clients drop links that no longer exist when they apply it.
    /// </summary>
    private async Task ValidateTemplateLinksAsync(Guid user, DayTemplateBlockInput[] blocks, CancellationToken ct)
    {
        var projects = blocks.Where(x => x.ProjectId.HasValue).Select(x => x.ProjectId!.Value).Distinct().ToArray();
        if (projects.Length > 0 && await Read<Project>(user).CountAsync(x => projects.Contains(x.Id), ct) != projects.Length)
            throw ApiException.Missing();
        var categories = blocks.Where(x => x.CategoryId.HasValue).Select(x => x.CategoryId!.Value).Distinct().ToArray();
        if (categories.Length > 0 && await Read<Category>(user).CountAsync(x => categories.Contains(x.Id), ct) != categories.Length)
            throw ApiException.Missing();
    }
}
