using System.ComponentModel.DataAnnotations;
using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace LifeTracker.Api.Controllers;

/// <summary>Daily and weekly time goals, ordered by title. Archived goals are listed with includeArchived=true.</summary>
[Route("api/v1/goals")]
public sealed class GoalsController(WorkService work) : ApiControllerBase
{
    [HttpGet]
    public async Task<ApiResponse<Page<GoalView>>> List([FromQuery] GoalQuery query, CancellationToken ct) =>
        ApiResponse<Page<GoalView>>.Ok(await work.GoalsAsync(UserId, query, ct));

    [HttpGet("{id:guid}")]
    public async Task<ApiResponse<GoalView>> Get(Guid id, CancellationToken ct) =>
        ApiResponse<GoalView>.Ok(await work.GetAsync<Goal, GoalView>(UserId, id, GoalView.From, ct));

    [HttpPost]
    public async Task<ActionResult<ApiResponse<GoalView>>> Create(CreateResource<GoalInput> request, CancellationToken ct)
    {
        var id = request.Id ?? Guid.CreateVersion7();
        var result = await work.SaveGoalAsync(UserId, id, 0, request.Data, ct);
        return CreatedAtAction(nameof(Get), new { id }, ApiResponse<GoalView>.Ok(result));
    }

    [HttpPut("{id:guid}")]
    public async Task<ApiResponse<GoalView>> Update(Guid id, UpdateResource<GoalInput> request, CancellationToken ct) =>
        ApiResponse<GoalView>.Ok(await work.SaveGoalAsync(UserId, id, request.Version, request.Data, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery, Range(1, long.MaxValue)] long version, CancellationToken ct)
    {
        await work.DeleteAsync(UserId, nameof(Goal), id, version, ct);
        return NoContent();
    }
}
