using System.Net;

namespace LifeTracker.Api.Common;

/// <summary>
/// Public privacy policy, terms of use and support at /privacy, /terms and /support (linked from the app's paywall and the store listing).
/// The pages are static HTML in Legal/ (Turkish and English on one page, picked by the browser language or ?lang=).
/// Also a short support page at /support (the App Store's Support URL). Legal:ContactEmail is optional.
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
        // Optional: without an address, people are pointed to the in-app tools and the support page instead.
        var email = config["Legal:ContactEmail"]?.Trim();
        var mail = string.IsNullOrEmpty(email) ? null : WebUtility.HtmlEncode(email);
        var link = mail is null ? null : $"<a href=\"mailto:{mail}\">{mail}</a>";
        var contact = new Dictionary<string, string>
        {
            ["{{CONTACT_TR}}"] = link is null
                ? "Sorularında <a href=\"/support\">Destek</a> sayfasına ve uygulamadaki Yardım merkezine göz atabilirsin."
                : $"Sorularını ve taleplerini {link} adresine gönderebilirsin.",
            ["{{CONTACT_EN}}"] = link is null
                ? "For questions, see the <a href=\"/support?lang=en\">Support</a> page and the Help center in the app."
                : $"Send questions and requests to {link}.",
            ["{{CONTACT_RIGHTS_TR}}"] = link is null
                ? "Hesabını silmek ve verilerini dışa aktarmak için uygulamadaki araçları kullanabilirsin."
                : $"Diğer talepler için {link} adresine yaz.",
            ["{{CONTACT_RIGHTS_EN}}"] = link is null
                ? "Use the in-app tools to delete your account and export your data."
                : $"For anything else, write to {link}.",
        };

        string Render(string file, string titleTr, string titleEn)
        {
            var html = layout
                .Replace("{{BODY}}", File.ReadAllText(Path.Combine(folder, file)))
                .Replace("{{TITLE}}", titleTr).Replace("{{TITLE_TR}}", titleTr).Replace("{{TITLE_EN}}", titleEn)
                .Replace("{{UPDATED}}", Updated);
            foreach (var (key, value) in contact) html = html.Replace(key, value);
            return html;
        }

        var privacy = Render("privacy.html", "Gizlilik Politikası", "Privacy Policy");
        var terms = Render("terms.html", "Kullanım Koşulları", "Terms of Use");
        app.MapGet("/privacy", () => Results.Content(privacy, "text/html; charset=utf-8")).AllowAnonymous().ExcludeFromDescription();
        var support = Render("support.html", "Destek", "Support");
        app.MapGet("/terms", () => Results.Content(terms, "text/html; charset=utf-8")).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/support", () => Results.Content(support, "text/html; charset=utf-8")).AllowAnonymous().ExcludeFromDescription();
    }
}
