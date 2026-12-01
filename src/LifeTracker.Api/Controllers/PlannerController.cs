using System.ComponentModel.DataAnnotations;
using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace LifeTracker.Api.Controllers;

/// <summary>One-off planned blocks. Dates are calendar days; minutes are local wall-clock minutes after midnight.</summary>
[Route("api/v1/planner/items")]
public sealed class PlannerItemsController(WorkService work) : ApiControllerBase
{
    [HttpGet]
    public async Task<ApiResponse<Page<PlannerItemView>>> List([FromQuery] PlannerQuery query, CancellationToken ct) =>
        ApiResponse<Page<PlannerItemView>>.Ok(await work.PlannerItemsAsync(UserId, query, ct));

    [HttpGet("{id:guid}")]
    public async Task<ApiResponse<PlannerItemView>> Get(Guid id, CancellationToken ct) =>
        ApiResponse<PlannerItemView>.Ok(await work.GetAsync<PlannerItem, PlannerItemView>(UserId, id, PlannerItemView.From, ct));

    [HttpPost]
    public async Task<ActionResult<ApiResponse<PlannerItemView>>> Create(CreateResource<PlannerItemInput> request, CancellationToken ct)
    {
        var id = request.Id ?? Guid.CreateVersion7();
        var result = await work.SavePlannerItemAsync(UserId, id, 0, request.Data, ct);
        return CreatedAtAction(nameof(Get), new { id }, ApiResponse<PlannerItemView>.Ok(result));
    }

    [HttpPut("{id:guid}")]
    public async Task<ApiResponse<PlannerItemView>> Update(Guid id, UpdateResource<PlannerItemInput> request, CancellationToken ct) =>
        ApiResponse<PlannerItemView>.Ok(await work.SavePlannerItemAsync(UserId, id, request.Version, request.Data, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery, Range(1, long.MaxValue)] long version, CancellationToken ct)
    {
        await work.DeleteAsync(UserId, nameof(PlannerItem), id, version, ct);
        return NoContent();
    }
}

/// <summary>Recurring blocks. Clients expand occurrences from the rule; deleting a series deletes its occurrence changes.</summary>
[Route("api/v1/planner/series")]
public sealed class PlannerSeriesController(WorkService work) : ApiControllerBase
{
    [HttpGet]
    public async Task<ApiResponse<Page<PlannerSeriesView>>> List([FromQuery] PlannerQuery query, CancellationToken ct) =>
        ApiResponse<Page<PlannerSeriesView>>.Ok(await work.PlannerSeriesAsync(UserId, query, ct));

    [HttpGet("{id:guid}")]
    public async Task<ApiResponse<PlannerSeriesView>> Get(Guid id, CancellationToken ct) =>
        ApiResponse<PlannerSeriesView>.Ok(await work.GetAsync<PlannerSeries, PlannerSeriesView>(UserId, id, PlannerSeriesView.From, ct));

    [HttpPost]
    public async Task<ActionResult<ApiResponse<PlannerSeriesView>>> Create(CreateResource<PlannerSeriesInput> request, CancellationToken ct)
    {
        var id = request.Id ?? Guid.CreateVersion7();
        var result = await work.SavePlannerSeriesAsync(UserId, id, 0, request.Data, ct);
        return CreatedAtAction(nameof(Get), new { id }, ApiResponse<PlannerSeriesView>.Ok(result));
    }

    [HttpPut("{id:guid}")]
    public async Task<ApiResponse<PlannerSeriesView>> Update(Guid id, UpdateResource<PlannerSeriesInput> request, CancellationToken ct) =>
        ApiResponse<PlannerSeriesView>.Ok(await work.SavePlannerSeriesAsync(UserId, id, request.Version, request.Data, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery, Range(1, long.MaxValue)] long version, CancellationToken ct)
    {
        await work.DeleteAsync(UserId, nameof(PlannerSeries), id, version, ct);
        return NoContent();
    }
}

/// <summary>Per-date changes to one occurrence of a series (skip, done, other time, length or title).</summary>
[Route("api/v1/planner/occurrences")]
public sealed class PlannerOccurrencesController(WorkService work) : ApiControllerBase
{
    [HttpGet]
    public async Task<ApiResponse<Page<PlannerOccurrenceView>>> List([FromQuery] PlannerQuery query, CancellationToken ct) =>
        ApiResponse<Page<PlannerOccurrenceView>>.Ok(await work.PlannerOccurrencesAsync(UserId, query, ct));

    [HttpGet("{id:guid}")]
    public async Task<ApiResponse<PlannerOccurrenceView>> Get(Guid id, CancellationToken ct) =>
        ApiResponse<PlannerOccurrenceView>.Ok(await work.GetAsync<PlannerOccurrence, PlannerOccurrenceView>(UserId, id, PlannerOccurrenceView.From, ct));

    [HttpPost]
    public async Task<ActionResult<ApiResponse<PlannerOccurrenceView>>> Create(CreateResource<PlannerOccurrenceInput> request, CancellationToken ct)
    {
        var id = request.Id ?? Guid.CreateVersion7();
        var result = await work.SavePlannerOccurrenceAsync(UserId, id, 0, request.Data, ct);
        return CreatedAtAction(nameof(Get), new { id }, ApiResponse<PlannerOccurrenceView>.Ok(result));
    }

    [HttpPut("{id:guid}")]
    public async Task<ApiResponse<PlannerOccurrenceView>> Update(Guid id, UpdateResource<PlannerOccurrenceInput> request, CancellationToken ct) =>
        ApiResponse<PlannerOccurrenceView>.Ok(await work.SavePlannerOccurrenceAsync(UserId, id, request.Version, request.Data, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery, Range(1, long.MaxValue)] long version, CancellationToken ct)
    {
        await work.DeleteAsync(UserId, nameof(PlannerOccurrence), id, version, ct);
        return NoContent();
    }
}

/// <summary>Day templates: named day plans. Clients apply one to a date by creating planner items from its blocks.</summary>
[Route("api/v1/planner/templates")]
public sealed class DayTemplatesController(WorkService work) : ApiControllerBase
{
    [HttpGet]
    public async Task<ApiResponse<Page<DayTemplateView>>> List([FromQuery] PlannerQuery query, CancellationToken ct) =>
        ApiResponse<Page<DayTemplateView>>.Ok(await work.DayTemplatesAsync(UserId, query, ct));

    [HttpGet("{id:guid}")]
    public async Task<ApiResponse<DayTemplateView>> Get(Guid id, CancellationToken ct) =>
        ApiResponse<DayTemplateView>.Ok(await work.GetAsync<DayTemplate, DayTemplateView>(UserId, id, DayTemplateView.From, ct));

    [HttpPost]
    public async Task<ActionResult<ApiResponse<DayTemplateView>>> Create(CreateResource<DayTemplateInput> request, CancellationToken ct)
    {
        var id = request.Id ?? Guid.CreateVersion7();
        var result = await work.SaveDayTemplateAsync(UserId, id, 0, request.Data, ct);
        return CreatedAtAction(nameof(Get), new { id }, ApiResponse<DayTemplateView>.Ok(result));
    }

    [HttpPut("{id:guid}")]
    public async Task<ApiResponse<DayTemplateView>> Update(Guid id, UpdateResource<DayTemplateInput> request, CancellationToken ct) =>
        ApiResponse<DayTemplateView>.Ok(await work.SaveDayTemplateAsync(UserId, id, request.Version, request.Data, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery, Range(1, long.MaxValue)] long version, CancellationToken ct)
    {
        await work.DeleteAsync(UserId, nameof(DayTemplate), id, version, ct);
        return NoContent();
    }
}
