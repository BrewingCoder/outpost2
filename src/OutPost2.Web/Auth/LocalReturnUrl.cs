using Microsoft.AspNetCore.Http.HttpResults;

namespace OutPost2.Web.Auth;

/// <summary>
/// Where to send someone once they have signed in. Every sign-in entry point that takes a
/// return address from the request runs it through here, and nowhere else decides.
/// <para>
/// The address arrives in a query string anyone can write, so accepting it as given would
/// make the sign-in page an open redirect: a link to this host that ends on someone else's,
/// with the trust of having just signed in to this one (OP2-343).
/// </para>
/// </summary>
public static class LocalReturnUrl
{
    public const string Home = "/";

    /// <summary>
    /// The address itself when it is a path on this host, otherwise <see cref="Home"/>.
    /// <para>
    /// Local means ASP.NET's own rule (<see cref="RedirectHttpResult.IsLocalUrl"/>): it
    /// starts with a single <c>/</c>, is not <c>//</c> or <c>/\</c> (which a browser reads
    /// as another host), and holds no control characters (a browser strips a tab or a
    /// newline, so <c>/\t/evil</c> arrives as <c>//evil</c>). Anything with a scheme fails
    /// the first test.
    /// </para>
    /// <para>
    /// The <c>~/</c> form that rule also accepts is refused here. It means "relative to the
    /// app root" only to <c>LocalRedirect</c>; an authentication handler puts the string in
    /// a Location header verbatim, where it is a relative path nobody meant.
    /// </para>
    /// <para>
    /// Already-decoded input is what this judges. Query binding decodes once, so
    /// <c>%2F%2Fevil</c> reaches here as <c>//evil</c> and is refused; a doubly encoded
    /// <c>/%2F%2Fevil</c> stays a path with percent signs in it, which a browser resolves
    /// against this host and never decodes into a second slash.
    /// </para>
    /// </summary>
    public static string Sanitize(string? candidate) =>
        !string.IsNullOrEmpty(candidate)
        && candidate[0] == '/'
        && RedirectHttpResult.IsLocalUrl(candidate)
            ? candidate
            : Home;

    /// <summary>
    /// The query string a sign-in link needs to carry <paramref name="returnUrl"/> onward:
    /// empty when there is nowhere better than home to go, so a plain sign-in keeps its
    /// plain link.
    /// </summary>
    public static string AsQuery(string? returnUrl, string name = "returnUrl")
    {
        var safe = Sanitize(returnUrl);
        return safe == Home ? "" : $"{name}={Uri.EscapeDataString(safe)}";
    }
}
