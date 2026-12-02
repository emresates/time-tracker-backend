using System.Net;
using System.Net.Mail;
using LifeTracker.Api.Data;
using LifeTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace LifeTracker.Api.Authentication;

public sealed record EmailSettings(string Host, int Port, string? Username, string? Password, string From, Uri BaseUrl)
{
    public const string VerifyEmailPath = "verify-email";
    public const string ResetPasswordPath = "reset-password";

    public static EmailSettings? Read(IConfiguration config, bool development)
    {
        var host = config["Email:Host"];
        if (development && string.IsNullOrWhiteSpace(host))
            return null;

        var from = config["Email:FromAddress"];
        var username = config["Email:Username"];
        var password = config["Email:Password"];
        var port = config.GetValue("Email:Port", 587);
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535 ||
            !MailAddress.TryCreate(from, out _) ||
            string.IsNullOrWhiteSpace(username) != string.IsNullOrWhiteSpace(password) ||
            !Uri.TryCreate(config["Email:PublicBaseUrl"], UriKind.Absolute, out var url) ||
            (url.Scheme != Uri.UriSchemeHttps && !(development && url.Scheme == Uri.UriSchemeHttp)) ||
            url.Query.Length != 0 || url.Fragment.Length != 0)
            throw new InvalidOperationException("Configure SMTP host, sender and a public HTTPS base URL for account links.");

        return new(host, port, username, password, from!, url);
    }
}

public sealed record OutgoingEmail(string To, string Subject, string Body, AccountTokenPurpose Purpose);

/// <summary>Delivers one message. Replaced in tests to observe sent mail without SMTP.</summary>
public interface IEmailTransport
{
    Task SendAsync(OutgoingEmail email, CancellationToken ct);
}

/// <summary>
/// Builds account emails as <see cref="EmailOutboxMessage"/> rows. Callers add the row to the same DbContext (and
/// transaction) that creates the account token, so a token is never committed without its mail, then call
/// <see cref="Notify"/> after commit. Requests never wait for SMTP, so the response time of register, forgot-password and
/// request-verification does not reveal whether a message was sent.
/// </summary>
public sealed class AccountEmail(IConfiguration config, IHostEnvironment environment, EmailOutboxSignal signal)
{
    private readonly EmailSettings? settings = EmailSettings.Read(config, environment.IsDevelopment());

    public bool Enabled => settings is not null;

    public void Add(AppDbContext db, string address, AccountTokenPurpose purpose, string token, DateTimeOffset now,
        DateTimeOffset tokenExpiresAt)
    {
        if (settings is null)
            return;

        var path = purpose == AccountTokenPurpose.VerifyEmail ? EmailSettings.VerifyEmailPath : EmailSettings.ResetPasswordPath;
        // The token travels in the fragment, which browsers do not send to servers, so it stays out of access logs.
        var link = settings.BaseUrl.AbsoluteUri.TrimEnd('/') + "/" + path + "#token=" + token;
        db.EmailOutbox.Add(new EmailOutboxMessage
        {
            Recipient = address, Purpose = purpose, Body = link, CreatedAt = now, NextAttemptAt = now,
            // A mail that cannot be delivered before its token expires is useless; it is dropped instead of retried.
            ExpiresAt = tokenExpiresAt
        });
    }

    /// <summary>Wakes this instance's dispatcher; other instances pick the row up on their next poll.</summary>
    public void Notify() => signal.Notify();

    public static string Subject(AccountTokenPurpose purpose) => purpose == AccountTokenPurpose.VerifyEmail
        ? "Verify your LifeTracker email"
        : "Reset your LifeTracker password";
}

/// <summary>In-process wake-up for <see cref="EmailDispatcher"/>, so new mail goes out without waiting for the next poll.</summary>
public sealed class EmailOutboxSignal
{
    private readonly SemaphoreSlim semaphore = new(0, 1);

    public void Notify()
    {
        try
        {
            semaphore.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled; the dispatcher drains every due row when it wakes.
        }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => semaphore.WaitAsync(timeout, ct);
}

/// <summary>
/// Sends rows from the <c>EmailOutbox</c> table. Rows are claimed with <c>FOR UPDATE SKIP LOCKED</c> and a lease
/// (<see cref="Lease"/>), so several instances never send the same row concurrently and a row claimed by a crashed
/// instance is retried after the lease. Failures retry with exponential backoff up to <see cref="MaxAttempts"/>, then the
/// row is marked failed. The link (which holds a raw token) is cleared once a row is sent, failed or past its token's
/// expiry; maintenance deletes rows after <see cref="Retention"/>. Delivery is at least once: a crash between SMTP
/// acceptance and the status update resends the message.
/// </summary>
public sealed class EmailDispatcher(IServiceScopeFactory scopes, IEmailTransport transport, EmailOutboxSignal signal,
    TimeProvider clock, ILogger<EmailDispatcher> logger) : BackgroundService
{
    public const int MaxAttempts = 5;
    public const int BatchSize = 20;
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    private const int MaxErrorLength = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                int processed;
                try
                {
                    processed = await DispatchAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Account email dispatch failed.");
                    processed = 0;
                }
                if (processed < BatchSize)
                    await signal.WaitAsync(PollInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Expires stale rows, then claims and sends one batch of due rows. Returns the number of rows claimed.</summary>
    public async Task<int> DispatchAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = clock.GetUtcNow();
        await db.EmailOutbox.Where(x => x.SentAt == null && x.FailedAt == null && x.ExpiresAt <= now)
            .ExecuteUpdateAsync(x => x.SetProperty(m => m.FailedAt, now).SetProperty(m => m.Body, (string?)null)
                .SetProperty(m => m.LastError, "Expired before delivery."), ct);

        var leaseEnd = now + Lease;
        var claimed = await db.EmailOutbox.FromSql($"""
            UPDATE "EmailOutbox" SET "Attempts" = "Attempts" + 1, "NextAttemptAt" = {leaseEnd}
            WHERE "Id" IN (
                SELECT "Id" FROM "EmailOutbox"
                WHERE "SentAt" IS NULL AND "FailedAt" IS NULL AND "NextAttemptAt" <= {now} AND "ExpiresAt" > {now}
                ORDER BY "NextAttemptAt"
                LIMIT {BatchSize}
                FOR UPDATE SKIP LOCKED)
            RETURNING *
            """).AsNoTracking().ToListAsync(ct);

        foreach (var message in claimed.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id))
            await SendAsync(db, message, ct);
        return claimed.Count;
    }

    private async Task SendAsync(AppDbContext db, EmailOutboxMessage message, CancellationToken ct)
    {
        string error;
        try
        {
            if (message.Body is null)
                throw new InvalidOperationException("The message has no body.");
            await transport.SendAsync(new OutgoingEmail(message.Recipient, AccountEmail.Subject(message.Purpose), message.Body,
                message.Purpose), ct);
            var sentAt = clock.GetUtcNow();
            // Status updates must not be skipped on shutdown: a sent row left claimed would be resent after the lease.
            await db.EmailOutbox.Where(x => x.Id == message.Id).ExecuteUpdateAsync(x => x
                .SetProperty(m => m.SentAt, sentAt).SetProperty(m => m.Body, (string?)null)
                .SetProperty(m => m.LastError, (string?)null), CancellationToken.None);
            return;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            if (error.Length > MaxErrorLength)
                error = error[..MaxErrorLength];
        }

        var now = clock.GetUtcNow();
        if (message.Attempts >= MaxAttempts || message.Body is null)
        {
            logger.LogWarning("Account email for purpose {Purpose} failed permanently after {Attempts} attempts.",
                message.Purpose, message.Attempts);
            await db.EmailOutbox.Where(x => x.Id == message.Id).ExecuteUpdateAsync(x => x
                .SetProperty(m => m.FailedAt, now).SetProperty(m => m.Body, (string?)null)
                .SetProperty(m => m.LastError, error), CancellationToken.None);
            return;
        }

        var retryAt = now + Backoff(message.Attempts);
        logger.LogWarning("Account email delivery for purpose {Purpose} failed (attempt {Attempts}); retrying at {RetryAt}.",
            message.Purpose, message.Attempts, retryAt);
        await db.EmailOutbox.Where(x => x.Id == message.Id).ExecuteUpdateAsync(x => x
            .SetProperty(m => m.NextAttemptAt, retryAt).SetProperty(m => m.LastError, error), CancellationToken.None);
    }

    /// <summary>30 s, 1 min, 2 min, 4 min... after the given number of attempts; well inside the 30-minute reset token.</summary>
    public static TimeSpan Backoff(int attempts) => FirstRetry * Math.Pow(2, Math.Max(0, attempts - 1));
}

public sealed class SmtpEmailTransport(IConfiguration config, IHostEnvironment environment) : IEmailTransport
{
    private readonly EmailSettings? settings = EmailSettings.Read(config, environment.IsDevelopment());

    public async Task SendAsync(OutgoingEmail email, CancellationToken ct)
    {
        if (settings is null)
            return;

        using var message = new MailMessage(settings.From, email.To, email.Subject, email.Body);
        using var client = new SmtpClient(settings.Host, settings.Port)
        {
            EnableSsl = true,
            Credentials = settings.Username is null ? null : new NetworkCredential(settings.Username, settings.Password)
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await client.SendMailAsync(message, timeout.Token);
    }
}
