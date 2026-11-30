using System.ComponentModel.DataAnnotations;
using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace LifeTracker.Api.Controllers;

[Route("api/v1/tasks")]
public sealed class TasksController(WorkService work) : ApiControllerBase
{
    [HttpGet]
    public async Task<ApiResponse<Page<TaskView>>> List([FromQuery] ListQuery query, CancellationToken ct) =>
        ApiResponse<Page<TaskView>>.Ok(await work.TasksAsync(UserId, query, ct));

    [HttpGet("{id:guid}")]
    public async Task<ApiResponse<TaskView>> Get(Guid id, CancellationToken ct) =>
        ApiResponse<TaskView>.Ok(await work.GetAsync<ProjectTask, TaskView>(UserId, id, TaskView.From, ct));

    [HttpPost]
    public async Task<ActionResult<ApiResponse<TaskView>>> Create(CreateResource<TaskInput> request, CancellationToken ct)
    {
        var id = request.Id ?? Guid.CreateVersion7();
        var result = await work.SaveTaskAsync(UserId, id, 0, request.Data, ct);
        return CreatedAtAction(nameof(Get), new { id }, ApiResponse<TaskView>.Ok(result));
    }

    [HttpPut("{id:guid}")]
    public async Task<ApiResponse<TaskView>> Update(Guid id, UpdateResource<TaskInput> request, CancellationToken ct) =>
        ApiResponse<TaskView>.Ok(await work.SaveTaskAsync(UserId, id, request.Version, request.Data, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery, Range(1, long.MaxValue)] long version, CancellationToken ct)
    {
        await work.DeleteAsync(UserId, nameof(ProjectTask), id, version, ct);
        return NoContent();
    }
}
