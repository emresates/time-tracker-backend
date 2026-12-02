using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LifeTracker.Api.Common;
using LifeTracker.Api.Data;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace LifeTracker.Api.Services;

/// <summary>
/// RevenueCat settings. Empty <see cref="WebhookAuthorization"/> disables the webhook (404); empty
/// <see cref="SecretApiKey"/> makes the API trust webhook payloads instead of reading the subscriber from the REST API.
/// </summary>
public sealed class BillingSettings
{
    public string WebhookAuthorization { get; set; } = "";
    public string SecretApiKey { get; set; } = "";
    public string EntitlementId { get; set; } = "premium";

    public bool WebhookEnabled => WebhookAuthorization.Length > 0;
    public bool RestEnabled => SecretApiKey.Length > 0;

    public static BillingSettings Read(IConfiguration config)
    {
        var section = config.GetSection("RevenueCat");
        return new BillingSettings
        {
            WebhookAuthorization = section["WebhookAuthorization"]?.Trim() ?? "",
            SecretApiKey = section["SecretApiKey"]?.Trim() ?? "",
            EntitlementId = section["EntitlementId"] is { Length: > 0 } entitlement ? entitlement.Trim() : "premium",
        };
    }
}

/// <summary>Premium fields of a user. ExpiresAt null means no purchase.</summary>
public sealed record PremiumState(DateTimeOffset? ExpiresAt, string? ProductId, bool WillRenew)
{
    public static readonly PremiumState None = new(null, null, false);
}

public sealed class RevenueCatUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Typed client for the RevenueCat REST API (v1 subscribers endpoint).</summary>
public sealed class RevenueCatClient(HttpClient http, BillingSettings settings, TimeProvider clock)
{
    public static readonly Uri BaseAddress = new("https://api.revenuecat.com/");

    public async Task<PremiumState> FetchAsync(Guid user, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "v1/subscribers/" + Uri.EscapeDataString(user.ToString()));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.SecretApiKey);
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new RevenueCatUnavailableException($"RevenueCat answered {(int)response.StatusCode}.");
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            return Parse(document.RootElement, settings.EntitlementId, clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException ||
            (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw new RevenueCatUnavailableException("RevenueCat could not be reached.", ex);
        }
    }

    /// <summary>
    /// Reads <c>subscriber.entitlements[entitlement]</c>: a null <c>expires_date</c> is a lifetime purchase. The
    /// subscription renews unless <c>subscriber.subscriptions[product].unsubscribe_detected_at</c> is set, it has
    /// expired, or the product is not a subscription.
    /// </summary>
    public static PremiumState Parse(JsonElement root, string entitlementId, DateTimeOffset now)
    {
        if (!root.TryGetProperty("subscriber", out var subscriber) || subscriber.ValueKind != JsonValueKind.Object)
            throw new JsonException("The subscriber object is missing.");
        if (!subscriber.TryGetProperty("entitlements", out var entitlements) || entitlements.ValueKind != JsonValueKind.Object ||
            !entitlements.TryGetProperty(entitlementId, out var entitlement) || entitlement.ValueKind != JsonValueKind.Object)
            return PremiumState.None;

        var expires = Date(entitlement, "expires_date") ?? PremiumRules.Lifetime;
        var product = String(entitlement, "product_identifier");
        var renews = false;
        if (product is not null && expires != PremiumRules.Lifetime && expires > now &&
            subscriber.TryGetProperty("subscriptions", out var subscriptions) && subscriptions.ValueKind == JsonValueKind.Object &&
            subscriptions.TryGetProperty(product, out var subscription) && subscription.ValueKind == JsonValueKind.Object)
            renews = Date(subscription, "unsubscribe_detected_at") is null;
        return new PremiumState(expires, PremiumRules.Product(product), renews);
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Date(JsonElement element, string name) =>
        String(element, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value) ? value : null;
}

/// <summary>Pure rules for premium state and RevenueCat webhook events.</summary>
public static class PremiumRules
{
    /// <summary>Expiry stored for purchases that never expire.</summary>
    public static readonly DateTimeOffset Lifetime = new(9999, 12, 31, 23, 59, 59, TimeSpan.Zero);
    private const string AnonymousPrefix = "$RCAnonymousID:";
    private const int MaxProductLength = 200;

    public static readonly HashSet<string> UpdateTypes =
    [
        "INITIAL_PURCHASE", "RENEWAL", "PRODUCT_CHANGE", "UNCANCELLATION", "NON_RENEWING_PURCHASE", "CANCELLATION", "EXPIRATION"
    ];

    public const string Transfer = "TRANSFER";

    public static PremiumStatus Status(User user, DateTimeOffset now) =>
        new(user.PremiumExpiresAt is { } expires && expires > now, user.PremiumExpiresAt, user.PremiumProductId, user.PremiumWillRenew);

    public static PremiumState State(User user) => new(user.PremiumExpiresAt, user.PremiumProductId, user.PremiumWillRenew);

    /// <summary>Compares the Authorization header with the configured value in constant time (over SHA-256 digests).</summary>
    public static bool Authorized(string? header, string configured)
    {
        if (string.IsNullOrEmpty(configured) || string.IsNullOrEmpty(header))
            return false;
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(header)),
            SHA256.HashData(Encoding.UTF8.GetBytes(configured)));
    }

    /// <summary>Account ids among RevenueCat app user ids: the app logs in with the user's UUID; anonymous ids are skipped.</summary>
    public static Guid[] UserIds(IEnumerable<string?> ids) => ids
        .Where(x => x is not null && !x.StartsWith(AnonymousPrefix, StringComparison.Ordinal))
        .Select(x => Guid.TryParse(x, out var id) ? id : Guid.Empty)
        .Where(x => x != Guid.Empty).Distinct().ToArray();

    /// <summary>Ids that identify the subscriber of a non-transfer event, most specific first.</summary>
    public static Guid[] Subscriber(RevenueCatEventPayload e) =>
        UserIds([e.AppUserId, e.OriginalAppUserId, .. e.Aliases ?? []]);

    /// <summary>
    /// Whether the event can change the entitlement: a handled type that lists the entitlement. TRANSFER events usually
    /// carry no entitlement ids, so they count unless they list other entitlements only.
    /// </summary>
    public static bool Relevant(RevenueCatEventPayload e, string entitlementId)
    {
        var listed = e.EntitlementIds?.Contains(entitlementId, StringComparer.Ordinal) == true;
        return e.Type == Transfer ? e.EntitlementIds is not { Length: > 0 } || listed
            : UpdateTypes.Contains(e.Type ?? "") && listed;
    }

    public static bool IsStale(DateTimeOffset? lastApplied, DateTimeOffset eventAt) => lastApplied is { } last && eventAt < last;

    public static DateTimeOffset EventTime(RevenueCatEventPayload e, DateTimeOffset now) =>
        e.EventTimestampMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : now;

    /// <summary>The state after a non-transfer event, from its payload. Null when the event does not change the state.</summary>
    public static PremiumState? Apply(PremiumState current, RevenueCatEventPayload e, DateTimeOffset eventAt)
    {
        DateTimeOffset? expiration = e.ExpirationAtMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
        var product = Product(e.ProductId) ?? current.ProductId;
        return e.Type switch
        {
            "INITIAL_PURCHASE" or "RENEWAL" or "PRODUCT_CHANGE" or "UNCANCELLATION" =>
                new PremiumState(expiration ?? Lifetime, product, expiration.HasValue),
            "NON_RENEWING_PURCHASE" => new PremiumState(expiration ?? Lifetime, product, false),
            "CANCELLATION" => current with { WillRenew = false },
            "EXPIRATION" => new PremiumState(expiration ?? eventAt, product, false),
            _ => null
        };
    }

    /// <summary>
    /// New states after a TRANSFER: senders lose the entitlement, then receivers are refreshed. A REST answer (in
    /// <paramref name="remote"/>) wins; without one, receivers get the payload expiry if the event has one, otherwise the
    /// best (latest expiring) state of the senders, and stay unchanged if there is none. A user on both sides is a receiver.
    /// </summary>
    public static Dictionary<Guid, PremiumState> TransferStates(RevenueCatEventPayload e, IReadOnlyCollection<Guid> from,
        IReadOnlyCollection<Guid> to, IReadOnlyDictionary<Guid, PremiumState> current, IReadOnlyDictionary<Guid, PremiumState> remote)
    {
        var moved = from.Select(x => current.GetValueOrDefault(x, PremiumState.None)).Where(x => x.ExpiresAt.HasValue)
            .MaxBy(x => x.ExpiresAt);
        if (e.ExpirationAtMs is { } ms)
            moved = new PremiumState(DateTimeOffset.FromUnixTimeMilliseconds(ms), Product(e.ProductId) ?? moved?.ProductId,
                moved?.WillRenew ?? true);
        var result = new Dictionary<Guid, PremiumState>();
        foreach (var user in from.Except(to))
            result[user] = remote.GetValueOrDefault(user, PremiumState.None);
        foreach (var user in to)
            if ((remote.GetValueOrDefault(user) ?? moved) is { } state)
                result[user] = state;
        return result;
    }

    public static string? Product(string? product) =>
        string.IsNullOrWhiteSpace(product) ? null : product.Length > MaxProductLength ? product[..MaxProductLength] : product;
}

/// <summary>
/// Premium entitlement: RevenueCat webhooks, refresh from the RevenueCat REST API, the development grant and the
/// premium check of gated endpoints.
/// </summary>
public sealed class BillingService(AppDbContext db, BillingSettings settings, RevenueCatClient revenueCat, TimeProvider clock,
    ILogger<BillingService> logger)
{
    public static readonly TimeSpan DevGrant = TimeSpan.FromDays(30);
    public const string DevProductId = "dev_premium";

    public async Task<PremiumStatus> StatusAsync(Guid user, CancellationToken ct) =>
        PremiumRules.Status(await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == user, ct) ?? throw ApiException.Missing(),
            clock.GetUtcNow());

    public async Task EnsurePremiumAsync(Guid user, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (!await db.Users.AnyAsync(x => x.Id == user && x.PremiumExpiresAt > now, ct))
            throw new ApiException(403, "premium_required", "This feature requires a premium subscription.");
    }

    /// <summary>
    /// Reads the user from the RevenueCat REST API when a secret key is configured. A REST answer reflects every event
    /// up to now, so older webhook events that arrive later are ignored.
    /// </summary>
    public async Task<PremiumStatus> RefreshAsync(Guid user, CancellationToken ct)
    {
        if (!settings.RestEnabled)
            return await StatusAsync(user, ct);
        PremiumState state;
        try
        {
            state = await revenueCat.FetchAsync(user, ct);
        }
        catch (RevenueCatUnavailableException ex)
        {
            logger.LogWarning(ex, "RevenueCat refresh failed.");
            throw new ApiException(503, "billing_unavailable", "The purchase service is unavailable. Try again later.");
        }
        return await SetAsync(user, state, ct);
    }

    /// <summary>Development-only grant (30 days) or revoke without a store.</summary>
    public Task<PremiumStatus> SetDevelopmentPremiumAsync(Guid user, bool active, CancellationToken ct) =>
        SetAsync(user, active ? new PremiumState(WorkService.PostgresInstant(clock.GetUtcNow() + DevGrant), DevProductId, false)
            : PremiumState.None, ct);

    private async Task<PremiumStatus> SetAsync(Guid user, PremiumState state, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var row = (await LockAsync([user], ct)).SingleOrDefault() ?? throw ApiException.Missing();
        Assign(row, state, row.PremiumEventAt is { } last && last > now ? last : now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return PremiumRules.Status(row, now);
    }

    /// <summary>
    /// Applies one webhook event at most once (by event id). Events for unknown or anonymous users, other entitlements and
    /// unhandled types are acknowledged without changes; an event older than the newest one applied to a user is ignored
    /// for that user.
    /// </summary>
    public async Task<WebhookOutcome> HandleWebhookAsync(RevenueCatEventPayload e, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(e.Id) || e.Id.Length > 200 || string.IsNullOrWhiteSpace(e.Type))
            throw ApiException.Invalid("The event needs an id (at most 200 characters) and a type.");
        var now = clock.GetUtcNow();
        var eventAt = PremiumRules.EventTime(e, now);
        var relevant = PremiumRules.Relevant(e, settings.EntitlementId);
        var transfer = e.Type == PremiumRules.Transfer;

        Guid[] from = [], to = [];
        if (relevant && transfer)
        {
            from = await ExistingAsync(PremiumRules.UserIds(e.TransferredFrom ?? []), ct);
            to = await ExistingAsync(PremiumRules.UserIds(e.TransferredTo ?? []), ct);
        }
        else if (relevant)
        {
            // The first known id wins: app_user_id, then original_app_user_id, then aliases.
            var candidates = PremiumRules.Subscriber(e);
            var known = await ExistingAsync(candidates, ct);
            to = candidates.Where(known.Contains).Take(1).ToArray();
        }

        // The REST answer is read before the transaction so no row lock is held during the call.
        var remote = new Dictionary<Guid, PremiumState>();
        if (settings.RestEnabled)
        {
            foreach (var user in from.Concat(to).Distinct())
            {
                try
                {
                    remote[user] = await revenueCat.FetchAsync(user, ct);
                }
                catch (RevenueCatUnavailableException ex)
                {
                    logger.LogWarning(ex, "RevenueCat refresh failed; using the {Type} webhook payload.", e.Type);
                }
            }
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO \"RevenueCatEvents\" (\"Id\", \"ReceivedAt\") VALUES ({e.Id}, {now}) ON CONFLICT DO NOTHING", ct);
        if (inserted == 0)
            return WebhookOutcome.Duplicate;
        var outcome = from.Length + to.Length == 0 ? WebhookOutcome.Ignored : await ApplyAsync(e, from, to, remote, eventAt, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return outcome;
    }

    private async Task<WebhookOutcome> ApplyAsync(RevenueCatEventPayload e, Guid[] from, Guid[] to,
        Dictionary<Guid, PremiumState> remote, DateTimeOffset eventAt, CancellationToken ct)
    {
        var rows = (await LockAsync(from.Concat(to).Distinct().ToArray(), ct)).ToDictionary(x => x.Id);
        // An account deleted since the lookup is skipped.
        from = from.Where(rows.ContainsKey).ToArray();
        to = to.Where(rows.ContainsKey).ToArray();
        var applied = false;
        var stale = false;
        bool Fresh(User row)
        {
            if (!PremiumRules.IsStale(row.PremiumEventAt, eventAt))
                return true;
            stale = true;
            return false;
        }

        if (e.Type == PremiumRules.Transfer)
        {
            var states = PremiumRules.TransferStates(e, from, to, rows.ToDictionary(x => x.Key, x => PremiumRules.State(x.Value)), remote);
            foreach (var (user, state) in states)
            {
                if (!Fresh(rows[user]))
                    continue;
                Assign(rows[user], state, eventAt);
                applied = true;
            }
        }
        else if (to.Length > 0)
        {
            var row = rows[to[0]];
            if (Fresh(row) && (remote.GetValueOrDefault(row.Id) ?? PremiumRules.Apply(PremiumRules.State(row), e, eventAt)) is { } state)
            {
                Assign(row, state, eventAt);
                applied = true;
            }
        }
        return applied ? WebhookOutcome.Applied : stale ? WebhookOutcome.Stale : WebhookOutcome.Ignored;
    }

    private static void Assign(User row, PremiumState state, DateTimeOffset eventAt)
    {
        row.PremiumExpiresAt = state.ExpiresAt;
        row.PremiumProductId = state.ProductId;
        row.PremiumWillRenew = state.WillRenew;
        row.PremiumEventAt = row.PremiumEventAt is { } last && last > eventAt ? last : eventAt;
    }

    private async Task<Guid[]> ExistingAsync(Guid[] ids, CancellationToken ct) =>
        ids.Length == 0 ? [] : (await db.Users.Where(x => ids.Contains(x.Id)).Select(x => x.Id).ToListAsync(ct)).ToArray();

    private Task<List<User>> LockAsync(Guid[] ids, CancellationToken ct) =>
        db.Users.FromSqlInterpolated($"SELECT * FROM \"Users\" WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE").ToListAsync(ct);
}
