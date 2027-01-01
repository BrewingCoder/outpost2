using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using OutPost2.Core.Auth;
using OutPost2.Infrastructure.Auth;
using OutPost2.Web.Connections;

namespace OutPost2.Web.Pages;

[Authorize]
public class PreviewLinksModel(IPreviewLinkService links) : PageModel
{
    public IReadOnlyList<PreviewLink> Links { get; private set; } = [];

    /// <summary>
    /// The full URL, present only in the response to the POST that minted it. It is not
    /// stored, so leaving the page loses it — deliberately: a credential that can be re-read
    /// later is one that lives somewhere, and this one lives nowhere.
    /// <para>
    /// It is never put in a URL (OP2-334). Minting used to redirect to
    /// <c>/preview-links?token=…</c>, which wrote a working link into browser history, the
    /// access log and any proxy in between.
    /// </para>
    /// </summary>
    public string? JustMintedUrl { get; private set; }

    public string? JustMintedExpires { get; private set; }

    public async Task OnGetAsync() => Links = await links.ListAsync(User.UserId());

    /// <summary>
    /// Mints a link and renders the page with it, rather than redirecting. Antiforgery is
    /// validated by Razor Pages for every POST handler, and a preview session cannot reach
    /// this at all: <see cref="OutPost2.Web.Auth.PreviewReadOnlyMiddleware"/> refuses its POSTs.
    /// </summary>
    public async Task<IActionResult> OnPostAsync(string? label, int? hours)
    {
        var lifetime = hours is > 0 ? TimeSpan.FromHours(hours.Value) : (TimeSpan?)null;
        var (link, token) = await links.MintAsync(User.UserId(), label ?? "", lifetime, HttpContext.RequestAborted);

        JustMintedUrl = $"{Request.Scheme}://{Request.Host}/preview?t={Uri.EscapeDataString(token)}";
        JustMintedExpires = link.ExpiresAt.ToString("u");
        Links = await links.ListAsync(User.UserId(), HttpContext.RequestAborted);

        // This response body holds a live credential: keep it out of every cache, the
        // browser's back-forward cache included.
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        return Page();
    }

    public static string Ago(DateTimeOffset t) => ConnectionsModel.Ago(t);
}
