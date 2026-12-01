using System.Security.Cryptography;
using System.Text;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace LifeTracker.Api.Authentication;

public sealed record JwtSettings(string Issuer, string Audience, byte[] Key, int AccessMinutes, int RefreshDays)
{
    private static readonly string[] Placeholders =
        ["changeme", "change-me", "change_me", "replace", "placeholder", "example", "secret", "password", "default", "your"];

    public static JwtSettings Read(IConfiguration config, bool production)
    {
        var issuer = config["Jwt:Issuer"];
        var audience = config["Jwt:Audience"];
        var key = config["Jwt:SigningKey"];
        var access = config.GetValue("Jwt:AccessTokenExpirationMinutes", 15);
        var refresh = config.GetValue("Jwt:RefreshTokenExpirationDays", 30);
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience) ||
            string.IsNullOrWhiteSpace(key) || Encoding.UTF8.GetByteCount(key) < 32 ||
            access is < 1 or > 60 || refresh is < 1 or > 90)
            throw new InvalidOperationException("Configure Jwt issuer, audience, a random signing key of at least 32 bytes, and valid token lifetimes.");
        if (production && IsWeak(key))
            throw new InvalidOperationException("Jwt:SigningKey looks like a placeholder or has low entropy. Generate one with `openssl rand -hex 32`.");

        return new(issuer, audience, Encoding.UTF8.GetBytes(key), access, refresh);
    }

    // Fewer than 10 distinct characters means a repeated or hand-typed pattern. Random keys from `openssl rand -hex 32`
    // practically always have 15-16 (about 2.6% of them miss one hex digit, so 16 would reject valid keys).
    private const int MinDistinctKeyCharacters = 10;

    private static bool IsWeak(string key) =>
        key.Distinct().Count() < MinDistinctKeyCharacters ||
        Placeholders.Any(x => key.Contains(x, StringComparison.OrdinalIgnoreCase));
}

public sealed class TokenIssuer(JwtSettings settings)
{
    public TokenPair Issue(Session session, DateTimeOffset now, string refreshToken)
    {
        var expiresAt = now.AddMinutes(settings.AccessMinutes);
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = settings.Issuer,
            Audience = settings.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expiresAt.UtcDateTime,
            SigningCredentials = new(new SymmetricSecurityKey(settings.Key), SecurityAlgorithms.HmacSha256),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = session.UserId.ToString(),
                ["sid"] = session.Id.ToString(),
                ["device"] = session.DeviceId.ToString(),
                ["jti"] = Guid.NewGuid().ToString()
            }
        });
        return new(token, refreshToken, expiresAt, session.ExpiresAt, session.Id);
    }

    public static string NewSecret() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
