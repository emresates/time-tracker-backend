using System.Text.Json;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using Xunit;

namespace LifeTracker.UnitTests;

public sealed class BillingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Alice = Guid.Parse("0193a1c2-0000-7000-8000-000000000001");
    private static readonly Guid Bob = Guid.Parse("0193a1c2-0000-7000-8000-000000000002");

    private static RevenueCatEventPayload Event(string type, long? expiresMs = null, string[]? entitlements = null,
        string? product = "monthly", long? atMs = null) => new()
    {
        Id = Guid.NewGuid().ToString(), Type = type, AppUserId = Alice.ToString(), EntitlementIds = entitlements ?? ["premium"],
        ProductId = product, ExpirationAtMs = expiresMs, EventTimestampMs = atMs ?? Now.ToUnixTimeMilliseconds()
    };

    [Theory]
    [InlineData("Bearer secret", "Bearer secret", true)]
    [InlineData("Bearer secreT", "Bearer secret", false)]
    [InlineData("Bearer secret ", "Bearer secret", false)]
    [InlineData("", "Bearer secret", false)]
    [InlineData(null, "Bearer secret", false)]
    [InlineData("anything", "", false)]
    [InlineData("", "", false)]
    public void WebhookAuthorizationMustMatchExactly(string? header, string configured, bool expected)
    {
        Assert.Equal(expected, PremiumRules.Authorized(header, configured));
    }

    [Fact]
    public void SubscriberIdsSkipAnonymousAndUnknownIdsAndPreferAppUserId()
    {
        var e = new RevenueCatEventPayload
        {
            AppUserId = "$RCAnonymousID:8b5c3a0a1b2c4d5e", OriginalAppUserId = Bob.ToString(),
            Aliases = ["$RCAnonymousID:1234", Alice.ToString(), "not-a-guid", Bob.ToString()]
        };
        Assert.Equal([Bob, Alice], PremiumRules.Subscriber(e));
        Assert.Empty(PremiumRules.UserIds([null, "", "$RCAnonymousID:" + Alice, "user@example.com"]));
    }

    [Fact]
    public void OnlyHandledEventsForTheEntitlementAreRelevant()
    {
        Assert.True(PremiumRules.Relevant(Event("RENEWAL"), "premium"));
        Assert.False(PremiumRules.Relevant(Event("RENEWAL", entitlements: ["pro"]), "premium"));
        Assert.False(PremiumRules.Relevant(Event("RENEWAL", entitlements: []), "premium"));
        Assert.False(PremiumRules.Relevant(Event("BILLING_ISSUE"), "premium"));
        Assert.False(PremiumRules.Relevant(Event("TEST"), "premium"));
        Assert.False(PremiumRules.Relevant(Event("SUBSCRIPTION_PAUSED"), "premium"));
        // Transfers usually carry no entitlement ids.
        Assert.True(PremiumRules.Relevant(new RevenueCatEventPayload { Type = "TRANSFER" }, "premium"));
        Assert.False(PremiumRules.Relevant(Event("TRANSFER", entitlements: ["pro"]), "premium"));
        Assert.True(PremiumRules.Relevant(Event("RENEWAL", entitlements: ["pro", "gold"]), "gold"));
    }

    [Fact]
    public void EventsSetExpiryProductAndRenewal()
    {
        var expires = Now.AddDays(30);
        var ms = expires.ToUnixTimeMilliseconds();
        var none = PremiumState.None;
        foreach (var type in new[] { "INITIAL_PURCHASE", "RENEWAL", "PRODUCT_CHANGE", "UNCANCELLATION" })
            Assert.Equal(new PremiumState(expires, "monthly", true), PremiumRules.Apply(none, Event(type, ms), Now));
        Assert.Equal(new PremiumState(expires, "pass", false), PremiumRules.Apply(none, Event("NON_RENEWING_PURCHASE", ms, product: "pass"), Now));
        Assert.Equal(new PremiumState(PremiumRules.Lifetime, "lifetime", false),
            PremiumRules.Apply(none, Event("NON_RENEWING_PURCHASE", product: "lifetime"), Now));

        var active = new PremiumState(expires, "monthly", true);
        Assert.Equal(active with { WillRenew = false }, PremiumRules.Apply(active, Event("CANCELLATION", ms), Now));
        var ended = Now.AddMinutes(-1);
        Assert.Equal(new PremiumState(ended, "monthly", false),
            PremiumRules.Apply(active, Event("EXPIRATION", ended.ToUnixTimeMilliseconds()), Now));
        Assert.Equal(new PremiumState(Now, "monthly", false), PremiumRules.Apply(active, Event("EXPIRATION", product: null), Now));
        Assert.Null(PremiumRules.Apply(active, Event("BILLING_ISSUE", ms), Now));
        Assert.Null(PremiumRules.Apply(active, Event("TEST"), Now));
    }

    [Fact]
    public void OlderEventsThanTheLastAppliedOneAreStale()
    {
        Assert.False(PremiumRules.IsStale(null, Now));
        Assert.False(PremiumRules.IsStale(Now, Now));
        Assert.False(PremiumRules.IsStale(Now, Now.AddMilliseconds(1)));
        Assert.True(PremiumRules.IsStale(Now, Now.AddMilliseconds(-1)));
        Assert.Equal(Now, PremiumRules.EventTime(new RevenueCatEventPayload { EventTimestampMs = Now.ToUnixTimeMilliseconds() }, default));
        Assert.Equal(Now, PremiumRules.EventTime(new RevenueCatEventPayload(), Now));
    }

    [Fact]
    public void TransferRevokesSendersAndMovesTheirStateToReceivers()
    {
        var carol = Guid.NewGuid();
        var expires = Now.AddDays(20);
        var current = new Dictionary<Guid, PremiumState>
        {
            [Alice] = new(expires, "yearly", true), [Bob] = PremiumState.None, [carol] = new(Now.AddDays(2), "monthly", false)
        };
        var transfer = new RevenueCatEventPayload { Type = "TRANSFER" };
        var states = PremiumRules.TransferStates(transfer, [Alice, carol], [Bob], current, new Dictionary<Guid, PremiumState>());
        Assert.Equal(PremiumState.None, states[Alice]);
        Assert.Equal(PremiumState.None, states[carol]);
        Assert.Equal(new PremiumState(expires, "yearly", true), states[Bob]);

        // The REST answer wins over the moved state; a payload expiry wins over the senders' state.
        var remote = new Dictionary<Guid, PremiumState> { [Bob] = new(Now.AddDays(5), "monthly", false) };
        Assert.Equal(remote[Bob], PremiumRules.TransferStates(transfer, [Alice], [Bob], current, remote)[Bob]);
        var withExpiry = new RevenueCatEventPayload { Type = "TRANSFER", ExpirationAtMs = Now.AddDays(3).ToUnixTimeMilliseconds() };
        Assert.Equal(new PremiumState(Now.AddDays(3), "yearly", true),
            PremiumRules.TransferStates(withExpiry, [Alice], [Bob], current, new Dictionary<Guid, PremiumState>())[Bob]);

        // Nothing to move: senders are still revoked, receivers stay unchanged; a user on both sides keeps the receiver state.
        var empty = PremiumRules.TransferStates(transfer, [Bob], [Alice], current, new Dictionary<Guid, PremiumState>());
        Assert.Equal(PremiumState.None, empty[Bob]);
        Assert.False(empty.ContainsKey(Alice));
        var same = PremiumRules.TransferStates(transfer, [Alice], [Alice], current, new Dictionary<Guid, PremiumState>());
        Assert.Equal(current[Alice], same[Alice]);
    }

    [Fact]
    public void RestSubscriberIsParsedForTheEntitlement()
    {
        JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;
        var active = Json("""
            { "subscriber": {
                "entitlements": { "premium": { "expires_date": "2027-01-02T03:04:05Z", "product_identifier": "monthly" } },
                "subscriptions": { "monthly": { "expires_date": "2027-01-02T03:04:05Z", "unsubscribe_detected_at": null } } } }
            """);
        var expected = new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.Zero);
        Assert.Equal(new PremiumState(expected, "monthly", true), RevenueCatClient.Parse(active, "premium", Now));
        Assert.Equal(PremiumState.None, RevenueCatClient.Parse(active, "gold", Now));

        var cancelled = Json("""
            { "subscriber": {
                "entitlements": { "premium": { "expires_date": "2027-01-02T03:04:05Z", "product_identifier": "monthly" } },
                "subscriptions": { "monthly": { "unsubscribe_detected_at": "2026-12-01T00:00:00Z" } } } }
            """);
        Assert.Equal(new PremiumState(expected, "monthly", false), RevenueCatClient.Parse(cancelled, "premium", Now));

        var lifetime = Json("""
            { "subscriber": { "entitlements": { "premium": { "expires_date": null, "product_identifier": "lifetime" } },
                "subscriptions": {}, "non_subscriptions": { "lifetime": [] } } }
            """);
        Assert.Equal(new PremiumState(PremiumRules.Lifetime, "lifetime", false), RevenueCatClient.Parse(lifetime, "premium", Now));
        Assert.Equal(PremiumState.None, RevenueCatClient.Parse(Json("""{ "subscriber": { "entitlements": {} } }"""), "premium", Now));
        Assert.Throws<JsonException>(() => RevenueCatClient.Parse(Json("""{ "error": "x" }"""), "premium", Now));
    }

    [Fact]
    public void ProfileStatusIsActiveOnlyBeforeExpiry()
    {
        var user = new User { Email = "", NormalizedEmail = "", Username = "", DisplayName = "" };
        Assert.Equal(new PremiumStatus(false, null, null, false), PremiumRules.Status(user, Now));
        user.PremiumExpiresAt = Now.AddSeconds(1);
        user.PremiumProductId = "monthly";
        user.PremiumWillRenew = true;
        Assert.True(PremiumRules.Status(user, Now).Active);
        user.PremiumExpiresAt = Now;
        Assert.False(PremiumRules.Status(user, Now).Active);
    }
}
