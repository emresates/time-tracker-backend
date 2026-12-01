using System.Collections.Concurrent;
using LifeTracker.Api.Common;

namespace LifeTracker.Api.Authentication;

public enum AccountAction { Login, Register, VerifyEmail, ResetPassword }

/// <summary>
/// Per-account limits keyed by normalized email, so rotating client IPs does not help an attacker. Register,
/// request-verification and forgot-password each allow <see cref="MaxRequests"/> per <see cref="Window"/> for an address.
/// <see cref="MaxFailedLogins"/> failed logins within <see cref="Window"/> lock logins for that address for
/// <see cref="Lockout"/>; a successful login resets the count. Addresses are tracked whether or not an account exists and
/// every rejection is the same 429, so the limiter does not reveal accounts. State is in memory and per instance.
/// </summary>
public sealed class AccountThrottle(TimeProvider clock)
{
    public const int MaxRequests = 10;
    public const int MaxFailedLogins = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan Lockout = TimeSpan.FromMinutes(15);
    private const int MaxEntries = 100_000;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<(AccountAction Action, string Email), Counter> counters = new();
    private long lastPrune;

    private sealed class Counter(DateTimeOffset now)
    {
        public DateTimeOffset WindowStart = now;
        public int Count;
        public DateTimeOffset LockedUntil;

        public void Roll(DateTimeOffset now)
        {
            if (now - WindowStart < Window)
                return;
            WindowStart = now;
            Count = 0;
        }

        public bool Expired(DateTimeOffset now) => now - WindowStart >= Window && LockedUntil <= now;
    }

    /// <summary>Throws 429 when the address is over its limit. Logins only check the lockout; failures are counted separately.</summary>
    public void Acquire(AccountAction action, string normalizedEmail)
    {
        var now = clock.GetUtcNow();
        var counter = Get(action, normalizedEmail, now);
        lock (counter)
        {
            if (action == AccountAction.Login)
            {
                if (counter.LockedUntil > now)
                    throw ApiException.RateLimited();
                return;
            }

            counter.Roll(now);
            if (counter.Count >= MaxRequests)
                throw ApiException.RateLimited();
            counter.Count++;
        }
    }

    public void LoginFailed(string normalizedEmail)
    {
        var now = clock.GetUtcNow();
        var counter = Get(AccountAction.Login, normalizedEmail, now);
        lock (counter)
        {
            counter.Roll(now);
            if (++counter.Count < MaxFailedLogins)
                return;
            counter.LockedUntil = now + Lockout;
            counter.WindowStart = now;
            counter.Count = 0;
        }
    }

    public void LoginSucceeded(string normalizedEmail) => counters.TryRemove((AccountAction.Login, normalizedEmail), out _);

    private Counter Get(AccountAction action, string email, DateTimeOffset now)
    {
        Prune(now);
        return counters.GetOrAdd((action, email), static (_, start) => new Counter(start), now);
    }

    // Bounds memory when many distinct addresses are tried: drop expired entries, then, if still full, unlocked ones.
    private void Prune(DateTimeOffset now)
    {
        var last = Interlocked.Read(ref lastPrune);
        if (counters.Count < MaxEntries || now.UtcTicks - last < PruneInterval.Ticks ||
            Interlocked.CompareExchange(ref lastPrune, now.UtcTicks, last) != last)
            return;

        foreach (var entry in counters)
            if (entry.Value.Expired(now))
                counters.TryRemove(entry);
        if (counters.Count < MaxEntries)
            return;
        foreach (var entry in counters)
            if (entry.Value.LockedUntil <= now)
                counters.TryRemove(entry);
    }
}
