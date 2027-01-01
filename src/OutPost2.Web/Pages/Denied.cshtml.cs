using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using OutPost2.Web.Auth;

namespace OutPost2.Web.Pages;

[AllowAnonymous]
public class DeniedModel : PageModel
{
    public string? Reason { get; private set; }
    public string? Login { get; private set; }

    /// <summary>
    /// "Sign in with a different account", still headed wherever the refused attempt was —
    /// the consent screen it interrupted, typically (OP2-343). <c>/signin/github</c>
    /// validates the address again; sanitising here only keeps this page from echoing a
    /// foreign one into a link.
    /// </summary>
    public string RetryHref { get; private set; } = "/signin/github?prompt=select_account";

    public bool Unconfigured => Reason == "unconfigured";
    public bool Preview => Reason == "preview";

    /// <summary>A preview session that was working and has now ended (OP2-327).</summary>
    public bool PreviewEnded => Reason == "preview-ended";

    public void OnGet(string? reason, string? login, string? returnUrl)
    {
        Reason = reason;

        var back = LocalReturnUrl.AsQuery(returnUrl);
        if (back.Length > 0) RetryHref += "&" + back;

        // Echoed so the user can see WHICH account was refused. Signing in with the wrong
        // one of several GitHub accounts is the common case, and "not authorised" without
        // naming the account leaves no way to tell that is what happened.
        Login = login;
    }
}
