using System.Text.Json.Serialization;

namespace LifeTracker.Api.DTOs;

/// <summary>
/// Premium entitlement of the account. Active when ExpiresAt is in the future; lifetime purchases carry
/// 9999-12-31T23:59:59Z. WillRenew is false for cancelled subscriptions and one-off purchases.
/// </summary>
public sealed record PremiumStatus(bool Active, DateTimeOffset? ExpiresAt, string? ProductId, bool WillRenew);

public sealed record DevPremiumRequest(bool Active);

public enum WebhookOutcome { Applied, Duplicate, Stale, Ignored }

public sealed record WebhookResult(WebhookOutcome Outcome);

/// <summary>The RevenueCat webhook body; only the fields the API uses.</summary>
public sealed class RevenueCatWebhook
{
    [JsonPropertyName("event")] public RevenueCatEventPayload? Event { get; init; }
}

public sealed class RevenueCatEventPayload
{
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("type")] public string? Type { get; init; }
    [JsonPropertyName("app_user_id")] public string? AppUserId { get; init; }
    [JsonPropertyName("original_app_user_id")] public string? OriginalAppUserId { get; init; }
    [JsonPropertyName("aliases")] public string[]? Aliases { get; init; }
    [JsonPropertyName("transferred_from")] public string[]? TransferredFrom { get; init; }
    [JsonPropertyName("transferred_to")] public string[]? TransferredTo { get; init; }
    [JsonPropertyName("entitlement_ids")] public string[]? EntitlementIds { get; init; }
    [JsonPropertyName("product_id")] public string? ProductId { get; init; }
    [JsonPropertyName("expiration_at_ms")] public long? ExpirationAtMs { get; init; }
    [JsonPropertyName("event_timestamp_ms")] public long? EventTimestampMs { get; init; }
    [JsonPropertyName("environment")] public string? Environment { get; init; }
}
