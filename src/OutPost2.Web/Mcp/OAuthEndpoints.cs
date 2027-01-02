using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Extensions;
using OutPost2.Core.Auth;
using OutPost2.Infrastructure.Auth;
using OutPost2.Infrastructure.Connections;
using OutPost2.Web.Auth;
using OutPost2.Web.Connections;

namespace OutPost2.Web.Mcp;

/// <summary>
/// We are an OAuth 2.1 authorization server to MCP clients, while simultaneously being an
/// OAuth client to GitHub (identity) and Microsoft (data). Three legs; keeping them
/// distinct is what makes per-connection token scoping possible at all.
/// </summary>
public static class OAuthEndpoints
{
    // Fixed values from RFC 8414 and RFC 9728. Hoisted out of the handlers because they
    // are constants of the protocol rather than of a request, and a discovery document
    // should not allocate six arrays to say the same thing it said last time.
    private static readonly string[] BearerMethods = ["header"];
    private static readonly string[] ResponseTypes = ["code"];
    private static readonly string[] GrantTypes = ["authorization_code", "refresh_token"];
    private static readonly string[] CodeChallengeMethods = ["S256"];
    private static readonly string[] NoClientAuth = ["none"];

    public static void MapMcpOAuth(this WebApplication app, string publicBaseUrl)
    {
        var baseUrl = publicBaseUrl.TrimEnd('/');

        // ── discovery ───────────────────────────────────────────────────────
        // RFC 9728. Claude probes this to learn WHERE to authenticate; a 404 here makes
        // the connector report the server as broken rather than as needing sign-in.
        app.MapGet("/.well-known/oauth-protected-resource", () => Results.Json(new
        {
            resource = baseUrl,
            authorization_servers = new[] { baseUrl },
            bearer_methods_supported = BearerMethods,
        })).AllowAnonymous();

        app.MapGet("/.well-known/oauth-protected-resource/mcp", () => Results.Json(new
        {
            resource = $"{baseUrl}/mcp",
            authorization_servers = new[] { baseUrl },
            bearer_methods_supported = BearerMethods,
        })).AllowAnonymous();

        // RFC 8414.
        app.MapGet("/.well-known/oauth-authorization-server", () => Results.Json(new
        {
            issuer = baseUrl,
            authorization_endpoint = $"{baseUrl}/oauth/authorize",
            token_endpoint = $"{baseUrl}/oauth/token",
            registration_endpoint = $"{baseUrl}/oauth/register",
            response_types_supported = ResponseTypes,
            grant_types_supported = GrantTypes,
            // S256 only. "plain" offers no protection and exists solely for clients that
            // cannot hash, which is not a category we need to serve.
            code_challenge_methods_supported = CodeChallengeMethods,
            token_endpoint_auth_methods_supported = NoClientAuth,
        })).AllowAnonymous();

        // ── dynamic client registration (RFC 7591) ──────────────────────────
        app.MapPost("/oauth/register", async (RegistrationRequest req, IOAuthService oauth) =>
        {
            if (RegistrationProblem(req) is { } refused)
                return Results.Json(refused, statusCode: StatusCodes.Status400BadRequest);

            var redirects = req.RedirectUris!.ToList();
            var client = await oauth.RegisterClientAsync(req.ClientName ?? "MCP client", redirects);

            return Results.Json(new
            {
                client_id = client.ClientId,
                client_name = client.ClientName,
                redirect_uris = client.Redirects(),
                token_endpoint_auth_method = "none",
                grant_types = GrantTypes,
            }, statusCode: 201);
        })
        // Called by an MCP client with fetch(), anonymously, with a JSON body. It acts on
        // no one's behalf — anyone may register a client, which is what RFC 7591 is — so
        // there is no session for a forged request to borrow (OP2-328).
        .DisableAntiforgery()
        .AllowAnonymous()
        .RequireRateLimiting(RateLimits.Register);

        // ── authorize ───────────────────────────────────────────────────────
        // Requires a signed-in GitHub session. The user approves here, choosing which
        // connections this client may reach.
        app.MapGet("/oauth/authorize", async (
            HttpContext ctx, IOAuthService oauth,
            string client_id, string redirect_uri, string? state,
            string? code_challenge, string? code_challenge_method, string? resource) =>
        {
            var client = await oauth.FindClientAsync(client_id);
            if (client is null) return Results.BadRequest("Unknown client.");

            // Exact match, never a prefix: a loose comparison here is an open redirect
            // that leaks authorization codes to an attacker-controlled host.
            if (!client.Redirects().Contains(redirect_uri, StringComparer.Ordinal))
                return Results.BadRequest("redirect_uri does not match this client's registration.");

            // Registered before the scheme rules existed, perhaps. Never redirected to: an
            // error here goes to the browser, not to the URI in question (RFC 6749 §4.1.2.1).
            if (RedirectUriPolicy.Problem(redirect_uri) is { } why)
                return Results.BadRequest($"redirect_uri is not allowed: it {why}.");

            if (string.IsNullOrEmpty(code_challenge) || code_challenge_method != "S256")
                return Results.BadRequest("PKCE with S256 is required.");

            // RFC 8707. The client names the resource it intends the token for; if that
            // is some OTHER server, refuse rather than mint a credential it could then
            // present there. Nothing stops it asking that server directly — the point is
            // that this one does not help, which is what makes a confused deputy possible.
            if (!string.IsNullOrEmpty(resource) && !IdentifiesThisServer(resource, publicBaseUrl))
                return Results.BadRequest("resource does not identify this server.");

            if (ctx.User.Identity?.IsAuthenticated != true)
                return Results.Challenge(
                    new AuthenticationProperties { RedirectUri = ctx.Request.GetEncodedPathAndQuery() },
                    [CookieAuthenticationDefaults.AuthenticationScheme]);

            // Show the consent screen rather than auto-approving. The user is about to
            // hand a third party standing access to their mail; that deserves a decision.
            var qs = $"?client_id={Uri.EscapeDataString(client_id)}" +
                     $"&redirect_uri={Uri.EscapeDataString(redirect_uri)}" +
                     $"&code_challenge={Uri.EscapeDataString(code_challenge)}" +
                     $"&state={Uri.EscapeDataString(state ?? "")}";

            return Results.Redirect("/authorize" + qs);
        }).AllowAnonymous();

        // The consent form posts here.
        app.MapPost("/oauth/approve", async (
            HttpContext ctx, IOAuthService oauth, IConnectionStore store, UserAccess allowlist,
            [FromForm] string client_id, [FromForm] string redirect_uri,
            [FromForm] string code_challenge, [FromForm] string? state,
            [FromForm] string? access) =>
        {
            var client = await oauth.FindClientAsync(client_id);
            if (client is null || !client.Redirects().Contains(redirect_uri, StringComparer.Ordinal)
                || !RedirectUriPolicy.IsAllowed(redirect_uri))
                return Results.BadRequest("Invalid client or redirect.");

            // Read as every value posted under the name, not bound as one string: binding
            // joined them with commas, and a label containing a comma split in two.
            var ticked = (await ctx.Request.ReadFormAsync())["connections"]
                .Where(v => v is not null).Select(v => v!).ToList();

            var userId = ctx.User.UserId();
            var (limit, problem) = ConsentedLimit(access, ticked, await store.ListAsync(userId));

            // Back to the same consent screen, saying what was missing. Nothing has been
            // granted, and the person is mid-decision, so a bare 400 would strand them.
            if (limit is null)
                return Results.Redirect(
                    $"/authorize?client_id={Uri.EscapeDataString(client_id)}" +
                    $"&redirect_uri={Uri.EscapeDataString(redirect_uri)}" +
                    $"&code_challenge={Uri.EscapeDataString(code_challenge)}" +
                    $"&state={Uri.EscapeDataString(state ?? "")}" +
                    $"&error={Uri.EscapeDataString(problem!)}");

            // The cookie is already re-checked against the allowlist on every request; this
            // is the point a grant is minted, so it does not rely on that alone (OP2-326).
            if (!await allowlist.AllowsAsync(userId, ctx.RequestAborted)) return Results.Forbid();

            var code = await oauth.IssueAuthCodeAsync(
                client_id, userId, redirect_uri, code_challenge, limit);

            var sep = redirect_uri.Contains('?') ? "&" : "?";
            var back = $"{redirect_uri}{sep}code={Uri.EscapeDataString(code)}";
            if (!string.IsNullOrEmpty(state)) back += $"&state={Uri.EscapeDataString(state)}";

            return Results.Redirect(back);
        }).RequireAuthorization();

        // ── token ───────────────────────────────────────────────────────────
        app.MapPost("/oauth/token", async (HttpContext ctx, IOAuthService oauth, UserAccess access) =>
        {
            var form = await ctx.Request.ReadFormAsync();

            // A refresh or a code for someone taken off the allowlist (OP2-326). Without this
            // a Claude app's refresh token renewed itself indefinitely after the removal.
            if (await access.RefusesGrantAsync(form, ctx.RequestAborted))
                return Results.Json(new { error = "invalid_grant" }, statusCode: 400);

            var grantType = form["grant_type"].ToString();
            var clientId = form["client_id"].ToString();

            TokenGrant? grant = grantType switch
            {
                "authorization_code" => await oauth.RedeemCodeAsync(
                    form["code"].ToString(), clientId,
                    form["redirect_uri"].ToString(), form["code_verifier"].ToString()),

                "refresh_token" => await oauth.RefreshAsync(form["refresh_token"].ToString(), clientId),

                _ => null,
            };

            if (grant is null)
                return Results.Json(new { error = "invalid_grant" }, statusCode: 400);

            return Results.Json(new
            {
                access_token = grant.AccessToken,
                refresh_token = grant.RefreshToken,
                token_type = "Bearer",
                expires_in = grant.ExpiresInSeconds,
            });
        })
        // The client's back channel: it authenticates with the code plus its PKCE verifier,
        // or a refresh token, never with the cookie — so a cross-site post here has nothing
        // of the victim's to spend. An MCP client has no page to take a token from (OP2-328).
        .DisableAntiforgery()
        .AllowAnonymous()
        .RequireRateLimiting(RateLimits.Token);

        // ── revoke, from the web app ────────────────────────────────────────
        app.MapPost("/oauth/revoke-token", async (HttpContext ctx, IOAuthService oauth, string hash) =>
        {
            await oauth.RevokeAsync(ctx.User.UserId(), hash);
            return Results.Redirect("/connections");
        }).RequireAuthorization();
    }

    /// <summary>
    /// Why a consent was sent back, by code. The consent page shows the sentence for a code
    /// and ignores anything else, so a crafted link cannot put words of its own on the one
    /// page where somebody decides whether to trust an app.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ConsentProblems = new Dictionary<string, string>
    {
        ["choose"] = "Choose whether this app can use every connection, or only the ones you tick.",
        ["tick"] = "Tick at least one connection, or choose every connection.",
        ["both"] = "You chose every connection and also ticked some. Choose one or the other.",
    };

    /// <summary>
    /// What the consent form said, as a limit — or which of <see cref="ConsentProblems"/>
    /// it ran into (OP2-323).
    /// <para>
    /// "All" is a choice the person makes, never what an empty form means: an empty list
    /// meaning "no restriction" is how a limit fails open. Ticked connections are ids, and
    /// only ids of this user's own connections count — the form is posted by a browser and
    /// can say anything.
    /// </para>
    /// </summary>
    public static (ConnectionLimit? Limit, string? Problem) ConsentedLimit(
        string? access, IReadOnlyList<string>? ticked, IReadOnlyList<Core.Connections.Connection> owned)
    {
        var boxes = (ticked ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();

        switch (access?.Trim())
        {
            case "all" when boxes.Count > 0:
                return (null, "both");

            case "all":
                return (ConnectionLimit.All, null);

            case "some":
                var mine = owned.Select(c => c.Id).ToHashSet();
                var ids = boxes
                    .Select(b => Guid.TryParse(b, out var g) ? g : Guid.Empty)
                    .Where(mine.Contains)
                    .ToList();

                return ids.Count == 0
                    ? (null, "tick")
                    : (ConnectionLimit.Only(ids), null);

            default:
                return (null, "choose");
        }
    }

    public sealed record RegistrationRequest(
        [property: JsonPropertyName("client_name")] string? ClientName,
        [property: JsonPropertyName("redirect_uris")] string[]? RedirectUris);

    /// <summary>More redirect URIs than any real client registers. Each one is a place a code can be sent.</summary>
    public const int MaxRedirectUris = 10;

    /// <summary>The length of <c>oauth_clients.ClientName</c>; a longer one was a 500 from the insert.</summary>
    public const int MaxClientNameLength = 200;

    /// <summary>
    /// Why a registration is refused, as an RFC 7591 §3.2.2 error body, or null when it is
    /// acceptable (OP2-329). Every URI must pass <see cref="RedirectUriPolicy"/>: one bad
    /// entry refuses the lot rather than being dropped quietly, so the client learns which
    /// of its URIs will never work.
    /// </summary>
    public static object? RegistrationProblem(RegistrationRequest req)
    {
        var uris = req.RedirectUris ?? [];

        if (uris.Length == 0)
            return RegistrationError("invalid_redirect_uri", "At least one redirect_uri is required.");

        if (uris.Length > MaxRedirectUris)
            return RegistrationError("invalid_redirect_uri", $"At most {MaxRedirectUris} redirect_uris may be registered.");

        foreach (var uri in uris)
            if (RedirectUriPolicy.Problem(uri) is { } why)
                return RegistrationError("invalid_redirect_uri", $"The redirect_uri \"{Shorten(uri)}\" {why}.");

        if (req.ClientName is { Length: > MaxClientNameLength })
            return RegistrationError("invalid_client_metadata", $"client_name is longer than {MaxClientNameLength} characters.");

        return null;
    }

    private static object RegistrationError(string error, string description) =>
        new Dictionary<string, string> { ["error"] = error, ["error_description"] = description };

    // Echoed back to whoever sent it, so only length needs limiting.
    private static string Shorten(string? s) =>
        s is null ? "" : s.Length <= 80 ? s : s[..80] + "…";

    /// <summary>
    /// Whether an RFC 8707 <c>resource</c> value names this deployment. Accepts the site
    /// root and the MCP endpoint, with or without a trailing slash, because clients
    /// legitimately differ on which they send — but compares host and path rather than
    /// prefix-matching, so "https://outpost.example.com.evil.test/mcp" is not a match.
    /// </summary>
    public static bool IdentifiesThisServer(string resource, string publicBaseUrl)
    {
        if (!Uri.TryCreate(resource, UriKind.Absolute, out var asked)) return false;
        if (!Uri.TryCreate(publicBaseUrl, UriKind.Absolute, out var ours)) return false;

        if (!string.Equals(asked.Host, ours.Host, StringComparison.OrdinalIgnoreCase)) return false;
        if (asked.Port != ours.Port) return false;

        var path = asked.AbsolutePath.TrimEnd('/');
        return path.Length == 0 || path.Equals("/mcp", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Authenticates <c>/mcp</c> from a Bearer token.
/// <para>
/// A failure must be a 401 carrying <c>WWW-Authenticate</c> with the resource-metadata
/// pointer — not the cookie pipeline's 302 to an HTML sign-in page. An MCP client cannot
/// follow a redirect to a login form; it reads the challenge header to discover where to
/// authenticate, and a 302 makes the server look broken rather than unauthenticated.
/// </para>
/// </summary>
public sealed class McpBearerMiddleware(RequestDelegate next, string publicBaseUrl)
{
    /// <summary>The authentication type of the principal built here. Only this one is ever limited.</summary>
    public const string AuthenticationType = "mcp";

    /// <summary>Which connections the token reaches, as <see cref="ConnectionLimit.ToClaim"/> wrote it.</summary>
    public const string LimitClaim = "op2:connections";

    public async Task InvokeAsync(HttpContext ctx, IOAuthService oauth, UserAccess access)
    {
        var header = ctx.Request.Headers.Authorization.ToString();

        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            await ChallengeAsync(ctx, "missing_token");
            return;
        }

        var token = await oauth.ValidateAsync(header["Bearer ".Length..].Trim());

        // A live token for someone no longer on the allowlist is as good as none (OP2-326).
        // The same 401 and challenge, so the client does what it does for any dead token.
        if (token is null || !await access.AllowsAsync(token.UserId, ctx.RequestAborted))
        {
            await ChallengeAsync(ctx, "invalid_token");
            return;
        }

        var identity = new ClaimsIdentity(AuthenticationType);
        identity.AddClaim(new Claim("op2:uid", token.UserId.ToString()));
        identity.AddClaim(new Claim("op2:client", token.ClientId));

        // Always written, "all" included: RequestConnectionLimit reads a missing claim as
        // Nothing, so an absent limit can only ever fail closed (OP2-323).
        identity.AddClaim(new Claim(LimitClaim, token.Limit().ToClaim()));

        ctx.User = new ClaimsPrincipal(identity);
        await next(ctx);
    }

    private async Task ChallengeAsync(HttpContext ctx, string error)
    {
        // Path-aware, per RFC 9728 §3.1. The generic document claims a resource of the
        // bare origin, which is not the resource being protected here — a client that
        // checks the document it was sent to against the endpoint that sent it is right
        // to object. Pointing at the /mcp document makes the two agree.
        var meta = $"{publicBaseUrl.TrimEnd('/')}/.well-known/oauth-protected-resource/mcp";

        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        ctx.Response.Headers.WWWAuthenticate =
            $"Bearer error=\"{error}\", resource_metadata=\"{meta}\"";

        await ctx.Response.WriteAsJsonAsync(new { error, resource_metadata = meta });
    }
}
