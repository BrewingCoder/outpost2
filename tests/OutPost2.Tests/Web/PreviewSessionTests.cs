using System.Net;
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
/// A preview session lives no longer than its link, and no longer than one cap (OP2-327);
/// a freshly minted link is shown once and never travels in a URL (OP2-334).
/// <para>
/// Before: the preview cookie was issued for twelve hours whatever the link allowed, the
/// global sliding expiration renewed it whenever more than half had gone, and nothing
/// looked at the link after redemption. A session used every few hours lived forever, and
/// revoking its link did nothing to it. Minting redirected to
/// <c>/preview-links?token=…</c>, putting a working credential into browser history.
/// </para>
/// <para>
/// Real sign-in and the app's own cookie scheme, as in <see cref="SignInReturnTests"/>; only
/// GitHub's wire is faked. Time is a <see cref="ManualClock"/> registered as the app's
/// <see cref="TimeProvider"/>, which the cookie handler and the preview link service both
/// read, so "seven hours later" is a line of code rather than a wait.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class PreviewSessionTests : IClassFixture<PreviewSessionTests.Lab>
{
    private const string Admin =
        "Host=localhost;Port=5435;Database=postgres;Username=outpost2;Password=outpost2-dev";

    private const long OwnerId = 990_000_327;

    /// <summary>A clock the test moves by hand.</summary>
    public sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
        public void Set(DateTimeOffset to) => Interlocked.Exchange(ref _ticks, to.UtcTicks);
    }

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
                return Json(new
                {
                    id = OwnerId, login = "synthetic-owner",
                    avatar_url = "https://avatars.example.test/u/" + OwnerId,
                });
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(object o) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json"),
        };
    }

    private sealed class Host(string dbName, ManualClock clock) : WebApplicationFactory<Program>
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
            builder.UseSetting("OutPost2:GitHub:AllowedUserIds", OwnerId.ToString());
            builder.UseSetting("OutPost2:Entra:ClientId", "00000000-0000-0000-0000-000000000001");
            builder.UseSetting("OutPost2:Entra:ClientSecret", "test-secret");
            builder.UseSetting("OutPost2:Entra:RedirectUri", "https://localhost/signin-microsoft");

            builder.ConfigureServices(services =>
            {
                services.Configure<GitHubAuthenticationOptions>(
                    GitHubAuthenticationDefaults.AuthenticationScheme,
                    o => o.BackchannelHttpHandler = new FakeGitHub());

                services.AddSingleton<TimeProvider>(clock);

                foreach (var d in services.Where(s => s.ServiceType == typeof(IHostedService)).ToList())
                    services.Remove(d);
            });

            builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning));
        }
    }

    public sealed class Lab : IAsyncLifetime
    {
        public string DbName { get; } = "op2_prevsess_" + Guid.NewGuid().ToString("n")[..12];
        public ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);
        public WebApplicationFactory<Program>? App { get; private set; }
        public string Why { get; private set; } = "";
        public bool Ready => App is not null;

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

            var app = new Host(DbName, Clock);
            try { _ = app.Services; }
            catch (Exception ex)
            {
                Why = $"The app did not boot: {ex.GetBaseException().Message}";
                await app.DisposeAsync();
                return;
            }
            App = app;
        }

        public async Task DisposeAsync()
        {
            if (App is not null) await App.DisposeAsync();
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
    }

    private readonly Lab _lab;

    public PreviewSessionTests(Lab lab)
    {
        _lab = lab;

        // Every test starts on the real clock, so one test's hours do not pile up under the
        // next (xunit builds a new instance per test; the host is shared).
        lab.Clock.Set(DateTimeOffset.UtcNow);
    }

    private WebApplicationFactory<Program> App => _lab.App!;
    private ManualClock Clock => _lab.Clock;

    // ── plumbing ─────────────────────────────────────────────────────────────────

    /// <summary>Cookies by hand, so a test can present a cookie the server has tried to clear.</summary>
    private sealed class Jar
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

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, Jar jar, HttpContent? body = null)
    {
        using var http = App.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri("https://localhost"),
        });
        using var req = new HttpRequestMessage(method, path) { Content = body };
        if (jar.Header.Length > 0) req.Headers.Add("Cookie", jar.Header);
        var resp = await http.SendAsync(req);
        jar.Absorb(resp);
        return resp;
    }

    private Task<HttpResponseMessage> GetAsync(string path, Jar jar) => SendAsync(HttpMethod.Get, path, jar);

    /// <summary>Where a redirect goes, as a path and query on this host.</summary>
    private static string Location(HttpResponseMessage resp)
    {
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        var loc = resp.Headers.Location!;
        return loc.IsAbsoluteUri ? loc.PathAndQuery : loc.OriginalString;
    }

    private static bool ClearsSession(HttpResponseMessage resp) =>
        resp.Headers.TryGetValues("Set-Cookie", out var set)
        && set.Any(v => v.StartsWith("op2.auth=;", StringComparison.Ordinal)
                        && v.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));

    private static bool IssuesSession(HttpResponseMessage resp) =>
        resp.Headers.TryGetValues("Set-Cookie", out var set)
        && set.Any(v => v.StartsWith("op2.auth=", StringComparison.Ordinal) && !v.StartsWith("op2.auth=;", StringComparison.Ordinal));

    /// <summary>The owner, signed in through GitHub the way every real session is made.</summary>
    private async Task<Jar> SignInAsync()
    {
        var jar = new Jar();
        using var toGitHub = await GetAsync("/signin/github?returnUrl=%2Fpreview-links", jar);
        var state = HttpUtility.ParseQueryString(toGitHub.Headers.Location!.Query)["state"]!;
        using var back = await GetAsync($"/signin-github?code=owner&state={Uri.EscapeDataString(state)}", jar);
        Assert.True(jar.HasSession, "sign-in issued no session");
        return jar;
    }

    private async Task<Guid> OwnerAsync()
    {
        await SignInAsync();   // creates the user on first use
        await using var scope = App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OutPostDbContext>().Users
            .Where(u => u.GitHubUserId == OwnerId).Select(u => u.Id).SingleAsync();
    }

    private async Task<(string Hash, string Token)> MintAsync(TimeSpan lifetime)
    {
        var owner = await OwnerAsync();
        await using var scope = App.Services.CreateAsyncScope();
        var (link, token) = await scope.ServiceProvider.GetRequiredService<IPreviewLinkService>()
            .MintAsync(owner, "synthetic preview", lifetime);
        return (link.TokenHash, token);
    }

    /// <summary>Opens a preview link and proves the session it mints works.</summary>
    private async Task<Jar> RedeemAsync(string token)
    {
        var jar = new Jar();
        using var redeem = await GetAsync($"/preview?t={Uri.EscapeDataString(token)}&to=%2Fconnections", jar);
        Assert.Equal("/connections", Location(redeem));
        Assert.True(jar.HasSession, "the preview link minted no session");

        using var page = await GetAsync("/connections", jar);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        return jar;
    }

    /// <summary>
    /// The preview session is refused: sent to say the preview ended, its cookie cleared,
    /// and that page renders rather than bouncing — even for a client that ignores the
    /// clearing and presents the old cookie again.
    /// </summary>
    private async Task AssertEndedAsync(Jar preview, string when)
    {
        var stale = preview.Copy();

        using var page = await GetAsync("/connections", preview);
        Assert.True(page.StatusCode == HttpStatusCode.Redirect, $"{when}: the preview session still answered {(int)page.StatusCode}");
        Assert.Equal("/denied?reason=preview-ended", Location(page));
        Assert.True(ClearsSession(page), $"{when}: the preview session cookie was not cleared");
        Assert.False(preview.HasSession);

        using var denied = await GetAsync(Location(page), stale.Copy());
        Assert.Equal(HttpStatusCode.OK, denied.StatusCode);

        using var again = await GetAsync("/connections", stale.Copy());
        Assert.Equal("/denied?reason=preview-ended", Location(again));
    }

    private static readonly Regex AntiforgeryField =
        new("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"", RegexOptions.Compiled);

    private static readonly Regex MintedLink =
        new(@"https?://[^""'\s<]+/preview\?t=([A-Za-z0-9_\-%]+)", RegexOptions.Compiled);

    // ── OP2-327: the session is tied to its link ─────────────────────────────────

    [SkippableFact]
    public async Task A_preview_session_used_often_is_refused_once_its_link_expires()
    {
        Skip.IfNot(_lab.Ready, _lab.Why);

        var (_, token) = await MintAsync(TimeSpan.FromHours(1));
        var preview = await RedeemAsync(token);

        // Every twenty minutes, inside the hour: fine, and never renewed.
        for (var i = 1; i <= 2; i++)
        {
            Clock.Advance(TimeSpan.FromMinutes(20));
            using var page = await GetAsync("/connections", preview);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.False(IssuesSession(page), "a preview session cookie was renewed");
        }

        // Past the link's hour. Used this often, the old sliding cookie never lapsed.
        Clock.Advance(TimeSpan.FromMinutes(21));
        await AssertEndedAsync(preview, "one minute past the link's expiry");
    }

    [SkippableFact]
    public async Task A_preview_session_ends_at_its_cap_even_while_its_link_lives()
    {
        Skip.IfNot(_lab.Ready, _lab.Why);

        var (_, token) = await MintAsync(TimeSpan.FromDays(7));
        var preview = await RedeemAsync(token);

        // Every five hours. Past half of twelve, sliding expiration used to renew the
        // cookie for another twelve, and then again, indefinitely.
        for (var i = 1; i <= 2; i++)
        {
            Clock.Advance(TimeSpan.FromHours(5));
            using var page = await GetAsync("/connections", preview);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.False(IssuesSession(page), "a preview session cookie was renewed");
        }

        Clock.Advance(TimeSpan.FromHours(5));
        await AssertEndedAsync(preview, "fifteen hours after redemption");

        // The link itself is still good: opening it again starts a fresh preview.
        await RedeemAsync(token);
    }

    [SkippableFact]
    public async Task Revoking_the_link_refuses_the_sessions_next_request()
    {
        Skip.IfNot(_lab.Ready, _lab.Why);

        var (hash, token) = await MintAsync(TimeSpan.FromHours(12));
        var preview = await RedeemAsync(token);

        // Revoked the way the owner does it: the button on /preview-links.
        var owner = await SignInAsync();
        using (var page = await GetAsync("/preview-links", owner))
        {
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains(hash, html);
            var af = AntiforgeryField.Match(html);
            Assert.True(af.Success, "the preview links page has no antiforgery token");

            using var revoke = await SendAsync(HttpMethod.Post, "/preview/revoke", owner, new FormUrlEncodedContent(
            [
                new("hash", hash), new("__RequestVerificationToken", af.Groups[1].Value),
            ]));
            Assert.Equal("/preview-links", Location(revoke));
        }

        // No time passes: the very next request is refused.
        await AssertEndedAsync(preview, "straight after revocation");

        // And the owner's own session is untouched by any of it.
        using var own = await GetAsync("/connections", owner);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
    }

    [SkippableFact]
    public async Task An_unexpired_unrevoked_preview_session_keeps_working()
    {
        Skip.IfNot(_lab.Ready, _lab.Why);

        var (_, token) = await MintAsync(TimeSpan.FromHours(12));
        var preview = await RedeemAsync(token);

        foreach (var step in new[] { TimeSpan.FromHours(2), TimeSpan.FromHours(3), TimeSpan.FromHours(6) })
        {
            Clock.Advance(step);
            using var page = await GetAsync("/connections", preview);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.False(ClearsSession(page));
        }

        // Still read-only while it lasts.
        using var post = await SendAsync(HttpMethod.Post, "/preview-links", preview.Copy(),
            new FormUrlEncodedContent([new("label", "self-extension"), new("hours", "168")]));
        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
    }

    // ── OP2-334: the minted token never travels in a URL ─────────────────────────

    [SkippableFact]
    public async Task Minting_shows_the_link_once_and_never_puts_it_in_a_url()
    {
        Skip.IfNot(_lab.Ready, _lab.Why);

        var owner = await SignInAsync();

        // Whatever the page's create form posts to, with what it carries.
        string action, antiforgery;
        using (var page = await GetAsync("/preview-links", owner))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var html = await page.Content.ReadAsStringAsync();
            var form = Regex.Match(html, "<form[^>]*action=\"([^\"]+)\"[^>]*>((?:(?!</form>).)*name=\"label\"(?:(?!</form>).)*)</form>",
                RegexOptions.Singleline);
            Assert.True(form.Success, "the preview links page has no create form");
            action = HttpUtility.HtmlDecode(form.Groups[1].Value);
            var af = AntiforgeryField.Match(form.Groups[2].Value);
            Assert.True(af.Success, "the create form has no antiforgery token");
            antiforgery = af.Groups[1].Value;
        }

        // Without its antiforgery token the same post mints nothing.
        using (var forged = await SendAsync(HttpMethod.Post, action, owner.Copy(), new FormUrlEncodedContent(
                   [new("label", "synthetic forged"), new("hours", "12")])))
        {
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
            Assert.DoesNotMatch(MintedLink, await forged.Content.ReadAsStringAsync());
        }

        using var mint = await SendAsync(HttpMethod.Post, action, owner, new FormUrlEncodedContent(
        [
            new("label", "synthetic design pass"), new("hours", "12"),
            new("__RequestVerificationToken", antiforgery),
        ]));

        // Not a redirect at all, so no Location can carry it.
        Assert.False((int)mint.StatusCode is >= 300 and < 400,
            $"minting redirected to {mint.Headers.Location}");
        Assert.Null(mint.Headers.Location);
        Assert.Equal(HttpStatusCode.OK, mint.StatusCode);

        // The link is in the body, once, and the body is not kept by any cache.
        var body = await mint.Content.ReadAsStringAsync();
        var shown = MintedLink.Match(body);
        Assert.True(shown.Success, "the minted link was not shown");
        Assert.True(mint.Headers.CacheControl?.NoStore == true, "the response holding the link may be cached");
        var token = Uri.UnescapeDataString(HttpUtility.HtmlDecode(shown.Groups[1].Value));

        // It is a real, working link.
        await RedeemAsync(token);

        // And it is not shown again.
        using var later = await GetAsync("/preview-links", owner);
        Assert.DoesNotContain(token, await later.Content.ReadAsStringAsync());
    }
}
