using System.Net;
using System.Net.Mail;
using System.Threading.Channels;
using LifeTracker.Api.Models;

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
/// Builds account emails and hands them to <see cref="EmailQueue"/>. Requests never wait for SMTP, so the response time
/// of register, forgot-password and request-verification does not reveal whether a message was sent.
/// </summary>
public sealed class AccountEmail(IConfiguration config, IHostEnvironment environment, EmailQueue queue, ILogger<AccountEmail> logger)
{
    private readonly EmailSettings? settings = EmailSettings.Read(config, environment.IsDevelopment());

    public bool Enabled => settings is not null;

    public void Enqueue(string address, AccountTokenPurpose purpose, string token)
    {
        if (settings is null)
            return;

        var verify = purpose == AccountTokenPurpose.VerifyEmail;
        var path = verify ? EmailSettings.VerifyEmailPath : EmailSettings.ResetPasswordPath;
        // The token travels in the fragment, which browsers do not send to servers, so it stays out of access logs.
        var link = settings.BaseUrl.AbsoluteUri.TrimEnd('/') + "/" + path + "#token=" + token;
        var email = new OutgoingEmail(address,
            verify ? "Verify your LifeTracker email" : "Reset your LifeTracker password", link, purpose);
        if (!queue.TryEnqueue(email))
            logger.LogWarning("Account email queue is full; dropped a message for purpose {Purpose}.", purpose);
    }
}

public sealed class EmailQueue
{
    public const int Capacity = 1_000;

    private readonly Channel<OutgoingEmail> channel = Channel.CreateBounded<OutgoingEmail>(
        new BoundedChannelOptions(Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

    public bool TryEnqueue(OutgoingEmail email) => channel.Writer.TryWrite(email);

    public IAsyncEnumerable<OutgoingEmail> ReadAllAsync(CancellationToken ct) => channel.Reader.ReadAllAsync(ct);
}

/// <summary>
/// Sends queued account emails one at a time. Messages still queued at shutdown are lost; users can request a new link.
/// </summary>
public sealed class EmailDispatcher(EmailQueue queue, IEmailTransport transport, ILogger<EmailDispatcher> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var email in queue.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await transport.SendAsync(email, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Account email delivery failed for purpose {Purpose}.", email.Purpose);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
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
