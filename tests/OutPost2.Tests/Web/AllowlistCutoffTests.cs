using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OutPost2.Infrastructure.Auth;
using OutPost2.Infrastructure.Data;

namespace OutPost2.Tests.Web;

/// <summary>
/// Taking a GitHub account off the allowlist has to cut it off (OP2-326).
/// <para>
/// It did not: the allowlist was asked only at sign-in, so the session cookie (sliding,
/// seven days at a time), the Claude app's bearer and its refresh token all kept working
/// for an account that had been removed.
/// </para>
/// <para>
/// Measured the way it happens. The allowlist is configuration, so removing someone is a
/// change to it and a restart. One database, two hosts: "before" allows both synthetic
/// accounts, and every credential is issued there through the real paths — GitHub sign-in
/// (only GitHub's wire is faked), the consent form, the token endpoint and a preview link.
/// Then "before" is stopped and "after" starts on the same database with one account
/// taken off the list. The tests present those credentials to "after".
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class AllowlistCutoffTests : IClassFixture<AllowlistCutoffTests.Lab>
{
    private const string Admin =
        "Host=localhost;Port=5435;Database=postgres;Username=outpost2;Password=outpost2-dev";

    private const long KeptId = 990_000_326;
    private const long RemovedId = 990_000_327;
    private const string Redirect = "https://claude.ai/api/mcp/auth_callback";

    private static readonly string BothAllowed = $"{KeptId},{RemovedId}";
    private static readonly string OnlyKept = KeptId.ToString();

    // ── hosts ────────────────────────────────────────────────────────────────────

    /// <summary>GitHub's token and user endpoints. The code names which account comes back.</summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;

            if (path.EndsWith("/access_token", StringComparison.Ordinal))
            {
                var code = HttpUtility.ParseQueryString(await req.Content!.ReadAsStringAsync(ct))["code"];
                return Json(new { access_token = "synthetic-" + code, token_type = "bearer", scope = "" });
            }

            if (path == "/user")
            {
                var removed = req.Headers.Authorization?.Parameter == "synthetic-removed";
                var id = removed ? RemovedId : KeptId;
                return Json(new
                {
                    id,
                    login = removed ? "synthetic-removed" : "synthetic-kept",
                    avatar_url = "https://avatars.example.test/u/" + id,
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(object o) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json"),
        };
    }

    /// <summary>The app, on a database it does not own, with the allowlist it is given.</summary>
    private sealed class Host(string dbName, string allowlist) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Postgres", Admin.Replace("Database=postgres", $"Database={dbName}"));
            builder.UseSetting("OutPost2:Vault:Address", "http://localhost:8200");
            builder.UseSetting("OutPost2:Vault:AuthMethod", "Token");
            builder.UseSetting("OutPost2:Vault:Token", "op2-dev-root");
            builder.UseSetting("OutPost2:Storage:ServiceUrl", "http://localhost:3900");
            builder.UseSetting("OutPost2:Storage:AccessKey", "GK" + new string('0', 22) + "d2");
            builder.UseSetting("OutPost2:Storage:SecretKey", new string('0', 62) + "d2");
            builder.UseSetting("OutPost2:PublicBaseUrl", "https://localhost");
            builder.UseSetting("OutPost2:GitHub:ClientId", "test-client");
            builder.UseSetting("OutPost2:GitHub:ClientSecret", "test-secret");
            builder.UseSetting("OutPost2:GitHub:AllowedUserIds", allowlist);
            builder.UseSetting("OutPost2:Entra:ClientId", "00000000-0000-0000-0000-000000000001");
            builder.UseSetting("OutPost2:Entra:ClientSecret", "test-secret");
            builder.UseSetting("OutPost2:Entra:RedirectUri", "https://localhost/signin-microsoft");

            builder.ConfigureServices(services =>
            {
                services.Configure<GitHubAuthenticationOptions>(
                    GitHubAuthenticationDefaults.AuthenticationScheme,
                    o => o.BackchannelHttpHandler = new FakeGitHub());

                foreach (var d in services.Where(s => s.ServiceType == typeof(IHostedService)).ToList())
                    services.Remove(d);
            });

            builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning));
        }
    }

    /// <summary>Everything one account was given while it was still allowed.</summary>
    public sealed record Issued(
        Jar Session, string ClientId, string Access, string Refresh,
        string UnredeemedCode, string UnredeemedVerifier,
        string PreviewToken, Jar PreviewSession);

    /// <summary>
    /// Issues both accounts' credentials on "before", stops it, and starts "after".
    /// <para>
    /// No Postgres or no app boot is a reason to skip. Anything that goes wrong while
    /// issuing is a failure, and is thrown: a credential that never worked would make
    /// every "it stopped working" below pass for the wrong reason.
    /// </para>
    /// </summary>
    public sealed class Lab : IAsyncLifetime
    {
        public string DbName { get; } = "op2_cutoff_" + Guid.NewGuid().ToString("n")[..12];
        public string Why { get; private set; } = "";
        public bool Ready => After is not null;

        public Issued Kept { get; private set; } = null!;
        public Issued Removed { get; private set; } = null!;

        /// <summary>The host after the restart: <see cref="RemovedId"/> is off the list.</summary>
        public WebApplicationFactory<Program>? After { get; private set; }

        private bool _created;

        public async Task InitializeAsync()
        {
            try
            {
                await using var admin = AdminDb();
                await admin.Database.ExecuteSqlRawAsync($"CREATE DATABASE {DbName}");
                _created = true;
            }
            catch (Exception ex) { Why = $"Postgres unavailable: {ex.Message}"; return; }

            var before = new Host(DbName, BothAllowed);
            try { _ = before.Services; }
            catch (Exception ex)
            {
                Why = $"The app did not boot: {ex.GetBaseException().Message}";
                await before.DisposeAsync();
                return;
            }

            try
            {
                Kept = await IssueAsync(before, "kept");
                Removed = await IssueAsync(before, "removed");
            }
            finally { await before.DisposeAsync(); }

            // The restart, with the account taken off the list.
            After = Start(OnlyKept);
        }

        /// <summary>Another host on the same database, booted and ready.</summary>
        public WebApplicationFactory<Program> Start(string allowlist)
        {
            var host = new Host(DbName, allowlist);
            _ = host.Services;
            return host;
        }

        public async Task DisposeAsync()
        {
            if (After is not null) await After.DisposeAsync();
            if (!_created) return;
            try
            {
                await using var admin = AdminDb();
                await admin.Database.ExecuteSqlRawAsync($"DROP DATABASE IF EXISTS {DbName} WITH (FORCE)");
            }
            catch { /* best effort */ }
        }

        private static OutPostDbContext AdminDb() =>
            new(new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Admin).Options);

        /// <summary>
        /// One account's whole set, each proven to work on <paramref name="host"/> before
        /// it is handed back.
        /// </summary>
        private static async Task<Issued> IssueAsync(WebApplicationFactory<Program> host, string who)
        {
            // Sign in through GitHub.
            var session = new Jar();
            using (var toGitHub = await SendAsync(host, HttpMethod.Get, "/signin/github?returnUrl=%2Fconnections", session))
            {
                var state = HttpUtility.ParseQueryString(toGitHub.Headers.Location!.Query)["state"]!;
                using var back = await SendAsync(host, HttpMethod.Get,
                    $"/signin-github?code={who}&state={Uri.EscapeDataString(state)}", session);
                Require(back.StatusCode == HttpStatusCode.Redirect && session.HasSession, $"{who}: sign-in issued no session");
            }
            using (var page = await SendAsync(host, HttpMethod.Get, "/connections", session))
                Require(page.StatusCode == HttpStatusCode.OK, $"{who}: the session did not open /connections");

            // A Claude app, consented and redeemed.
            var clientId = await RegisterAsync(host);
            var (code, verifier) = await ConsentAsync(host, session, clientId);
            var (access, refresh) = await RedeemAsync(host, clientId, code, verifier);
            using (var call = await McpAsync(host, access))
                Require(call.StatusCode == HttpStatusCode.OK, $"{who}: the bearer did not open /mcp");

            // A second consent, left unredeemed: a code minted before the removal.
            var (unredeemed, unredeemedVerifier) = await ConsentAsync(host, session, clientId);

            // A preview link, and the session it mints.
            Guid userId;
            await using (var scope = host.Services.CreateAsyncScope())
                userId = await scope.ServiceProvider.GetRequiredService<OutPostDbContext>().Users
                    .Where(u => u.GitHubLogin == "synthetic-" + who).Select(u => u.Id).SingleAsync();

            string previewToken;
            await using (var scope = host.Services.CreateAsyncScope())
                (_, previewToken) = await scope.ServiceProvider.GetRequiredService<IPreviewLinkService>()
                    .MintAsync(userId, "synthetic preview", TimeSpan.FromHours(1));

            var preview = new Jar();
            using (var redeem = await SendAsync(host, HttpMethod.Get,
                       $"/preview?t={Uri.EscapeDataString(previewToken)}&to=%2Fconnections", preview))
                Require(preview.HasSession, $"{who}: the preview link minted no session");
            using (var page = await SendAsync(host, HttpMethod.Get, "/connections", preview))
                Require(page.StatusCode == HttpStatusCode.OK, $"{who}: the preview session did not open /connections");

            return new Issued(session, clientId, access, refresh, unredeemed, unredeemedVerifier, previewToken, preview);
        }

        private static void Require(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException("Setup on the 'before' host failed — " + what);
        }
    }

    private readonly Lab _lab;

    public AllowlistCutoffTests(Lab lab) => _lab = lab;

    private WebApplicationFactory<Program> After => _lab.After!;

    // ── plumbing ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Cookies by hand, so one account's set can be carried from one host to the next.
    /// The jar a test passes absorbs what the response sets and clears.
    /// </summary>
    public sealed class Jar
    {
        private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);

        public bool HasSession => _cookies.Keys.Any(k => k.StartsWith("op2.auth", StringComparison.Ordinal));

        public string Header => string.Join("; ", _cookies.Select(kv => $"{kv.Key}={kv.Value}"));

        public Jar Copy()
        {
            var copy = new Jar();
            foreach (var kv in _cookies) copy._cookies[kv.Key] = kv.Value;
            return copy;
        }

        public void Absorb(HttpResponseMessage resp)
        {
            if (!resp.Headers.TryGetValues("Set-Cookie", out var set)) return;
            foreach (var line in set)
            {
                var pair = line.Split(';', 2)[0];
                var eq = pair.IndexOf('=');
                var (name, value) = (pair[..eq], pair[(eq + 1)..]);
                if (value.Length == 0 || line.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase))
                    _cookies.Remove(name);
                else
                    _cookies[name] = value;
            }
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(
        WebApplicationFactory<Program> host, HttpMethod method, string path, Jar? jar = null,
        HttpContent? body = null, string? bearer = null)
    {
        using var http = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });

        using var req = new HttpRequestMessage(method, path) { Content = body };
        if (jar is not null && jar.Header.Length > 0) req.Headers.Add("Cookie", jar.Header);
        if (bearer is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            // What a streamable-HTTP client sends; without it a good token gets 406, not 200.
            req.Headers.Accept.ParseAdd("application/json, text/event-stream");
        }

        var resp = await http.SendAsync(req);
        jar?.Absorb(resp);
        return resp;
    }

    private static Task<HttpResponseMessage> McpAsync(WebApplicationFactory<Program> host, string access) =>
        SendAsync(host, HttpMethod.Post, "/mcp",
            body: new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"synthetic","version":"1"}}}""", Encoding.UTF8, "application/json"),
            bearer: access);

    private static Task<HttpResponseMessage> TokenAsync(
        WebApplicationFactory<Program> host, params KeyValuePair<string, string>[] form) =>
        SendAsync(host, HttpMethod.Post, "/oauth/token", body: new FormUrlEncodedContent(form));

    private static Task<HttpResponseMessage> RefreshAsync(WebApplicationFactory<Program> host, Issued who) =>
        TokenAsync(host,
            new("grant_type", "refresh_token"), new("refresh_token", who.Refresh), new("client_id", who.ClientId));

    private static async Task<string> RegisterAsync(WebApplicationFactory<Program> host)
    {
        using var reg = await SendAsync(host, HttpMethod.Post, "/oauth/register", body: JsonContent.Create(new
        {
            client_name = "Synthetic cutoff client",
            redirect_uris = new[] { Redirect },
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "none",
        }));
        Assert.Equal(HttpStatusCode.Created, reg.StatusCode);
        return JsonDocument.Parse(await reg.Content.ReadAsStringAsync()).RootElement.GetProperty("client_id").GetString()!;
    }

    private static readonly Regex TokenField =
        new("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"", RegexOptions.Compiled);

    private static string AuthorizeUrl(string clientId, string challenge) =>
        $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(clientId)}" +
        $"&redirect_uri={Uri.EscapeDataString(Redirect)}" +
        $"&code_challenge={challenge}&code_challenge_method=S256&state=synthetic-state" +
        $"&resource={Uri.EscapeDataString("https://localhost/mcp")}";

    /// <summary>The consent screen and its form, as a person goes through them. Returns the code.</summary>
    private static async Task<(string Code, string Verifier)> ConsentAsync(
        WebApplicationFactory<Program> host, Jar session, string clientId)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        using var authorize = await SendAsync(host, HttpMethod.Get, AuthorizeUrl(clientId, challenge), session);
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var consentUrl = authorize.Headers.Location!.OriginalString;
        Assert.StartsWith("/authorize?", consentUrl);

        using var consent = await SendAsync(host, HttpMethod.Get, consentUrl, session);
        Assert.Equal(HttpStatusCode.OK, consent.StatusCode);
        var af = TokenField.Match(await consent.Content.ReadAsStringAsync());
        Assert.True(af.Success, "the consent form has no antiforgery token");

        using var approve = await SendAsync(host, HttpMethod.Post, "/oauth/approve", session, new FormUrlEncodedContent(
        [
            new("client_id", clientId), new("redirect_uri", Redirect), new("code_challenge", challenge),
            new("state", "synthetic-state"), new("access", "all"),
            new("__RequestVerificationToken", af.Groups[1].Value),
        ]));
        Assert.Equal(HttpStatusCode.Redirect, approve.StatusCode);
        var back = approve.Headers.Location!.ToString();
        Assert.StartsWith(Redirect, back);
        return (HttpUtility.ParseQueryString(new Uri(back).Query)["code"]!, verifier);
    }

    private static async Task<(string Access, string Refresh)> RedeemAsync(
        WebApplicationFactory<Program> host, string clientId, string code, string verifier)
    {
        using var tok = await TokenAsync(host,
            new("grant_type", "authorization_code"), new("code", code), new("client_id", clientId),
            new("redirect_uri", Redirect), new("code_verifier", verifier));
        Assert.Equal(HttpStatusCode.OK, tok.StatusCode);
        var grant = JsonDocument.Parse(await tok.Content.ReadAsStringAsync()).RootElement;
        return (grant.GetProperty("access_token").GetString()!, grant.GetProperty("refresh_token").GetString()!);
    }

    /// <summary>Where a redirect goes, as a path and query on this host.</summary>
    private static string Location(HttpResponseMessage resp)
    {
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        var loc = resp.Headers.Location!;
        if (!loc.IsAbsoluteUri) return loc.OriginalString;
        Assert.Equal("localhost", loc.Host);
        return loc.PathAndQuery;
    }

    private static bool ClearsSession(HttpResponseMessage resp) =>
        resp.Headers.TryGetValues("Set-Cookie", out var set)
        && set.Any(v => v.StartsWith("op2.auth=;", StringComparison.Ordinal)
                        && v.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));

    private static async Task<string?> ErrorOf(HttpResponseMessage resp) =>
        JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ── the removed account ──────────────────────────────────────────────────────

    [SkippableFact]
    public async Task A_removed_accounts_session_is_signed_out_and_sent_to_sign_in()
    {
        Skip.IfNot(_lab.Ready, _lab.Why);
        var session = _lab.Removed.Session.Copy();

        // The next web request: treated as signed out, the cookie cleared, and the page's
        // own challenge sends it to sign in.
        using var page = await SendAsync(After, HttpMethod.Get, "/connections", session);
        Assert.StartsWith("/signin?", Location(page));
        Assert.True(ClearsSession(page), "the removed account's session cookie was not cleared");
        Assert.False(session.HasSession);

        // And the sign-in page renders rather than bouncing: no loop, even for a client that
        // ignores the clearing and presents the old cookie again.
        using var signIn = await SendAsync(After, HttpMethod.Get, Location(page), _lab.Removed.Session.Copy());
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
    }

    [SkippableFact]
    public async Task A_removed_accounts_bearer_token_gets_401()
    {
        Skip.IfNot(_lab.Ready, _lab.Why);

        using var call = await McpAsync(After, _lab.Removed.Access);
        Assert.Equal(HttpStatusCode.Unauthorized, call.StatusCode);
        Assert.Contains("invalid_token", call.Headers.WwwAuthenticate.ToString());
    }

    [SkippableFact]
    public async Task A_removed_accounts_refresh_is_invalid_grant_and_consumes_nothing()
    {
        Skip.IfNot(_lab.Ready, _lab.Why);

        using var refresh = await RefreshAsync(After, _lab.Removed);
        Assert.Equal(HttpStatusCode.BadRequest, refresh.StatusCode);
        Assert.Equal("invalid_grant", await ErrorOf(refresh));

        // Refused before redemption, so nothing was rotated, issued or revoked: no new
        // token, and the presented one is exactly as it was (see UserAccess on why the
        // refusal does not revoke).
        await using var scope = After.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OutPostDbContext>();
        var hash = OAuthService.HashPublic(_lab.Removed.Refresh);
        var row = await db.OAuthTokens.AsNoTracking().SingleAsync(t => t.RefreshTokenHash == hash);
        Assert.Null(row.RevokedAt);
        Assert.Equal(1, await db.OAuthTokens.CountAsync(t => t.UserId == row.UserId));
    }

    [SkippableFact]
    public async Task A_removed_account_cannot_authorize_or_redeem_a_code()
    {
        Skip.IfNot(_lab.Ready, _lab.Why);

        // A new authorization: sent to sign in, not to the consent screen.
        using var authorize = await SendAsync(After, HttpMethod.Get,
            AuthorizeUrl(_lab.Removed.ClientId, "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"),
            _lab.Removed.Session.Copy());
        Assert.StartsWith("/signin?", Location(authorize));
        Assert.True(ClearsSession(authorize));

        // The consent post itself mints no code.
        using var approve = await SendAsync(After, HttpMethod.Post, "/oauth/approve", _lab.Removed.Session.Copy(),
            new FormUrlEncodedContent(
            [
                new("client_id", _lab.Removed.ClientId), new("redirect_uri", Redirect),
                new("code_challenge", "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"), new("access", "all"),
            ]));
        Assert.DoesNotContain("code=", approve.Headers.Location?.ToString() ?? "");

        // And a code minted while still allowed cannot be redeemed now.
        using var redeem = await TokenAsync(After,
            new("grant_type", "authorization_code"), new("code", _lab.Removed.UnredeemedCode),
            new("client_id", _lab.Removed.ClientId), new("redirect_uri", Redirect),
            new("code_verifier", _lab.Removed.UnredeemedVerifier));
        Assert.Equal(HttpStatusCode.BadRequest, redeem.StatusCode);
        Assert.Equal("invalid_grant", await ErrorOf(redeem));
    }

    [SkippableFact]
    public async Task A_removed_accounts_preview_session_and_link_stop_working()
    {
        Skip.IfNot(_lab.Ready, _lab.Why);

        // The session the link minted while the owner was allowed.
        var preview = _lab.Removed.PreviewSession.Copy();
        using var page = await SendAsync(After, HttpMethod.Get, "/connections", preview);
        Assert.StartsWith("/signin?", Location(page));
        Assert.True(ClearsSession(page), "the preview session cookie was not cleared");

        // And the link itself no longer mints one.
        var fresh = new Jar();
        using var redeem = await SendAsync(After, HttpMethod.Get,
            $"/preview?t={Uri.EscapeDataString(_lab.Removed.PreviewToken)}&to=%2Fconnections", fresh);
        Assert.Equal("/denied?reason=preview", Location(redeem));
        Assert.False(fresh.HasSession);
    }

    // ── the account still on the list ────────────────────────────────────────────

    [SkippableFact]
    public async Task An_account_still_on_the_allowlist_keeps_every_credential()
    {
        Skip.IfNot(_lab.Ready, _lab.Why);
        var kept = _lab.Kept;

        for (var i = 0; i < 2; i++)
        {
            using var page = await SendAsync(After, HttpMethod.Get, "/connections", kept.Session.Copy());
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.False(ClearsSession(page));
        }

        using (var preview = await SendAsync(After, HttpMethod.Get, "/connections", kept.PreviewSession.Copy()))
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);

        using (var call = await McpAsync(After, kept.Access))
            Assert.Equal(HttpStatusCode.OK, call.StatusCode);

        // A consent, start to finish, on the host that removed someone else.
        var (code, verifier) = await ConsentAsync(After, kept.Session.Copy(), kept.ClientId);
        var (access, _) = await RedeemAsync(After, kept.ClientId, code, verifier);
        using (var call = await McpAsync(After, access))
            Assert.Equal(HttpStatusCode.OK, call.StatusCode);

        // Last, because it spends the refresh token.
        using var refresh = await RefreshAsync(After, kept);
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        var renewed = JsonDocument.Parse(await refresh.Content.ReadAsStringAsync())
            .RootElement.GetProperty("access_token").GetString()!;
        using (var call = await McpAsync(After, renewed))
            Assert.Equal(HttpStatusCode.OK, call.StatusCode);
    }

    [SkippableFact]
    public async Task Putting_the_account_back_restores_its_app_without_a_new_consent()
    {
        Skip.IfNot(_lab.Ready, _lab.Why);

        // The consequence of refusing without revoking, held on purpose: a list emptied by
        // a bad deploy is fixed by fixing the list, not by every user reconnecting.
        await using var readded = _lab.Start(BothAllowed);
        using var call = await McpAsync(readded, _lab.Removed.Access);
        Assert.Equal(HttpStatusCode.OK, call.StatusCode);
    }
}
