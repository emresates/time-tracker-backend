using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LifeTracker.Api.Authentication;

namespace LifeTracker.Api.Common;

public static class ClientAddress
{
    /// <summary>
    /// Rate-limit partition for a client address. IPv6 clients usually control a whole /64, so it counts as one client.
    /// </summary>
    public static string Partition(IPAddress? address)
    {
        if (address is null)
            return "unknown";
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    public static IPNetwork[] Networks(IConfiguration section) =>
        Values(section).Select(IPNetwork.Parse).ToArray();

    public static bool IsIn(IPAddress? address, IReadOnlyCollection<IPNetwork> networks)
    {
        if (address is null)
            return false;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return networks.Any(x => x.Contains(address));
    }

    /// <summary>Reads a list setting given either as indexed children (Key__0, Key__1) or as one comma-separated value.</summary>
    public static string[] Values(IConfiguration section) =>
        (section.Get<string[]>() is { Length: > 0 } items ? items : (section as IConfigurationSection)?.Value?.Split(',') ?? [])
        .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
}

public static class SecurityHeaders
{
    private static readonly PathString[] NoStorePaths = ["/api/v1/auth", "/api/v1/users"];

    /// <summary>
    /// Adds hardening headers to every response, and no-store to account responses that carry tokens or profile data.
    /// Headers are applied when the response starts so error responses written after a reset keep them.
    /// </summary>
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        var noStore = NoStorePaths.Any(x => context.Request.Path.StartsWithSegments(x, StringComparison.OrdinalIgnoreCase));
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            if (noStore)
            {
                headers.CacheControl = "no-store";
                headers.Pragma = "no-cache";
            }
            return Task.CompletedTask;
        });
        return next(context);
    });

    /// <summary>When Health:AllowedNetworks is set, /health/* answers 404 to clients outside those networks.</summary>
    public static IApplicationBuilder UseHealthRestriction(this IApplicationBuilder app, IConfiguration config)
    {
        var networks = ClientAddress.Networks(config.GetSection("Health:AllowedNetworks"));
        if (networks.Length == 0)
            return app;
        return app.Use((context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/health") &&
                !ClientAddress.IsIn(context.Connection.RemoteIpAddress, networks))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            }
            return next(context);
        });
    }
}

/// <summary>
/// Apple universal link and Android app link association files, so the mobile app (not any app claiming the custom
/// scheme) opens the HTTPS account links in emails. Each file is 404 until its settings are configured.
/// </summary>
public static class AppLinks
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };

    public static void MapAppLinks(this IEndpointRouteBuilder app, IConfiguration config)
    {
        var section = config.GetSection("AppLinks");
        var appleIds = ClientAddress.Values(section.GetSection("AppleAppId"));
        var androidPackage = section["AndroidPackage"]?.Trim();
        var fingerprints = ClientAddress.Values(section.GetSection("AndroidSha256Fingerprints"));
        var prefix = Uri.TryCreate(config["Email:PublicBaseUrl"], UriKind.Absolute, out var baseUrl)
            ? baseUrl.AbsolutePath.TrimEnd('/') : "";
        string[] paths = [prefix + "/" + EmailSettings.VerifyEmailPath, prefix + "/" + EmailSettings.ResetPasswordPath];

        var apple = appleIds.Length == 0 ? null : JsonSerializer.Serialize(new
        {
            applinks = new
            {
                details = new[]
                {
                    new { appIDs = appleIds, components = paths.Select(x => new Dictionary<string, string> { ["/"] = x }).ToArray() }
                }
            }
        }, Json);
        var android = string.IsNullOrEmpty(androidPackage) || fingerprints.Length == 0 ? null : JsonSerializer.Serialize(new[]
        {
            new
            {
                relation = new[] { "delegate_permission/common.handle_all_urls" },
                target = new { @namespace = "android_app", package_name = androidPackage, sha256_cert_fingerprints = fingerprints }
            }
        }, Json);

        app.MapGet("/.well-known/apple-app-site-association", () => Serve(apple)).ExcludeFromDescription();
        app.MapGet("/.well-known/assetlinks.json", () => Serve(android)).ExcludeFromDescription();
    }

    private static IResult Serve(string? json) =>
        json is null ? Results.NotFound() : Results.Text(json, "application/json");
}
