using System.ComponentModel.DataAnnotations;

namespace LifeTracker.Api.DTOs;

public sealed record RegisterRequest(
    [Required, EmailAddress, MaxLength(254)] string Email,
    [Required, MinLength(12), MaxLength(128)] string Password,
    [Required, RegularExpression("^[a-zA-Z0-9_.-]{3,40}$")] string Username,
    [Required, MaxLength(100)] string DisplayName);

public sealed record LoginRequest(
    [Required, EmailAddress, MaxLength(254)] string Email,
    [Required, MaxLength(128)] string Password,
    Guid DeviceId,
    [Required, MaxLength(100)] string DeviceName);

public sealed record TokenRequest([Required, StringLength(64, MinimumLength = 43)] string Token);
public sealed record EmailRequest([Required, EmailAddress, MaxLength(254)] string Email);
public sealed record ResetPasswordRequest(
    [Required, StringLength(64, MinimumLength = 43)] string Token,
    [Required, MinLength(12), MaxLength(128)] string NewPassword);

public sealed record ChangePasswordRequest(
    [Required, MaxLength(128)] string Password,
    [Required, MinLength(12), MaxLength(128)] string NewPassword);

public sealed record DeleteAccountRequest([Required, MaxLength(128)] string Password);

public sealed record UpdateProfileRequest(
    [Required, MaxLength(100)] string DisplayName,
    [MaxLength(2048)] string? AvatarUrl,
    [Required, MaxLength(100)] string TimeZone,
    [Required, RegularExpression("^[a-zA-Z]{2,8}(-[a-zA-Z0-9]{1,8})*$"), MaxLength(35)] string Language,
    DayOfWeek WeekStartDay);

public sealed record Profile(Guid Id, string Email, string Username, string DisplayName, string? AvatarUrl,
    bool EmailVerified, string TimeZone, string Language, DayOfWeek WeekStartDay, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, PremiumStatus Premium);
public sealed record TokenPair(string AccessToken, string RefreshToken, DateTimeOffset AccessTokenExpiresAt,
    DateTimeOffset RefreshTokenExpiresAt, Guid SessionId);
public sealed record SessionView(Guid Id, Guid DeviceId, string DeviceName, DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);
