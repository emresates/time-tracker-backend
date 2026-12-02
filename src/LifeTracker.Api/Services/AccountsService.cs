using LifeTracker.Api.Authentication;
using LifeTracker.Api.Common;
using LifeTracker.Api.Data;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LifeTracker.Api.Services;

public sealed class AccountsService(AppDbContext db, TimeProvider clock, IPasswordHasher<User> hasher,
    JwtSettings jwt, TokenIssuer tokens, AccountEmail email, AccountThrottle throttle)
{
    // A client that lost the response to a refresh may retry with the same token for this long without losing its session.
    public static readonly TimeSpan RefreshRetryWindow = TimeSpan.FromSeconds(20);

    private static readonly User DummyUser = new() { Email = "", NormalizedEmail = "", Username = "", DisplayName = "" };
    private static readonly string DummyHash = new PasswordHasher<User>().HashPassword(DummyUser, TokenIssuer.NewSecret());

    public async Task RegisterAsync(RegisterRequest request, CancellationToken ct)
    {
        var normalized = Normalize(request.Email);
        await throttle.AcquireAsync(AccountAction.Register, normalized, ct);
        if (await db.Users.AnyAsync(x => x.NormalizedEmail == normalized, ct))
        {
            hasher.HashPassword(DummyUser, request.Password);
            return;
        }

        var now = clock.GetUtcNow();
        var user = new User
        {
            Email = request.Email.Trim(), NormalizedEmail = normalized, Username = request.Username,
            DisplayName = request.DisplayName.Trim(), CreatedAt = now, UpdatedAt = now
        };
        user.PasswordHash = hasher.HashPassword(user, request.Password);
        db.Users.Add(user);
        db.UserSettings.Add(new UserSettings { UserId = user.Id });
        if (email.Enabled)
            AddAccountToken(user.Id, user.Email, AccountTokenPurpose.VerifyEmail, now);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_Users_NormalizedEmail" })
        {
            return;
        }
        if (email.Enabled)
            email.Notify();
    }

    public async Task<TokenPair> LoginAsync(LoginRequest request, CancellationToken ct)
    {
        if (request.DeviceId == Guid.Empty)
            throw ApiException.Invalid("DeviceId must be a non-empty UUID.");

        var normalized = Normalize(request.Email);
        await throttle.AcquireAsync(AccountAction.Login, normalized, ct);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.NormalizedEmail == normalized, ct);
        if (user is null)
        {
            hasher.VerifyHashedPassword(DummyUser, DummyHash, request.Password);
            await throttle.LoginFailedAsync(normalized, CancellationToken.None);
            throw ApiException.Unauthorized();
        }

        await using var transaction = await db.BeginUserWriteAsync(user.Id, ct);
        user = await db.Users.SingleOrDefaultAsync(x => x.Id == user.Id, ct) ?? throw ApiException.Unauthorized();
        var verification = hasher.VerifyHashedPassword(user, user.PasswordHash, request.Password);
        if (verification == PasswordVerificationResult.Failed)
        {
            await throttle.LoginFailedAsync(normalized, CancellationToken.None);
            throw ApiException.Unauthorized();
        }
        var now = clock.GetUtcNow();
        if (verification == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash = hasher.HashPassword(user, request.Password);
            user.UpdatedAt = now;
        }

        await RevokeAsync(db.Sessions.Where(x => x.UserId == user.Id && x.DeviceId == request.DeviceId), now, ct);
        var session = new Session
        {
            UserId = user.Id, DeviceId = request.DeviceId, DeviceName = request.DeviceName.Trim(),
            CreatedAt = now, ExpiresAt = now.AddDays(jwt.RefreshDays)
        };
        db.Sessions.Add(session);
        var pair = Rotate(session, now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        await throttle.LoginSucceededAsync(normalized, CancellationToken.None);
        return pair;
    }

    public async Task<TokenPair> RefreshAsync(string secret, CancellationToken ct)
    {
        var hash = TokenIssuer.Hash(secret);
        var identity = await (from token in db.RefreshTokens
            join session in db.Sessions on token.SessionId equals session.Id
            where token.Hash == hash
            select new { token.Id, session.UserId, SessionId = session.Id }).SingleOrDefaultAsync(ct)
            ?? throw ApiException.Unauthorized();

        await using var transaction = await db.BeginUserWriteAsync(identity.UserId, ct);
        var sessionRow = await db.Sessions.SingleOrDefaultAsync(x => x.Id == identity.SessionId, ct)
            ?? throw ApiException.Unauthorized();
        // A concurrent retry may have invalidated this token while we waited for the user lock.
        var tokenRow = await db.RefreshTokens.SingleOrDefaultAsync(x => x.Id == identity.Id, ct)
            ?? throw ApiException.Unauthorized();
        var now = clock.GetUtcNow();
        if (sessionRow.RevokedAt.HasValue || sessionRow.ExpiresAt <= now)
            throw ApiException.Unauthorized();

        if (tokenRow.RedeemedAt is { } redeemedAt)
        {
            // Retry after a lost response: the token redeemed last in this session, presented again shortly after.
            // Issue a fresh pair and delete the unredeemed successor from the lost response, so the session keeps a single
            // live refresh token. Any other reuse is treated as theft and revokes the session.
            if (now - redeemedAt <= RefreshRetryWindow &&
                !await db.RefreshTokens.AnyAsync(x => x.SessionId == sessionRow.Id && x.Id != tokenRow.Id && x.RedeemedAt >= redeemedAt, ct))
            {
                await db.RefreshTokens.Where(x => x.SessionId == sessionRow.Id && x.RedeemedAt == null).ExecuteDeleteAsync(ct);
                var retry = Rotate(sessionRow, now);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return retry;
            }

            sessionRow.RevokedAt = now;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            throw ApiException.Unauthorized();
        }

        tokenRow.RedeemedAt = now;
        var pair = Rotate(sessionRow, now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return pair;
    }

    public Task<List<SessionView>> SessionsAsync(Guid userId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return db.Sessions.AsNoTracking().Where(x => x.UserId == userId && x.RevokedAt == null && x.ExpiresAt > now)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new SessionView(x.Id, x.DeviceId, x.DeviceName, x.CreatedAt, x.ExpiresAt)).ToListAsync(ct);
    }

    public async Task LogoutAsync(Guid userId, Guid? sessionId, CancellationToken ct)
    {
        await using var transaction = await db.BeginUserWriteAsync(userId, ct);
        await RevokeAsync(db.Sessions.Where(x => x.UserId == userId && (!sessionId.HasValue || x.Id == sessionId)),
            clock.GetUtcNow(), ct);
        await transaction.CommitAsync(ct);
    }

    public async Task RequestEmailAsync(string address, AccountTokenPurpose purpose, CancellationToken ct)
    {
        var normalized = Normalize(address);
        await throttle.AcquireAsync(
            purpose == AccountTokenPurpose.VerifyEmail ? AccountAction.VerifyEmail : AccountAction.ResetPassword, normalized, ct);
        if (!email.Enabled)
            return;

        var id = await db.Users.Where(x => x.NormalizedEmail == normalized).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
        if (id is null)
            return;

        await using var transaction = await db.BeginUserWriteAsync(id.Value, ct);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id.Value, ct);
        if (user is null || (purpose == AccountTokenPurpose.VerifyEmail && user.EmailVerified))
            return;

        var now = clock.GetUtcNow();
        var previous = await db.AccountTokens.Where(x => x.UserId == user.Id && x.Purpose == purpose && x.RedeemedAt == null)
            .OrderByDescending(x => x.ExpiresAt).Select(x => (DateTimeOffset?)x.ExpiresAt).FirstOrDefaultAsync(ct);
        if (previous > Expiry(purpose, now).AddMinutes(-1))
            return;

        AddAccountToken(user.Id, user.Email, purpose, now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        email.Notify();
    }

    public async Task RedeemEmailAsync(string token, AccountTokenPurpose purpose, string? password, CancellationToken ct)
    {
        var hash = TokenIssuer.Hash(token);
        var id = await db.AccountTokens.Where(x => x.Hash == hash && x.Purpose == purpose)
            .Select(x => (Guid?)x.UserId).SingleOrDefaultAsync(ct) ?? throw InvalidAccountToken();

        await using var transaction = await db.BeginUserWriteAsync(id, ct);
        var now = clock.GetUtcNow();
        var accountToken = await db.AccountTokens.SingleOrDefaultAsync(x => x.Hash == hash &&
            x.RedeemedAt == null && x.ExpiresAt > now, ct) ?? throw InvalidAccountToken();
        var user = await FindUserAsync(id, ct);
        if (purpose == AccountTokenPurpose.VerifyEmail)
            user.EmailVerified = true;
        else
            await ReplacePasswordAsync(user, password!, now, ct);

        accountToken.RedeemedAt = now;
        user.UpdatedAt = now;
        await db.AccountTokens.Where(x => x.UserId == id && x.Purpose == purpose && x.Id != accountToken.Id &&
            x.RedeemedAt == null).ExecuteUpdateAsync(x => x.SetProperty(t => t.RedeemedAt, now), ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<Profile> GetProfileAsync(Guid userId, CancellationToken ct) =>
        ToProfile(await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId, ct) ?? throw ApiException.Missing(),
            clock.GetUtcNow());

    public async Task<Profile> UpdateProfileAsync(Guid userId, UpdateProfileRequest request, CancellationToken ct)
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(request.TimeZone, out _) || !Enum.IsDefined(request.WeekStartDay))
            throw ApiException.Invalid("Provide a valid timezone and week start day.");
        if (request.AvatarUrl is not null && (!Uri.TryCreate(request.AvatarUrl, UriKind.Absolute, out var avatar) ||
            avatar.Scheme != Uri.UriSchemeHttps))
            throw ApiException.Invalid("AvatarUrl must be an HTTPS URL.");

        await using var transaction = await db.BeginUserWriteAsync(userId, ct);
        var user = await FindUserAsync(userId, ct);
        user.DisplayName = request.DisplayName.Trim();
        user.AvatarUrl = request.AvatarUrl;
        user.TimeZone = request.TimeZone;
        user.Language = request.Language;
        user.WeekStartDay = request.WeekStartDay;
        user.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return ToProfile(user, user.UpdatedAt);
    }

    public async Task ChangePasswordAsync(Guid userId, ChangePasswordRequest request, CancellationToken ct)
    {
        await using var transaction = await db.BeginUserWriteAsync(userId, ct);
        var user = await FindUserAsync(userId, ct);
        VerifyPassword(user, request.Password);
        var now = clock.GetUtcNow();
        await ReplacePasswordAsync(user, request.NewPassword, now, ct);
        await db.AccountTokens.Where(x => x.UserId == userId && x.Purpose == AccountTokenPurpose.ResetPassword &&
            x.RedeemedAt == null).ExecuteUpdateAsync(x => x.SetProperty(t => t.RedeemedAt, now), ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task DeleteAsync(Guid userId, string password, CancellationToken ct)
    {
        await using var transaction = await db.BeginUserWriteAsync(userId, ct);
        var user = await FindUserAsync(userId, ct);
        VerifyPassword(user, password);
        await db.Users.Where(x => x.Id == userId).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task<User> FindUserAsync(Guid id, CancellationToken ct) =>
        await db.Users.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw ApiException.Missing();

    private PasswordVerificationResult VerifyPassword(User user, string password)
    {
        var result = hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        return result != PasswordVerificationResult.Failed ? result : throw ApiException.Unauthorized();
    }

    private async Task ReplacePasswordAsync(User user, string password, DateTimeOffset now, CancellationToken ct)
    {
        user.PasswordHash = hasher.HashPassword(user, password);
        user.UpdatedAt = now;
        await RevokeAsync(db.Sessions.Where(x => x.UserId == user.Id), now, ct);
    }

    private static Task<int> RevokeAsync(IQueryable<Session> sessions, DateTimeOffset now, CancellationToken ct) =>
        sessions.Where(x => x.RevokedAt == null).ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, now), ct);

    private TokenPair Rotate(Session session, DateTimeOffset now)
    {
        var secret = TokenIssuer.NewSecret();
        db.RefreshTokens.Add(new RefreshToken { SessionId = session.Id, Hash = TokenIssuer.Hash(secret) });
        return tokens.Issue(session, now, secret);
    }

    // The token and its outbox mail are saved by the same SaveChanges, so neither is committed without the other.
    private void AddAccountToken(Guid userId, string address, AccountTokenPurpose purpose, DateTimeOffset now)
    {
        var secret = TokenIssuer.NewSecret();
        var expiresAt = Expiry(purpose, now);
        db.AccountTokens.Add(new AccountToken
        {
            UserId = userId, Purpose = purpose, Hash = TokenIssuer.Hash(secret), ExpiresAt = expiresAt
        });
        email.Add(db, address, purpose, secret, now, expiresAt);
    }

    private static DateTimeOffset Expiry(AccountTokenPurpose purpose, DateTimeOffset now) =>
        purpose == AccountTokenPurpose.VerifyEmail ? now.AddHours(24) : now.AddMinutes(30);

    private static ApiException InvalidAccountToken() => ApiException.Invalid("The account token is invalid or expired.");
    private static string Normalize(string email) => email.Trim().ToUpperInvariant();
    private static Profile ToProfile(User user, DateTimeOffset now) => new(user.Id, user.Email, user.Username, user.DisplayName,
        user.AvatarUrl, user.EmailVerified, user.TimeZone, user.Language, user.WeekStartDay, user.CreatedAt, user.UpdatedAt,
        PremiumRules.Status(user, now));
}
