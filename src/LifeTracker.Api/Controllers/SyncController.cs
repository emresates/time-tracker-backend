using System.ComponentModel.DataAnnotations;
using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Synchronization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace LifeTracker.Api.Controllers;

[Route("api/v1/sync")]
[EnableRateLimiting("sync")]
public sealed class SyncController(SyncService sync) : ApiControllerBase
{
    [HttpPost("push")]
    public async Task<ApiResponse<IReadOnlyList<MutationResult>>> Push(SyncPush request, CancellationToken ct) =>
        ApiResponse<IReadOnlyList<MutationResult>>.Ok(await sync.PushAsync(UserId, DeviceId, request.Mutations, ct));

    [HttpGet("pull")]
    public async Task<ApiResponse<SyncPage>> Pull([Range(0, long.MaxValue)] long after = 0,
        [Range(1, 250)] int pageSize = 100, CancellationToken ct = default) =>
        ApiResponse<SyncPage>.Ok(await sync.PullAsync(UserId, after, pageSize, ct));

    [HttpGet("bootstrap")]
    public async Task<ApiResponse<SyncPage>> Bootstrap([Range(1, 250)] int pageSize = 100, CancellationToken ct = default) =>
        ApiResponse<SyncPage>.Ok(await sync.PullAsync(UserId, 0, pageSize, ct));

    [HttpGet("status")]
    public async Task<ApiResponse<SyncStatus>> Status(CancellationToken ct) =>
        ApiResponse<SyncStatus>.Ok(await sync.StatusAsync(UserId, DeviceId, ct));
}
