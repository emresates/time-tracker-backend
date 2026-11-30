using System.ComponentModel.DataAnnotations;
using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace LifeTracker.Api.Controllers;

[Route("api/v1/projects")]
public sealed class ProjectsController(WorkService work) : ApiControllerBase
{
    [HttpGet]
    public async Task<ApiResponse<Page<ProjectView>>> List([FromQuery] ListQuery query, CancellationToken ct) =>
        ApiResponse<Page<ProjectView>>.Ok(await work.ProjectsAsync(UserId, query, ct));

    [HttpGet("{id:guid}")]
    public async Task<ApiResponse<ProjectView>> Get(Guid id, CancellationToken ct) =>
        ApiResponse<ProjectView>.Ok(await work.GetAsync<Project, ProjectView>(UserId, id, ProjectView.From, ct));

    [HttpPost]
    public async Task<ActionResult<ApiResponse<ProjectView>>> Create(CreateResource<ProjectInput> request, CancellationToken ct)
    {
        var id = request.Id ?? Guid.CreateVersion7();
        var result = await work.SaveProjectAsync(UserId, id, 0, request.Data, ct);
        return CreatedAtAction(nameof(Get), new { id }, ApiResponse<ProjectView>.Ok(result));
    }

    [HttpPut("{id:guid}")]
    public async Task<ApiResponse<ProjectView>> Update(Guid id, UpdateResource<ProjectInput> request, CancellationToken ct) =>
        ApiResponse<ProjectView>.Ok(await work.SaveProjectAsync(UserId, id, request.Version, request.Data, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery, Range(1, long.MaxValue)] long version, CancellationToken ct)
    {
        await work.DeleteAsync(UserId, nameof(Project), id, version, ct);
        return NoContent();
    }

    [HttpGet("{id:guid}/summary")]
    public async Task<ApiResponse<ProjectSummary>> Summary(Guid id, CancellationToken ct) =>
        ApiResponse<ProjectSummary>.Ok(await work.SummaryAsync(UserId, id, ct));
}
