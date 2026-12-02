using LifeTracker.Api.Common;
using LifeTracker.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace LifeTracker.Api.Authentication;

public enum AccountAction { Login, Register, VerifyEmail, ResetPassword }

/// <summary>
/// Per-account limits keyed by normalized email, so rotating client IPs does not help an attacker. Register,
/// request-verification and forgot-password each allow <see cref="MaxRequests"/> per <see cref="Window"/> for an address.
/// <see cref="MaxFailedLogins"/> failed logins within <see cref="Window"/> lock logins for that address for
/// <see cref="Lockout"/>; a successful login resets the count. Addresses are tracked whether or not an account exists and
/// every rejection is the same 429, so the limiter does not reveal accounts.
/// State lives in the <c>AccountThrottles</c> table, keyed by (action, SHA-256 of the normalized email), so it survives
/// restarts and is shared by all instances. Every change is one atomic UPSERT; maintenance deletes expired rows.
/// Each call uses its own DbContext, so a caller's transaction rolling back (a failed login) never undoes a count.
/// </summary>
public sealed class AccountThrottle(IServiceScopeFactory scopes, TimeProvider clock)
{
    public const int MaxRequests = 10;
    public const int MaxFailedLogins = 10; // Must be above 1: the first failure only creates the row.
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan Lockout = TimeSpan.FromMinutes(15);

    /// <summary>Throws 429 when the address is over its limit. Logins only check the lockout; failures are counted separately.</summary>
    public async Task AcquireAsync(AccountAction action, string normalizedEmail, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var scope = (int)action;
        var key = KeyHash(normalizedEmail);
        await using var services = scopes.CreateAsyncScope();
        var db = services.ServiceProvider.GetRequiredService<AppDbContext>();
        if (action == AccountAction.Login)
        {
            if (await db.AccountThrottles.AnyAsync(x => x.Scope == scope && x.KeyHash == key && x.LockedUntil > now, ct))
                throw ApiException.RateLimited();
            return;
        }

        // A window that ended starts over at one. Otherwise the count grows (capped just above the limit) and the request
        // is allowed while it stays within the limit; rejected requests do not extend the window.
        var windowEnd = now + Window;
        var rolled = now - Window;
        var counts = await db.Database.SqlQuery<int>($"""
            INSERT INTO "AccountThrottles" AS t ("Scope", "KeyHash", "WindowStart", "Count", "ExpiresAt")
            VALUES ({scope}, {key}, {now}, 1, {windowEnd})
            ON CONFLICT ("Scope", "KeyHash") DO UPDATE SET
                "WindowStart" = CASE WHEN t."WindowStart" <= {rolled} THEN {now} ELSE t."WindowStart" END,
                "Count" = CASE WHEN t."WindowStart" <= {rolled} THEN 1 ELSE LEAST(t."Count" + 1, {MaxRequests + 1}) END,
                "ExpiresAt" = CASE WHEN t."WindowStart" <= {rolled} THEN {windowEnd} ELSE t."ExpiresAt" END
            RETURNING t."Count" AS "Value"
            """).ToListAsync(ct);
        if (counts.Single() > MaxRequests)
            throw ApiException.RateLimited();
    }

    public async Task LoginFailedAsync(string normalizedEmail, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var scope = (int)AccountAction.Login;
        var key = KeyHash(normalizedEmail);
        var windowEnd = now + Window;
        var rolled = now - Window;
        var lockedUntil = now + Lockout;
        var lockExpiry = windowEnd > lockedUntil ? windowEnd : lockedUntil;
        await using var services = scopes.CreateAsyncScope();
        var db = services.ServiceProvider.GetRequiredService<AppDbContext>();
        // First branch: the window ended, so this failure starts a new one at one. Second: within the window this failure
        // reaches the limit, so lock the address and count again from zero in a fresh window.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AccountThrottles" AS t ("Scope", "KeyHash", "WindowStart", "Count", "ExpiresAt")
            VALUES ({scope}, {key}, {now}, 1, {windowEnd})
            ON CONFLICT ("Scope", "KeyHash") DO UPDATE SET
                "Count" = CASE
                    WHEN t."WindowStart" <= {rolled} THEN 1
                    WHEN t."Count" >= {MaxFailedLogins - 1} THEN 0
                    ELSE t."Count" + 1 END,
                "WindowStart" = CASE
                    WHEN t."WindowStart" <= {rolled} OR t."Count" >= {MaxFailedLogins - 1} THEN {now}
                    ELSE t."WindowStart" END,
                "LockedUntil" = CASE
                    WHEN t."WindowStart" > {rolled} AND t."Count" >= {MaxFailedLogins - 1} THEN {lockedUntil}
                    ELSE t."LockedUntil" END,
                "ExpiresAt" = CASE
                    WHEN t."WindowStart" <= {rolled} THEN GREATEST({windowEnd}, t."LockedUntil")
                    WHEN t."Count" >= {MaxFailedLogins - 1} THEN {lockExpiry}
                    ELSE t."ExpiresAt" END
            """, ct);
    }

    public async Task LoginSucceededAsync(string normalizedEmail, CancellationToken ct)
    {
        var scope = (int)AccountAction.Login;
        var key = KeyHash(normalizedEmail);
        await using var services = scopes.CreateAsyncScope();
        var db = services.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.AccountThrottles.Where(x => x.Scope == scope && x.KeyHash == key).ExecuteDeleteAsync(ct);
    }

    /// <summary>Hex SHA-256 of the normalized email, so the table never stores addresses.</summary>
    public static string KeyHash(string normalizedEmail) => TokenIssuer.Hash(normalizedEmail);
}
