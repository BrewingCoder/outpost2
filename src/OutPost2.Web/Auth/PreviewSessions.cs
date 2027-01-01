using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using OutPost2.Infrastructure.Auth;

namespace OutPost2.Web.Auth;

/// <summary>
/// Keeps a preview session tied to the link it came from (OP2-327).
/// <para>
/// It was not. The session cookie was issued for twelve hours and then renewed by the
/// global sliding expiration whenever more than half had gone, so a session used every few
/// hours lived forever — and nothing looked at the link again after redemption, so revoking
/// it, or letting it expire, did nothing to a session already minted.
/// </para>
/// <para>
/// Three things now bound it. The ticket is not renewable (<c>AllowRefresh = false</c>). It
/// expires at the earlier of <see cref="Cap"/> and the link's own expiry. And on every
/// request the link is looked up again (<see cref="IsLiveAsync"/>), so revoking it ends the
/// session on the next request rather than at some expiry.
/// </para>
/// </summary>
public static class PreviewSessions
{
    /// <summary>Names the link (by its token hash, the table's key) a preview session came from.</summary>
    public const string LinkClaim = "op2:preview-link";

    /// <summary>
    /// The longest one redemption lasts, whatever the link allows. A link good for a week
    /// should not mint a week-long session on its last day; whoever holds it opens it again.
    /// </summary>
    public static readonly TimeSpan Cap = TimeSpan.FromHours(12);

    /// <summary>Where an ended preview session is sent instead of the sign-in page it cannot use.</summary>
    public const string EndedUrl = "/denied?reason=preview-ended";

    private const string EndedKey = "op2:preview-ended";

    public static AuthenticationProperties TicketFor(OutPost2.Core.Auth.PreviewLink link, DateTimeOffset now) => new()
    {
        IsPersistent = false,
        AllowRefresh = false,
        IssuedUtc = now,
        ExpiresUtc = link.ExpiresAt < now + Cap ? link.ExpiresAt : now + Cap,
    };

    /// <summary>
    /// Whether the session's link is still usable. A preview session without a link claim
    /// predates this check and cannot be tied to anything, so it is refused.
    /// <para>
    /// Not cached: a revocation has to apply to the very next request, and the price is one
    /// primary-key read paid only by preview sessions — a design tool's handful of page loads,
    /// not the signed-in traffic.
    /// </para>
    /// </summary>
    public static async Task<bool> IsLiveAsync(ClaimsPrincipal principal, Guid userId, HttpContext http)
    {
        var hash = principal.FindFirst(LinkClaim)?.Value;
        return !string.IsNullOrEmpty(hash)
               && await http.RequestServices.GetRequiredService<IPreviewLinkService>()
                   .IsLiveAsync(userId, hash, http.RequestAborted);
    }

    /// <summary>Records that this request's principal was a preview session refused for its link.</summary>
    public static void MarkEnded(HttpContext http) => http.Items[EndedKey] = true;

    /// <summary>
    /// Whether the challenge on this request is for a preview session that has ended — its
    /// link refused it on this request, or its ticket has simply expired. An expired ticket
    /// never reaches <c>OnValidatePrincipal</c> (the handler drops it first), so the cookie is
    /// read again here; that happens only on the challenge path, never on a normal request.
    /// </summary>
    public static bool Ended(RedirectContext<CookieAuthenticationOptions> ctx)
    {
        if (ctx.HttpContext.Items.ContainsKey(EndedKey)) return true;

        var raw = ctx.Options.CookieManager.GetRequestCookie(ctx.HttpContext, ctx.Options.Cookie.Name!);
        if (string.IsNullOrEmpty(raw)) return false;

        var ticket = ctx.Options.TicketDataFormat.Unprotect(raw);
        var now = (ctx.Options.TimeProvider ?? TimeProvider.System).GetUtcNow();
        return ticket is not null
               && ticket.Principal.IsPreview()
               && ticket.Properties.ExpiresUtc is { } expires && expires < now;   // the handler's own test
    }

    /// <summary>
    /// Sends an ended preview session to say so. An expired ticket's cookie is dropped here
    /// too, so it is not presented again; one refused by its link was already signed out.
    /// </summary>
    public static void RedirectEnded(RedirectContext<CookieAuthenticationOptions> ctx)
    {
        ctx.RedirectUri = EndedUrl;
        if (!ctx.HttpContext.Items.ContainsKey(EndedKey))
            ctx.Options.CookieManager.DeleteCookie(
                ctx.HttpContext, ctx.Options.Cookie.Name!, ctx.Options.Cookie.Build(ctx.HttpContext));
    }
}
