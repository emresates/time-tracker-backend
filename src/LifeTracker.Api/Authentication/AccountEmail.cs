using System.Net;
using System.Net.Mail;
using LifeTracker.Api.Models;

namespace LifeTracker.Api.Authentication;

public sealed record EmailSettings(string Host, int Port, string? Username, string? Password, string From, Uri BaseUrl)
{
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

public sealed class AccountEmail(IConfiguration config, IHostEnvironment environment, ILogger<AccountEmail> logger)
{
    private readonly EmailSettings? settings = EmailSettings.Read(config, environment.IsDevelopment());

    public bool Enabled => settings is not null;

    public async Task SendAsync(string address, AccountTokenPurpose purpose, string token, CancellationToken ct)
    {
        if (settings is null)
            return;

        var verify = purpose == AccountTokenPurpose.VerifyEmail;
        var path = verify ? "verify-email" : "reset-password";
        var link = settings.BaseUrl.AbsoluteUri.TrimEnd('/') + "/" + path + "#token=" + token;
        using var message = new MailMessage(settings.From, address,
            verify ? "Verify your LifeTracker email" : "Reset your LifeTracker password", link);
        using var client = new SmtpClient(settings.Host, settings.Port)
        {
            EnableSsl = true,
            Credentials = settings.Username is null ? null : new NetworkCredential(settings.Username, settings.Password)
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await client.SendMailAsync(message, timeout.Token);
        }
        catch (Exception ex) when (ex is SmtpException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Account email delivery failed for purpose {Purpose}.", purpose);
        }
    }
}
