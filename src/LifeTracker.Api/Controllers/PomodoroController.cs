using System.ComponentModel.DataAnnotations;
using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace LifeTracker.Api.Controllers;

/// <summary>Finished pomodoro sessions. The list window (from, to) filters on StartedAt.</summary>
[Route("api/v1/pomodoro/sessions")]
public sealed class PomodoroSessionsController(WorkService work) : ApiControllerBase
{
    [HttpGet]
    public async Task<ApiResponse<Page<PomodoroSessionView>>> List([FromQuery] PomodoroQuery query, CancellationToken ct) =>
        ApiResponse<Page<PomodoroSessionView>>.Ok(await work.PomodoroSessionsAsync(UserId, query, ct));

    [HttpGet("{id:guid}")]
    public async Task<ApiResponse<PomodoroSessionView>> Get(Guid id, CancellationToken ct) =>
        ApiResponse<PomodoroSessionView>.Ok(await work.GetAsync<PomodoroSession, PomodoroSessionView>(UserId, id, PomodoroSessionView.From, ct));

    [HttpPost]
    public async Task<ActionResult<ApiResponse<PomodoroSessionView>>> Create(CreateResource<PomodoroSessionInput> request, CancellationToken ct)
    {
        var id = request.Id ?? Guid.CreateVersion7();
        var result = await work.SavePomodoroSessionAsync(UserId, id, 0, request.Data, ct);
        return CreatedAtAction(nameof(Get), new { id }, ApiResponse<PomodoroSessionView>.Ok(result));
    }

    [HttpPut("{id:guid}")]
    public async Task<ApiResponse<PomodoroSessionView>> Update(Guid id, UpdateResource<PomodoroSessionInput> request, CancellationToken ct) =>
        ApiResponse<PomodoroSessionView>.Ok(await work.SavePomodoroSessionAsync(UserId, id, request.Version, request.Data, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery, Range(1, long.MaxValue)] long version, CancellationToken ct)
    {
        await work.DeleteAsync(UserId, nameof(PomodoroSession), id, version, ct);
        return NoContent();
    }
}
