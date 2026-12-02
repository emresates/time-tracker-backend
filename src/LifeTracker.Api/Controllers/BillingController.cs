using System.Text.Json;
using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace LifeTracker.Api.Controllers;

/// <summary>Premium entitlement through RevenueCat.</summary>
[Route("api/v1/billing")]
[EnableRateLimiting("billing")]
public sealed class BillingController(BillingService billing, BillingSettings settings, IHostEnvironment environment) : ApiControllerBase
{
    /// <summary>
    /// RevenueCat webhook. 404 unless RevenueCat:WebhookAuthorization is configured; the Authorization header must equal it.
    /// Every authenticated, well-formed event answers 200 (also unknown users and duplicates) so RevenueCat stops retrying.
    /// </summary>
    [AllowAnonymous, HttpPost("revenuecat/webhook")]
    [EnableRateLimiting("webhook")]
    public async Task<ApiResponse<WebhookResult>> Webhook(CancellationToken ct)
    {
        if (!settings.WebhookEnabled)
            throw ApiException.Missing();
        if (!PremiumRules.Authorized(Request.Headers.Authorization.ToString(), settings.WebhookAuthorization))
            throw new ApiException(401, "unauthorized", "Invalid webhook authorization.");
        RevenueCatWebhook? body;
        try
        {
            body = await Request.ReadFromJsonAsync<RevenueCatWebhook>(ApiJson.Options, ct);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw ApiException.Invalid("The body is not a RevenueCat webhook.");
        }
        if (body?.Event is not { } payload)
            throw ApiException.Invalid("The body is not a RevenueCat webhook.");
        return ApiResponse<WebhookResult>.Ok(new(await billing.HandleWebhookAsync(payload, ct)));
    }

    /// <summary>Re-reads the caller from the RevenueCat REST API when a secret key is configured; returns the premium state.</summary>
    [HttpPost("refresh")]
    public async Task<ApiResponse<PremiumStatus>> Refresh(CancellationToken ct) =>
        ApiResponse<PremiumStatus>.Ok(await billing.RefreshAsync(UserId, ct));

    /// <summary>Development environment only: grants premium for 30 days or revokes it. 404 elsewhere.</summary>
    [HttpPost("dev/premium")]
    public async Task<ApiResponse<PremiumStatus>> DevPremium(DevPremiumRequest request, CancellationToken ct)
    {
        if (!environment.IsDevelopment())
            throw ApiException.Missing();
        return ApiResponse<PremiumStatus>.Ok(await billing.SetDevelopmentPremiumAsync(UserId, request.Active, ct));
    }
}
