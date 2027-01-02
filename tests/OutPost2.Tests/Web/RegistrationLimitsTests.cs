using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OutPost2.Core.Auth;
using OutPost2.Infrastructure.Auth;
using OutPost2.Infrastructure.Data;

namespace OutPost2.Tests.Web;

/// <summary>
/// OP2-329 over real HTTP: the rate limits on the anonymous endpoints, with the limits turned
/// down so a test can reach them.
/// <para>
/// Every request names its caller in <c>CF-Connecting-IP</c>, as Cloudflare does in
/// production, and each test uses addresses of its own (documentation ranges, RFC 5737), so
/// no test spends another's allowance. These deliberately use nothing added by OP2-329 but
/// settings and HTTP, so they compile — and fail — against the code before it.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class RateLimitTests : IClassFixture<RateLimitTests.Limited>
{
    /// <summary>The app with every bucket small and no refill inside a test's lifetime.</summary>
    public sealed class Limited : FormBindingTests.Factory
    {
        protected override void AlsoConfigure(IWebHostBuilder builder)
        {
            foreach (var (name, burst) in (ValueTuple<string, int>[])
                     [("Register", 3), ("Token", 4), ("TokenPerAddress", 10), ("Upload", 2)])
            {
                builder.UseSetting($"OutPost2:RateLimits:{name}:Burst", burst.ToString());
                builder.UseSetting($"OutPost2:RateLimits:{name}:Refill", "1");
                builder.UseSetting($"OutPost2:RateLimits:{name}:Period", "01:00:00");
            }
        }
    }

    private readonly Limited _factory;

    public RateLimitTests(Limited factory)
    {
        _factory = factory;
        // Starting the host is what finds out whether Postgres is there.
        _ = factory.Server;
    }

    private const string Redirect = "https://claude.ai/api/mcp/auth_callback";

    private HttpClient From(string address)
    {
        var c = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        c.DefaultRequestHeaders.Add("CF-Connecting-IP", address);
        return c;
    }

    private static Task<HttpResponseMessage> RegisterAsync(HttpClient c) =>
        c.PostAsJsonAsync("/oauth/register", new { client_name = "Limit test", redirect_uris = new[] { Redirect } });

    private static Task<HttpResponseMessage> TokenAsync(HttpClient c, string clientId) =>
        c.PostAsync("/oauth/token", new FormUrlEncodedContent(
        [
            new("grant_type", "refresh_token"), new("refresh_token", "not-a-real-token"), new("client_id", clientId),
        ]));

    private static async Task AssertOAuth429Async(HttpResponseMessage resp)
    {
        Assert.Equal((HttpStatusCode)429, resp.StatusCode);

        // A number of seconds a client can act on, not a date it has to parse.
        var retry = resp.Headers.RetryAfter;
        Assert.NotNull(retry);
        Assert.True(retry!.Delta is { TotalSeconds: >= 1 }, $"Retry-After was {retry}");

        // RFC 6749's shape, so an OAuth client reads it as an error rather than choking on it,
        // and a code that does not tell it to throw its credentials away.
        var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("temporarily_unavailable", body.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error_description").GetString()));
    }

    [SkippableFact]
    public async Task Registration_is_refused_with_429_after_the_burst_and_says_when_to_retry()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        using var caller = From("198.51.100.10");
        for (var i = 0; i < 3; i++)
        {
            using var ok = await RegisterAsync(caller);
            Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        }

        using var refused = await RegisterAsync(caller);
        await AssertOAuth429Async(refused);

        // Per caller, not one bucket for everyone behind the tunnel: somebody else is unaffected.
        using var other = From("198.51.100.11");
        using var fine = await RegisterAsync(other);
        Assert.Equal(HttpStatusCode.Created, fine.StatusCode);
    }

    [SkippableFact]
    public async Task One_client_exhausting_the_token_endpoint_does_not_starve_another_at_the_same_address()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        // claude.ai's token calls come from Anthropic's servers, so two people's clients can
        // share an address. Each client_id has its own allowance there.
        using var shared = From("198.51.100.20");

        for (var i = 0; i < 4; i++)
        {
            using var r = await TokenAsync(shared, "op2_rate_test_client_a");
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        }

        using var limited = await TokenAsync(shared, "op2_rate_test_client_a");
        await AssertOAuth429Async(limited);

        using var neighbour = await TokenAsync(shared, "op2_rate_test_client_b");
        Assert.Equal(HttpStatusCode.BadRequest, neighbour.StatusCode);
        Assert.Equal("invalid_grant",
            JsonDocument.Parse(await neighbour.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
    }

    [SkippableFact]
    public async Task Inventing_a_new_client_id_for_every_request_still_meets_a_per_address_ceiling()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        using var caller = From("198.51.100.30");
        for (var i = 0; i < 10; i++)
        {
            using var r = await TokenAsync(caller, $"op2_invented_{i}");
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        }

        using var refused = await TokenAsync(caller, "op2_invented_next");
        await AssertOAuth429Async(refused);
    }

    [SkippableFact]
    public async Task The_upload_link_endpoint_is_limited_per_address_with_a_problem_body()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        using var caller = From("198.51.100.40");
        for (var i = 0; i < 2; i++)
        {
            using var r = await caller.PutAsync($"/files/stage/not-a-ticket-{i}", new ByteArrayContent([1, 2, 3]));
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }

        using var refused = await caller.PutAsync("/files/stage/not-a-ticket-x", new ByteArrayContent([1, 2, 3]));
        Assert.Equal((HttpStatusCode)429, refused.StatusCode);
        Assert.True(refused.Headers.RetryAfter?.Delta is { TotalSeconds: >= 1 });
        Assert.Equal("application/problem+json", refused.Content.Headers.ContentType?.MediaType);
        Assert.Equal(429, JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetInt32());
    }
}

/// <summary>
/// OP2-329 with the limits as shipped: the redirect URI rules, the consent screen, and proof
/// that the default limits leave a real person's reconnects alone.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RegistrationRulesTests : IClassFixture<FormBindingTests.Factory>
{
    private readonly FormBindingTests.Factory _factory;

    public RegistrationRulesTests(FormBindingTests.Factory factory)
    {
        _factory = factory;
        _ = factory.Server;
    }

    private static int _next;

    /// <summary>A caller address of its own, so nothing here depends on another test's rate-limit spend.</summary>
    private HttpClient Fresh()
    {
        var c = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var n = Interlocked.Increment(ref _next);
        c.DefaultRequestHeaders.Add("CF-Connecting-IP", $"203.0.113.{n % 250 + 1}");
        return c;
    }

    private const string Claude = "https://claude.ai/api/mcp/auth_callback";

    // The three shapes live clients register today, and the two RFC 8252 also allows.
    [SkippableTheory]
    [InlineData(Claude)]
    [InlineData("http://localhost:33418/callback")]
    [InlineData("http://127.0.0.1:6274/oauth/callback")]
    [InlineData("http://[::1]:8080/cb")]
    [InlineData("com.example.app:/oauth/cb")]
    public async Task Registration_accepts_https_loopback_http_and_private_use_schemes(string uri)
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        using var c = Fresh();
        using var resp = await c.PostAsJsonAsync("/oauth/register", new { client_name = "Rules test", redirect_uris = new[] { uri } });

        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
    }

    [SkippableTheory]
    [InlineData("javascript:alert(document.cookie)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("file:///etc/passwd")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("http://evil.example.com/cb")]
    [InlineData("http://localhost.evil.example.com/cb")]
    [InlineData("https://claude.ai/api/mcp/auth_callback#frag")]
    [InlineData("https://claude.ai@evil.example.com/cb")]
    [InlineData("not a uri")]
    [InlineData("/relative/path")]
    [InlineData("myapp:/cb")]
    public async Task Registration_refuses_dangerous_or_non_loopback_redirects_with_invalid_redirect_uri(string uri)
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        using var c = Fresh();
        // One good URI alongside the bad one: the bad one must refuse the lot, not be dropped.
        using var resp = await c.PostAsJsonAsync("/oauth/register",
            new { client_name = "Rules test", redirect_uris = new[] { Claude, uri } });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalid_redirect_uri", body.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error_description").GetString()));
    }

    [SkippableFact]
    public async Task A_client_registered_before_the_rules_cannot_use_a_uri_they_now_refuse()
    {
        Skip.IfNot(_factory.Available, _factory.Why);
        await _factory.EnsureStubUserAsync();

        // Written straight to the table, as a row from before OP2-329 would be.
        const string old = "http://intranet.example.com/callback";
        var clientId = "op2_legacy_" + Guid.NewGuid().ToString("n")[..12];
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OutPostDbContext>();
            db.OAuthClients.Add(new OAuthClient { ClientId = clientId, ClientName = "Legacy", RedirectUris = old });
            await db.SaveChangesAsync();
        }

        using var c = Fresh();
        var q = $"client_id={clientId}&redirect_uri={Uri.EscapeDataString(old)}&code_challenge=abc";

        using var authorize = await c.GetAsync($"/oauth/authorize?response_type=code&{q}&code_challenge_method=S256");
        Assert.Equal(HttpStatusCode.BadRequest, authorize.StatusCode);

        // The consent page can be linked to directly, so it checks too.
        using var consent = await c.GetAsync($"/authorize?{q}");
        Assert.Equal(HttpStatusCode.BadRequest, consent.StatusCode);
    }

    [SkippableFact]
    public async Task The_consent_page_refuses_a_redirect_the_client_never_registered()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        string clientId;
        using (var scope = _factory.Services.CreateScope())
            clientId = (await scope.ServiceProvider.GetRequiredService<IOAuthService>()
                .RegisterClientAsync("Claude", [Claude])).ClientId;

        // Before OP2-329 this rendered, showing evil.example.com as where the result would go
        // on the one page where a person decides whether to trust it.
        using var c = Fresh();
        using var resp = await c.GetAsync(
            $"/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString("https://evil.example.com/cb")}&code_challenge=abc");

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [SkippableTheory]
    [InlineData(Claude, "claude.ai", "A website")]
    [InlineData("http://127.0.0.1:6274/oauth/callback", "127.0.0.1:6274", "An app on this computer")]
    public async Task The_consent_page_marks_the_name_unverified_and_leads_with_the_redirect_host(
        string redirect, string host, string kind)
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        string clientId;
        using (var scope = _factory.Services.CreateScope())
            clientId = (await scope.ServiceProvider.GetRequiredService<IOAuthService>()
                .RegisterClientAsync("Claude", [redirect])).ClientId;

        using var c = Fresh();
        using var resp = await c.GetAsync(
            $"/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString(redirect)}&code_challenge=abc");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var html = await resp.Content.ReadAsStringAsync();

        // Anyone can register as "Claude", so the page must not present that as a fact.
        Assert.Matches(new Regex(@"<span class=""op-tag[^""]*"">Unverified", RegexOptions.IgnoreCase), html);

        // The host is the one thing the app cannot fake; it gets the prominent slot, and
        // comes before the name.
        var hostAt = html.IndexOf($"op-approval__host\">{host}<", StringComparison.Ordinal);
        Assert.True(hostAt >= 0, "the redirect host is not shown prominently");
        Assert.True(hostAt < html.IndexOf("Calls itself", StringComparison.Ordinal), "the host should lead, ahead of the name");
        Assert.Contains(kind, html);
    }

    [SkippableFact]
    public async Task The_default_limits_never_touch_a_person_reconnecting_every_app_at_once()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        // Six apps reconnected in the same minute from one address: each registers, then
        // tries a code. None of it may be a 429.
        using var c = Fresh();
        for (var i = 0; i < 6; i++)
        {
            using var reg = await c.PostAsJsonAsync("/oauth/register",
                new { client_name = $"App {i}", redirect_uris = new[] { Claude } });
            Assert.Equal(HttpStatusCode.Created, reg.StatusCode);

            var clientId = JsonDocument.Parse(await reg.Content.ReadAsStringAsync()).RootElement.GetProperty("client_id").GetString()!;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                using var tok = await c.PostAsync("/oauth/token", new FormUrlEncodedContent(
                [
                    new("grant_type", "authorization_code"), new("code", "not-a-code"),
                    new("client_id", clientId), new("redirect_uri", Claude), new("code_verifier", "x"),
                ]));
                Assert.NotEqual((HttpStatusCode)429, tok.StatusCode);
            }
        }
    }
}
