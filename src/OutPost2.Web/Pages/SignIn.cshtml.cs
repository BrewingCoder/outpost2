using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using OutPost2.Web.Auth;

namespace OutPost2.Web.Pages;

[AllowAnonymous]
public class SignInModel(GitHubOptions github) : PageModel
{
    public bool Configured => github.IsConfigured;

    /// <summary>
    /// The GitHub button's target, carrying on wherever the visitor was headed when they
    /// were sent here. Without it, signing in from an MCP client's consent flow landed on
    /// the home page and stranded the client (OP2-343).
    /// <para>
    /// Sanitised here so the page never echoes a foreign address into a link, but this is
    /// not the check that matters: <c>/signin/github</c> validates again, because anyone
    /// can call it directly.
    /// </para>
    /// </summary>
    public string GitHubHref { get; private set; } = "/signin/github";

    /// <summary>Arrived here from Sign out (OP2-354).</summary>
    public bool SignedOut { get; private set; }

    // "ReturnUrl" is the cookie handler's parameter name: it is what LoginPath receives.
    public void OnGet(string? returnUrl, string? signedOut)
    {
        SignedOut = signedOut == "1" && User.Identity?.IsAuthenticated != true;
        var q = LocalReturnUrl.AsQuery(returnUrl);
        GitHubHref = q.Length == 0 ? "/signin/github" : "/signin/github?" + q;
    }
}
