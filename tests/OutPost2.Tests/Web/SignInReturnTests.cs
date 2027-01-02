using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OutPost2.Infrastructure.Auth;
using OutPost2.Infrastructure.Data;
using OutPost2.Infrastructure.Users;

namespace OutPost2.Tests.Web;

/// <summary>
/// Signing in from an MCP client's consent flow has to come back to that flow (OP2-343).
/// <para>
/// It did not: <c>/oauth/authorize</c> sent the visitor to <c>/signin?ReturnUrl=…</c>
/// correctly, but the sign-in page's button dropped the address and <c>/signin/github</c>
/// always asked to return to <c>/</c>. The user landed on the home page, and the client
/// waited for a code that was never coming.
/// </para>
/// <para>
/// Unlike the other web tests this runs REAL sign-in: the cookie scheme and the GitHub
/// handler are the app's own, and only GitHub's side of the wire is faked. The bug lived
/// in the hand-offs between them, which a stub identity skips entirely.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class SignInReturnTests : IClassFixture<SignInReturnTests.Factory>
{
    private const string Admin =
        "Host=localhost;Port=5435;Database=postgres;Username=outpost2;Password=outpost2-dev";

    private const long AllowedId = 990_000_343;
    private const long RefusedId = 990_000_344;
    private const string Redirect = "https://claude.ai/api/mcp/auth_callback";

    /// <summary>
    /// GitHub's token and user endpoints. The authorization code names which synthetic
    /// account comes back, so one handler can play both an allowed and a refused user.
    /// </summary>
    public sealed class FakeGitHub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;

            if (path.EndsWith("/access_token", StringComparison.Ordinal))
            {
                var body = req.Content!.ReadAsStringAsync(ct).GetAwaiter().GetResult();
                var code = HttpUtility.ParseQueryString(body)["code"];
                return Task.FromResult(Json(new { access_token = "synthetic-" + code, token_type = "bearer", scope = "" }));
            }

            if (path == "/user")
            {
                var token = req.Headers.Authorization?.Parameter ?? "";
                var id = token == "synthetic-refused" ? RefusedId : AllowedId;
                return Task.FromResult(Json(new
                {
                    id,
                    login = id == AllowedId ? "synthetic-allowed" : "synthetic-refused",
                    avatar_url = "https://avatars.example.test/u/" + id,
                }));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json(object o) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json"),
        };
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        public string DbName { get; } = "op2_signin_" + Guid.NewGuid().ToString("n")[..12];
        public bool Available { get; private set; }
        public string Why { get; private set; } = "";

        private readonly Lock _bootGate = new();
        private bool _bootTried;
        private bool _booted;

        /// <summary>Postgres was there AND the app booted against it.</summary>
        public bool Ready => Available && _booted;

        /// <summary>
        /// Builds the host once, which is what runs ConfigureWebHost and finds out whether
        /// the dev stack is there. Booting throws without it — migrations, Vault, Garage —
        /// and a throw from the test constructor FAILS every test in the class rather than
        /// skipping it, so it is caught here and reported as the reason to skip.
        /// </summary>
        public void Boot()
        {
            lock (_bootGate)
            {
                if (_bootTried) return;
                _bootTried = true;
                try
                {
                    _ = Services;
                    _booted = true;
                }
                catch (Exception ex)
                {
                    if (Why.Length == 0) Why = $"The app did not boot: {ex.GetBaseException().Message}";
                }
            }
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            try
            {
                using var admin = new OutPostDbContext(
                    new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Admin).Options);
                admin.Database.ExecuteSqlRaw($"CREATE DATABASE {DbName}");
                Available = true;
            }
            catch (Exception ex) { Why = $"Postgres unavailable: {ex.Message}"; }

            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Postgres",
                Admin.Replace("Database=postgres", $"Database={DbName}"));
            builder.UseSetting("OutPost2:Vault:Address", "http://localhost:8200");
            builder.UseSetting("OutPost2:Vault:AuthMethod", "Token");
            builder.UseSetting("OutPost2:Vault:Token", "op2-dev-root");
            builder.UseSetting("OutPost2:Storage:ServiceUrl", "http://localhost:3900");
            builder.UseSetting("OutPost2:Storage:AccessKey", "GK" + new string('0', 22) + "d2");
            builder.UseSetting("OutPost2:Storage:SecretKey", new string('0', 62) + "d2");
            builder.UseSetting("OutPost2:PublicBaseUrl", "https://localhost");
            builder.UseSetting("OutPost2:GitHub:ClientId", "test-client");
            builder.UseSetting("OutPost2:GitHub:ClientSecret", "test-secret");
            builder.UseSetting("OutPost2:GitHub:AllowedUserIds", AllowedId.ToString());
            builder.UseSetting("OutPost2:Entra:ClientId", "00000000-0000-0000-0000-000000000001");
            builder.UseSetting("OutPost2:Entra:ClientSecret", "test-secret");
            builder.UseSetting("OutPost2:Entra:RedirectUri", "https://localhost/signin-microsoft");

            builder.ConfigureServices(services =>
            {
                // Only GitHub's wire. The handler, its state protection, the correlation
                // cookie and the allowlist event are all the app's own.
                services.Configure<GitHubAuthenticationOptions>(
                    GitHubAuthenticationDefaults.AuthenticationScheme,
                    o => o.BackchannelHttpHandler = new FakeGitHub());

                foreach (var d in services.Where(s => s.ServiceType == typeof(IHostedService)).ToList())
                    services.Remove(d);
            });

            builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning));
        }

        protected override void Dispose(bool disposing)
        {
            try { base.Dispose(disposing); }
            catch when (!_booted) { /* a host that never started has nothing to stop */ }

            if (!Available) return;
            try
            {
                using var admin = new OutPostDbContext(
                    new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Admin).Options);
                admin.Database.ExecuteSqlRaw($"DROP DATABASE IF EXISTS {DbName} WITH (FORCE)");
            }
            catch { /* best effort */ }
        }
    }

    private readonly Factory _factory;

    public SignInReturnTests(Factory factory)
    {
        _factory = factory;

        // Before any Skip check: Available is only known once the host has been built.
        factory.Boot();
    }

    /// <summary>
    /// A browser of its own: a cookie jar, https (the session and correlation cookies are
    /// Secure, so a jar on http would silently drop them), and redirects followed by hand
    /// so each hop can be inspected.
    /// </summary>
    private HttpClient Browser() => _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = true,
        BaseAddress = new Uri("https://localhost"),
    });

    private static readonly Regex GitHubButton =
        new("class=\"op-btn op-btn--gh\" href=\"([^\"]+)\"", RegexOptions.Compiled);

    private static readonly Regex SignOutForm = new(
        "<form method=\"post\" action=\"/signout\">\\s*<input name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"",
        RegexOptions.Compiled);

    private static readonly Regex RetryButton =
        new("href=\"(/signin/github[^\"]*)\"", RegexOptions.Compiled);

    /// <summary>The Location of a redirect as a path and query on this host.</summary>
    private static string Local(HttpResponseMessage resp)
    {
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        var loc = resp.Headers.Location!;
        if (!loc.IsAbsoluteUri) return loc.OriginalString;
        Assert.Equal("localhost", loc.Host);
        return loc.PathAndQuery;
    }

    /// <summary>
    /// Follows a /signin/github redirect out to GitHub and reads back the properties the
    /// app sealed into <c>state</c> — what the callback will act on.
    /// </summary>
    private AuthenticationProperties SealedState(HttpResponseMessage toGitHub, out string state)
    {
        Assert.Equal(HttpStatusCode.Redirect, toGitHub.StatusCode);
        var loc = toGitHub.Headers.Location!;
        Assert.Equal("github.com", loc.Host);

        state = HttpUtility.ParseQueryString(loc.Query)["state"]!;
        Assert.False(string.IsNullOrEmpty(state));

        var opts = _factory.Services.GetRequiredService<IOptionsMonitor<GitHubAuthenticationOptions>>()
            .Get(GitHubAuthenticationDefaults.AuthenticationScheme);
        return opts.StateDataFormat.Unprotect(state)!;
    }

    private static async Task<string> RegisterAsync(HttpClient http)
    {
        using var reg = await http.PostAsJsonAsync("/oauth/register", new
        {
            client_name = "Synthetic sign-in client",
            redirect_uris = new[] { Redirect },
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "none",
        });
        Assert.Equal(HttpStatusCode.Created, reg.StatusCode);
        return JsonDocument.Parse(await reg.Content.ReadAsStringAsync())
            .RootElement.GetProperty("client_id").GetString()!;
    }

    private static string AuthorizeUrl(string clientId) =>
        $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(clientId)}" +
        $"&redirect_uri={Uri.EscapeDataString(Redirect)}" +
        "&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256" +
        "&state=synthetic-state" +
        $"&resource={Uri.EscapeDataString("https://localhost/mcp")}";

    // ── the bug ─────────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task Signing_in_from_the_consent_flow_returns_to_the_consent_screen()
    {
        Skip.IfNot(_factory.Ready, _factory.Why);
        using var browser = Browser();

        var clientId = await RegisterAsync(browser);
        var authorize = AuthorizeUrl(clientId);

        // 1. Signed out, the client opens the authorize URL and is sent to sign in, with
        //    the whole authorize URL as the place to come back to.
        using var r1 = await browser.GetAsync(authorize);
        var signIn = Local(r1);
        Assert.StartsWith("/signin?", signIn);
        Assert.Equal(authorize, HttpUtility.ParseQueryString(new Uri("https://localhost" + signIn).Query)["ReturnUrl"]);

        // 2. The sign-in page's button carries it on. This is the hop that dropped it.
        using var r2 = await browser.GetAsync(signIn);
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        var m = GitHubButton.Match(await r2.Content.ReadAsStringAsync());
        Assert.True(m.Success, "the sign-in page has no GitHub button");
        var button = WebUtility.HtmlDecode(m.Groups[1].Value);
        Assert.StartsWith("/signin/github?returnUrl=", button);

        // 3. The GitHub challenge seals it into state. This is the hop that replaced it
        //    with "/".
        using var r3 = await browser.GetAsync(button);
        var sealedProps = SealedState(r3, out var state);
        Assert.Equal(authorize, sealedProps.RedirectUri);

        // 4. GitHub sends the browser back. The real handler redeems the code, reads the
        //    user, runs the allowlist, issues the session cookie and redirects to what
        //    state said.
        using var r4 = await browser.GetAsync($"/signin-github?code=allowed&state={Uri.EscapeDataString(state)}");
        Assert.Equal(authorize, Local(r4));

        // 5. Now signed in, the authorize URL proceeds to consent with the same request.
        using var r5 = await browser.GetAsync(authorize);
        var consent = Local(r5);
        Assert.StartsWith("/authorize?", consent);

        var q = HttpUtility.ParseQueryString(new Uri("https://localhost" + consent).Query);
        Assert.Equal(clientId, q["client_id"]);
        Assert.Equal(Redirect, q["redirect_uri"]);
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", q["code_challenge"]);
        Assert.Equal("synthetic-state", q["state"]);

        // 6. And the consent screen renders for that client, signed in as that user.
        using var r6 = await browser.GetAsync(consent);
        Assert.Equal(HttpStatusCode.OK, r6.StatusCode);
        var html = await r6.Content.ReadAsStringAsync();
        Assert.Contains("Synthetic sign-in client", html);
        Assert.Contains("synthetic-allowed", html);
    }

    [SkippableFact]
    public async Task A_refused_account_is_still_denied_and_its_retry_keeps_the_way_back()
    {
        Skip.IfNot(_factory.Ready, _factory.Why);
        using var browser = Browser();

        var clientId = await RegisterAsync(browser);
        var authorize = AuthorizeUrl(clientId);

        using var toGitHub = await browser.GetAsync("/signin/github?returnUrl=" + Uri.EscapeDataString(authorize));
        SealedState(toGitHub, out var state);

        // The allowlist must win. It did not, before this test existed: ctx.Fail() in
        // OnCreatingTicket is ignored by OAuthHandler, so a refused account came back
        // here signed in, minus the op2:uid every page needs.
        using var back = await browser.GetAsync($"/signin-github?code=refused&state={Uri.EscapeDataString(state)}");
        var denied = Local(back);
        Assert.StartsWith("/denied?", denied);
        var dq = HttpUtility.ParseQueryString(new Uri("https://localhost" + denied).Query);
        Assert.Equal("synthetic-refused", dq["login"]);
        Assert.Equal(authorize, dq["returnUrl"]);

        // No session was issued, and no product user was created for the account.
        Assert.DoesNotContain(back.Headers.TryGetValues("Set-Cookie", out var set) ? set : [],
            v => v.StartsWith("op2.auth=", StringComparison.Ordinal));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OutPostDbContext>();
            Assert.False(await db.Users.AnyAsync(u => u.GitHubUserId == RefusedId));
        }

        // Still signed out: the authorize URL sends to sign-in again, not to consent.
        using var again = await browser.GetAsync(authorize);
        Assert.StartsWith("/signin?", Local(again));

        // "Sign in with a different account" goes back to the same consent flow.
        using var page = await browser.GetAsync(denied);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var m = RetryButton.Match(await page.Content.ReadAsStringAsync());
        Assert.True(m.Success, "the denied page has no retry link");
        var retry = WebUtility.HtmlDecode(m.Groups[1].Value);
        Assert.Contains("prompt=select_account", retry);

        using var retried = await browser.GetAsync(retry);
        Assert.Equal(authorize, SealedState(retried, out _).RedirectUri);
    }

    [SkippableFact]
    public async Task A_page_that_requires_sign_in_challenges_with_its_own_address()
    {
        Skip.IfNot(_factory.Ready, _factory.Why);
        using var browser = Browser();

        // The other way into sign-in: an [Authorize] page. It goes to /signin, NOT straight
        // to GitHub (OP2-354): the cookie scheme is the default challenge, and it fills in
        // the current address as ReturnUrl itself.
        const string page = "/connections?tab=synthetic";
        using var resp = await browser.GetAsync(page);
        var signIn = Local(resp);
        Assert.StartsWith("/signin?", signIn);
        Assert.Equal(page, HttpUtility.ParseQueryString(new Uri("https://localhost" + signIn).Query)["ReturnUrl"]);

        // ...and the button carries it into the GitHub state, as for the consent flow.
        using var form = await browser.GetAsync(signIn);
        var button = WebUtility.HtmlDecode(GitHubButton.Match(await form.Content.ReadAsStringAsync()).Groups[1].Value);
        using var toGitHub = await browser.GetAsync(button);
        Assert.Equal(page, SealedState(toGitHub, out _).RedirectUri);
    }

    [SkippableFact]
    public async Task Signing_out_stays_signed_out()
    {
        Skip.IfNot(_factory.Ready, _factory.Why);
        using var browser = Browser();

        // Signed in through GitHub, the real way.
        using (var toGitHub = await browser.GetAsync("/signin/github?returnUrl=%2Fconnections"))
        {
            SealedState(toGitHub, out var state);
            using var back = await browser.GetAsync($"/signin-github?code=allowed&state={Uri.EscapeDataString(state)}");
            Assert.Equal("/connections", Local(back));
        }
        string token;
        using (var page = await browser.GetAsync("/"))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);

            // The sign-out button's own form, token included, as the browser posts it.
            // A bare POST is refused now (OP2-328): sign-out is a state change too.
            var signOutForm = SignOutForm.Match(await page.Content.ReadAsStringAsync());
            Assert.True(signOutForm.Success, "the home page has no sign-out form carrying a token");
            token = WebUtility.HtmlDecode(signOutForm.Groups[1].Value);
        }

        // Sign out lands on the anonymous sign-in page and clears the cookie.
        using var signOut = await browser.PostAsync("/signout", new FormUrlEncodedContent(
            [new KeyValuePair<string, string>("__RequestVerificationToken", token)]));
        Assert.Equal("/signin?signedOut=1", Local(signOut));
        Assert.True(ClearsSession(signOut), "sign-out did not clear the session cookie");

        using var landing = await browser.GetAsync("/signin?signedOut=1");
        Assert.Equal(HttpStatusCode.OK, landing.StatusCode);
        Assert.Contains("data-signed-out", await landing.Content.ReadAsStringAsync());

        // The bug: "/" challenged GitHub directly, which with a live GitHub session bounced
        // straight back and signed the user in again. Now it asks, on our own page.
        using var home = await browser.GetAsync("/");
        var where = Local(home);
        Assert.StartsWith("/signin?", where);
        Assert.Equal("/", HttpUtility.ParseQueryString(new Uri("https://localhost" + where).Query)["ReturnUrl"]);
    }

    [SkippableFact]
    public async Task The_signed_out_note_is_not_shown_to_a_signed_in_user()
    {
        Skip.IfNot(_factory.Ready, _factory.Why);
        var uid = await AllowedUserAsync();
        var good = SealedSession(
            new Claim(ClaimTypes.NameIdentifier, AllowedId.ToString()),
            new Claim(ClaimTypes.Name, "synthetic-allowed"),
            new Claim("op2:uid", uid.ToString()));

        using var page = await WithCookieAsync("/signin?signedOut=1", good);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.DoesNotContain("data-signed-out", await page.Content.ReadAsStringAsync());
    }

    // ── open redirects ──────────────────────────────────────────────────────────

    /// <summary>Raw query-string values, exactly as an attacker would write the link.</summary>
    public static TheoryData<string> Foreign => new()
    {
        "https%3A%2F%2Fevil.example",
        "https://evil.example",
        "%2F%2Fevil.example",
        "//evil.example",
        "/%5Cevil.example",          // decodes to /\evil.example
        "%2F%5Cevil.example",
        "/%09/evil.example",         // a tab, which a browser strips: //evil.example
        "/%0A/evil.example",
        "javascript%3Aalert(1)",
        "javascript:alert(1)",
        "~%2Fconnections",
        "evil.example",
        "",
    };

    [SkippableTheory]
    [MemberData(nameof(Foreign))]
    public async Task A_foreign_return_address_lands_on_home(string raw)
    {
        Skip.IfNot(_factory.Ready, _factory.Why);
        using var browser = Browser();

        // Straight at the endpoint, skipping the page: the endpoint is what must refuse.
        using var toGitHub = await browser.GetAsync("/signin/github?returnUrl=" + raw);
        Assert.Equal("/", SealedState(toGitHub, out var state).RedirectUri);

        // And the whole way round, to where the browser actually ends up.
        using var back = await browser.GetAsync($"/signin-github?code=allowed&state={Uri.EscapeDataString(state)}");
        Assert.Equal("/", Local(back));
    }

    [SkippableTheory]
    [MemberData(nameof(Foreign))]
    public async Task The_sign_in_and_denied_pages_never_link_a_foreign_address(string raw)
    {
        Skip.IfNot(_factory.Ready, _factory.Why);
        using var browser = Browser();

        using var signIn = await browser.GetAsync("/signin?ReturnUrl=" + raw);
        var m = GitHubButton.Match(await signIn.Content.ReadAsStringAsync());
        Assert.Equal("/signin/github", WebUtility.HtmlDecode(m.Groups[1].Value));

        using var denied = await browser.GetAsync("/denied?login=synthetic-refused&returnUrl=" + raw);
        var r = RetryButton.Match(await denied.Content.ReadAsStringAsync());
        Assert.Equal("/signin/github?prompt=select_account", WebUtility.HtmlDecode(r.Groups[1].Value));
    }

    // ── sessions issued before the allowlist was enforced (OP2-348) ─────────────

    /// <summary>
    /// A session cookie sealed exactly as the app seals one, carrying whatever claims the
    /// test says — so the shape of a cookie minted while refusals were ignored can be
    /// reproduced without the bug that minted it.
    /// </summary>
    private string SealedSession(params Claim[] claims)
    {
        var opts = _factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);

        var now = DateTimeOffset.UtcNow;
        var ticket = new AuthenticationTicket(
            new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)),
            new AuthenticationProperties { IssuedUtc = now, ExpiresUtc = now.AddDays(7) },
            CookieAuthenticationDefaults.AuthenticationScheme);

        return "op2.auth=" + opts.TicketDataFormat.Protect(ticket);
    }

    /// <summary>A request presenting <paramref name="cookie"/> and nothing else.</summary>
    private async Task<HttpResponseMessage> WithCookieAsync(string path, string cookie)
    {
        using var http = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("Cookie", cookie);
        return await http.SendAsync(req);
    }

    private static bool ClearsSession(HttpResponseMessage resp) =>
        resp.Headers.TryGetValues("Set-Cookie", out var set)
        && set.Any(v => v.StartsWith("op2.auth=;", StringComparison.Ordinal)
                        && v.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));

    private async Task<Guid> AllowedUserAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var user = await scope.ServiceProvider.GetRequiredService<IUserStore>()
            .UpsertOnSignInAsync(AllowedId, "synthetic-allowed", null);
        return user.Id;
    }

    [SkippableFact]
    public async Task A_session_issued_to_a_refused_account_is_signed_out()
    {
        Skip.IfNot(_factory.Ready, _factory.Why);
        using var browser = Browser();
        var authorize = AuthorizeUrl(await RegisterAsync(browser));

        // What a refused account was given before OP2-348: GitHub's claims, no op2:uid.
        var stale = SealedSession(
            new Claim(ClaimTypes.NameIdentifier, RefusedId.ToString()),
            new Claim(ClaimTypes.Name, "synthetic-refused"));

        // Treated as signed out: the consent flow sends it to sign in, not to consent...
        using var flow = await WithCookieAsync(authorize, stale);
        Assert.StartsWith("/signin?", Local(flow));
        Assert.True(ClearsSession(flow), "the stale session cookie was not cleared");

        // ...and a signed-in page challenges it instead of 500ing on the missing claim.
        using var page = await WithCookieAsync("/connections", stale);
        Assert.StartsWith("/signin?", Local(page));
        Assert.True(ClearsSession(page), "the stale session cookie was not cleared");
    }

    [SkippableFact]
    public async Task A_session_with_a_product_user_is_untouched()
    {
        Skip.IfNot(_factory.Ready, _factory.Why);

        // The control for the test above: the same sealing, plus op2:uid. Without it, a
        // forgery the app could not read would "prove" rejection just as well.
        var uid = await AllowedUserAsync();
        var good = SealedSession(
            new Claim(ClaimTypes.NameIdentifier, AllowedId.ToString()),
            new Claim(ClaimTypes.Name, "synthetic-allowed"),
            new Claim("op2:uid", uid.ToString()));

        using var page = await WithCookieAsync("/connections", good);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.False(ClearsSession(page));
    }

    [SkippableFact]
    public async Task A_real_sign_in_and_a_preview_session_both_keep_working()
    {
        Skip.IfNot(_factory.Ready, _factory.Why);

        // Through GitHub, the way every real session is made.
        using (var browser = Browser())
        {
            using var toGitHub = await browser.GetAsync("/signin/github?returnUrl=%2Fconnections");
            SealedState(toGitHub, out var state);
            using var back = await browser.GetAsync($"/signin-github?code=allowed&state={Uri.EscapeDataString(state)}");
            Assert.Equal("/connections", Local(back));

            for (var i = 0; i < 2; i++)
            {
                using var page = await browser.GetAsync("/connections");
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                Assert.False(ClearsSession(page));
            }
        }

        // Through a preview link, the only other place a session cookie is issued.
        var uid = await AllowedUserAsync();
        string token;
        using (var scope = _factory.Services.CreateScope())
            (_, token) = await scope.ServiceProvider.GetRequiredService<IPreviewLinkService>()
                .MintAsync(uid, "synthetic preview", TimeSpan.FromHours(1));

        using (var preview = Browser())
        {
            using var redeem = await preview.GetAsync($"/preview?t={Uri.EscapeDataString(token)}&to=%2Fconnections");
            Assert.Equal("/connections", Local(redeem));

            using var page = await preview.GetAsync("/connections");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.False(ClearsSession(page));
        }
    }
}
