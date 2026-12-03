using System.Net;

namespace LifeTracker.Api.Common;

/// <summary>
/// Public privacy policy and terms of use at /privacy and /terms (linked from the app's paywall and the store listing).
/// The pages are static HTML in Legal/ (Turkish and English on one page, picked by the browser language or ?lang=).
/// The contact address comes from Legal:ContactEmail.
/// </summary>
public static class LegalPages
{
    /// <summary>Shown on both pages; change it whenever their text changes.</summary>
    public const string Updated = "2026-12-03";

    public static void MapLegalPages(this IEndpointRouteBuilder app, IConfiguration config)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Legal");
        var layoutPath = Path.Combine(folder, "_layout.html");
        if (!File.Exists(layoutPath)) return;
        var layout = File.ReadAllText(layoutPath);
        // Unset: the gap is visible on the page instead of an address nobody reads.
        var contact = WebUtility.HtmlEncode(config["Legal:ContactEmail"]?.Trim() is { Length: > 0 } email ? email : "Legal:ContactEmail");

        string Render(string file, string titleTr, string titleEn) => layout
            .Replace("{{BODY}}", File.ReadAllText(Path.Combine(folder, file)))
            .Replace("{{TITLE}}", titleTr).Replace("{{TITLE_TR}}", titleTr).Replace("{{TITLE_EN}}", titleEn)
            .Replace("{{UPDATED}}", Updated)
            .Replace("{{CONTACT_EMAIL}}", contact);

        var privacy = Render("privacy.html", "Gizlilik Politikası", "Privacy Policy");
        var terms = Render("terms.html", "Kullanım Koşulları", "Terms of Use");
        app.MapGet("/privacy", () => Results.Content(privacy, "text/html; charset=utf-8")).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/terms", () => Results.Content(terms, "text/html; charset=utf-8")).AllowAnonymous().ExcludeFromDescription();
    }
}
