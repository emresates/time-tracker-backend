namespace LifeTracker.Api.Common;

/// <summary>
/// TEMPORARY, Development only: shows which address the app sees for a request and which proxy headers arrive, so
/// ReverseProxy:KnownNetworks can be set from facts instead of guesses. Remove once the proxy settings are final.
/// </summary>
public static class ProxyDiagnostics
{
    private const string RawAddressKey = "proxy-diagnostics:raw-address";

    /// <summary>Headers proxies use to pass on the client address and scheme. Nothing else is echoed.</summary>
    private static readonly string[] Headers =
    [
        "X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host", "X-Original-For", "X-Original-Proto",
        "X-Real-IP", "Forwarded", "CF-Connecting-IP", "True-Client-IP", "CF-IPCountry", "CF-Ray", "Via",
    ];

    /// <summary>Must run before UseForwardedHeaders: keeps the address of the peer that actually opened the connection.</summary>
    public static IApplicationBuilder UseProxyDiagnosticsCapture(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            context.Items[RawAddressKey] = context.Connection.RemoteIpAddress?.ToString();
            return next(context);
        });

    public static IEndpointRouteBuilder MapProxyDiagnostics(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/debug/ip", (HttpContext context) => Results.Json(new
        {
            note = "Temporary Development-only diagnostics. Remove before production.",
            connectionAddress = context.Items[RawAddressKey] as string,
            addressAfterForwardedHeaders = context.Connection.RemoteIpAddress?.ToString(),
            schemeAfterForwardedHeaders = context.Request.Scheme,
            headers = Headers
                .Where(name => context.Request.Headers.ContainsKey(name))
                .ToDictionary(name => name, name => context.Request.Headers[name].ToString()),
        })).AllowAnonymous();
        return endpoints;
    }
}
