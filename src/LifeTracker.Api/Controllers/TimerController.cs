using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace LifeTracker.Api.Controllers;

[Route("api/v1/timer")]
public sealed class TimerController(TimerService timers) : ApiControllerBase
{
    [HttpGet("active")]
    public async Task<ApiResponse<TimerView?>> Active(CancellationToken ct) =>
        ApiResponse<TimerView?>.Ok(await timers.ActiveAsync(UserId, ct));

    [HttpPost("start")]
    public async Task<ApiResponse<TimerView>> Start(TimerStart request, CancellationToken ct) =>
        ApiResponse<TimerView>.Ok(await timers.StartAsync(UserId, DeviceId, request, ct));

    [HttpPost("repeat")]
    public async Task<ApiResponse<TimerView>> Repeat(TimerRepeat request, CancellationToken ct) =>
        ApiResponse<TimerView>.Ok(await timers.RepeatAsync(UserId, DeviceId, request, ct));

    [HttpPost("switch")]
    public async Task<ApiResponse<TimerView>> Switch(TimerSwitch request, CancellationToken ct) =>
        ApiResponse<TimerView>.Ok(await timers.SwitchAsync(UserId, DeviceId, request, ct));

    [HttpPost("pause")]
    public Task<ApiResponse<TimerView>> Pause(TimerCommand request, CancellationToken ct) =>
        Transition(request, TimerStatus.Paused, ct);

    [HttpPost("resume")]
    public Task<ApiResponse<TimerView>> Resume(TimerCommand request, CancellationToken ct) =>
        Transition(request, TimerStatus.Running, ct);

    [HttpPost("stop")]
    public Task<ApiResponse<TimerView>> Stop(TimerCommand request, CancellationToken ct) =>
        Transition(request, TimerStatus.Stopped, ct);

    [HttpPost("cancel")]
    public Task<ApiResponse<TimerView>> Cancel(TimerCommand request, CancellationToken ct) =>
        Transition(request, TimerStatus.Cancelled, ct);

    private async Task<ApiResponse<TimerView>> Transition(TimerCommand request, TimerStatus target, CancellationToken ct) =>
        ApiResponse<TimerView>.Ok(await timers.TransitionAsync(UserId, DeviceId, request, target, ct));
}
