namespace OutPost2.Core.Auth;

/// <summary>
/// Which redirect URIs a dynamically registered client may have (OP2-329).
/// <para>
/// Registration is anonymous, so whatever is accepted here is chosen by anyone who can reach
/// the server — and the redirect URI is where an authorization code, and the person's
/// browser, are sent. Three kinds are allowed, following RFC 8252 and the OAuth 2.1 draft:
/// </para>
/// <list type="bullet">
///   <item><c>https</c> to any host — a web client such as claude.ai.</item>
///   <item><c>http</c> to the loopback interface only: <c>localhost</c>, <c>127.0.0.1</c> or
///   <c>[::1]</c>, on any port (RFC 8252 §7.3). A native app such as Claude Desktop or Claude
///   Code listens there for the answer; nothing off the machine can.</item>
///   <item>A private-use scheme in reverse-domain form, such as <c>com.example.app:/cb</c>
///   (RFC 8252 §7.1). It has to contain a dot, which is what keeps <c>javascript:</c>,
///   <c>data:</c>, <c>file:</c> and <c>vbscript:</c> out without a list of them having to be
///   complete.</item>
/// </list>
/// <para>
/// Refused besides: fragments (RFC 6749 §3.1.2), user-info (<c>https://claude.ai@evil.test/</c>
/// reads as claude.ai to a person and goes to evil.test), whitespace or control characters,
/// and anything longer than an authorization code's column can store.
/// </para>
/// <para>
/// Checked at registration and again whenever a URI is about to be used (authorize, the
/// consent page, approve), so a client registered before these rules cannot use a URI they
/// refuse.
/// </para>
/// </summary>
public static class RedirectUriPolicy
{
    /// <summary>The length of <c>oauth_auth_codes.RedirectUri</c>. A longer URI could register and then never redeem.</summary>
    public const int MaxLength = 500;

    /// <summary>Hosts a plain-http redirect may name. Exactly these, as RFC 8252 §7.3 and §8.3 describe.</summary>
    private static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "[::1]"];

    /// <summary>
    /// Schemes refused by name. The dot rule already excludes every one of them; they are
    /// listed so the refusal says what it is, and so that rule is not the only thing in the way.
    /// </summary>
    private static readonly string[] Dangerous = ["javascript", "data", "file", "vbscript", "about", "blob", "filesystem"];

    /// <summary>Why <paramref name="uri"/> may not be a redirect URI, or null when it may.</summary>
    public static string? Problem(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return "is empty";
        if (uri.Length > MaxLength) return $"is longer than {MaxLength} characters";

        // Before parsing: Uri trims and escapes, and the comparison at authorize is against
        // the string exactly as registered.
        if (uri.Any(c => c <= ' ' || c == '\u007f')) return "contains whitespace or control characters";
        if (uri.Contains('#')) return "has a fragment, which a redirect URI must not (RFC 6749 §3.1.2)";

        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u)) return "is not an absolute URI";

        var scheme = u.Scheme.ToLowerInvariant();
        if (Dangerous.Contains(scheme)) return $"uses the {scheme}: scheme";

        if (u.UserInfo.Length > 0) return "carries user information before the host";

        switch (scheme)
        {
            case "https":
                return u.Host.Length == 0 ? "has no host" : null;

            case "http":
                return LoopbackHosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase)
                    ? null
                    : "uses plain http to a host other than localhost, 127.0.0.1 or [::1]";

            default:
                // RFC 8252 §7.1: a private-use scheme is a reverse domain name the app
                // controls, so it has at least two labels and none of them is empty.
                var labels = scheme.Split('.');
                return labels.Length >= 2 && labels.All(l => l.Length > 0)
                    ? null
                    : $"uses the {scheme}: scheme; only https, http to loopback, or a reverse-domain "
                      + "private-use scheme such as com.example.app: are allowed";
        }
    }

    public static bool IsAllowed(string? uri) => Problem(uri) is null;

    /// <summary>
    /// Whether <paramref name="uri"/> is a loopback redirect, which means the answer goes to
    /// an app on the person's own computer rather than to a website.
    /// </summary>
    public static bool IsLoopback(string? uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u)
        && u.Scheme == Uri.UriSchemeHttp
        && LoopbackHosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase);
}
