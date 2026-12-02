using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace LifeTracker.Api.Controllers;

/// <summary>Read-only reports over the user's time entries and pomodoro sessions. Premium only (403 premium_required).</summary>
[Route("api/v1/analytics")]
public sealed class AnalyticsController(AnalyticsService analytics, BillingService billing) : ApiControllerBase
{
    [HttpGet("report")]
    public async Task<ApiResponse<AnalyticsReport>> Report([FromQuery] AnalyticsQuery query, CancellationToken ct)
    {
        await billing.EnsurePremiumAsync(UserId, ct);
        return ApiResponse<AnalyticsReport>.Ok(await analytics.ReportAsync(UserId, query, ct));
    }
}
