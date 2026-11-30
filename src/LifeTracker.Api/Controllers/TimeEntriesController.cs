using System.ComponentModel.DataAnnotations;
using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace LifeTracker.Api.Controllers;

[Route("api/v1/time-entries")]
public sealed class TimeEntriesController(WorkService work) : ApiControllerBase
{
    [HttpGet]
    public async Task<ApiResponse<Page<TimeEntryView>>> List([FromQuery] ListQuery query, CancellationToken ct) =>
        ApiResponse<Page<TimeEntryView>>.Ok(await work.EntriesAsync(UserId, query, ct));

    [HttpGet("{id:guid}")]
    public async Task<ApiResponse<TimeEntryView>> Get(Guid id, CancellationToken ct) =>
        ApiResponse<TimeEntryView>.Ok(await work.GetAsync<TimeEntry, TimeEntryView>(UserId, id, TimeEntryView.From, ct));

    [HttpPost]
    public async Task<ActionResult<ApiResponse<TimeEntryView>>> Create(CreateResource<TimeEntryInput> request, CancellationToken ct)
    {
        var id = request.Id ?? Guid.CreateVersion7();
        var result = await work.SaveEntryAsync(UserId, id, 0, request.Data, ct);
        return CreatedAtAction(nameof(Get), new { id }, ApiResponse<TimeEntryView>.Ok(result));
    }

    [HttpPut("{id:guid}")]
    public async Task<ApiResponse<TimeEntryView>> Update(Guid id, UpdateResource<TimeEntryInput> request, CancellationToken ct) =>
        ApiResponse<TimeEntryView>.Ok(await work.SaveEntryAsync(UserId, id, request.Version, request.Data, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery, Range(1, long.MaxValue)] long version, CancellationToken ct)
    {
        await work.DeleteAsync(UserId, nameof(TimeEntry), id, version, ct);
        return NoContent();
    }
}
