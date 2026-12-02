namespace LifeTracker.Api.Models;

public sealed class User
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Email { get; set; }
    public required string NormalizedEmail { get; set; }
    public required string Username { get; set; }
    public required string DisplayName { get; set; }
    public string PasswordHash { get; set; } = "";
    public string? AvatarUrl { get; set; }
    public bool EmailVerified { get; set; }
    public string TimeZone { get; set; } = "UTC";
    public string Language { get; set; } = "en";
    public DayOfWeek WeekStartDay { get; set; } = DayOfWeek.Monday;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>End of the premium entitlement (UTC). Null means no purchase; lifetime purchases use <c>BillingService.Lifetime</c>.</summary>
    public DateTimeOffset? PremiumExpiresAt { get; set; }
    public string? PremiumProductId { get; set; }
    public bool PremiumWillRenew { get; set; }
    /// <summary>Time of the newest RevenueCat event (or REST refresh) applied to the premium fields; older events are ignored.</summary>
    public DateTimeOffset? PremiumEventAt { get; set; }
}

/// <summary>A RevenueCat webhook event id that was already handled, so retried deliveries are no-ops. Pruned by maintenance.</summary>
public sealed class RevenueCatEvent
{
    public required string Id { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}

public sealed class UserSettings
{
    public Guid UserId { get; set; }
    public bool NotificationsEnabled { get; set; } = true;
}

public sealed class Session
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public Guid DeviceId { get; set; }
    public required string DeviceName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class RefreshToken
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid SessionId { get; set; }
    public required string Hash { get; set; }
    public DateTimeOffset? RedeemedAt { get; set; }
}

public enum AccountTokenPurpose { VerifyEmail, ResetPassword }

public sealed class AccountToken
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public required string Hash { get; set; }
    public AccountTokenPurpose Purpose { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RedeemedAt { get; set; }
}

/// <summary>
/// Per-address counter for <see cref="Authentication.AccountThrottle"/>, keyed by a SHA-256 hash of the normalized email
/// so the table never stores addresses. <see cref="ExpiresAt"/> is when the row stops affecting any decision (window over
/// and no lockout); maintenance deletes it after that.
/// </summary>
public sealed class AccountThrottleEntry
{
    public int Scope { get; set; }
    public required string KeyHash { get; set; }
    public DateTimeOffset WindowStart { get; set; }
    public int Count { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>
/// Durable account email. <see cref="Body"/> holds the account link, which contains a raw token, so it is cleared as soon
/// as the message is sent, fails permanently or outlives the token (<see cref="ExpiresAt"/>).
/// </summary>
public sealed class EmailOutboxMessage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Recipient { get; set; }
    public AccountTokenPurpose Purpose { get; set; }
    public string? Body { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset? FailedAt { get; set; }
    public string? LastError { get; set; }
}
