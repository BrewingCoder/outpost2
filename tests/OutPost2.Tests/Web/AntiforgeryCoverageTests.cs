using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OutPost2.Core.Auth;
using OutPost2.Core.Connections;
using OutPost2.Core.Jobs;
using OutPost2.Infrastructure.Auth;
using OutPost2.Infrastructure.Data;
using OutPost2.Infrastructure.Files;
using Xunit.Abstractions;

namespace OutPost2.Tests.Web;

/// <summary>
/// Every state-changing cookie route refuses a request with no antiforgery token, and the
/// real pages' forms still get through (OP2-328).
/// <para>
/// Written because <c>UseAntiforgery()</c> sat in the pipeline looking like it covered the
/// app, while in fact it only ever looked at endpoints that bind <c>[FromForm]</c> — and
/// even for those it rejects nothing itself. Delete a connection, approve a queued send,
/// revoke an app's token, sign out: none of them were checked. A sibling app on the same
/// parent domain is same-SITE, so SameSite=Lax let its forms post here with the cookie.
/// </para>
/// <para>
/// The coverage test enumerates the app's own <see cref="EndpointDataSource"/> rather than
/// a hand-written list, so a route added later without protection fails here, and the only
/// way past it is to add the route to <see cref="Exempt"/> with a reason a reviewer reads.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class AntiforgeryCoverageTests : IClassFixture<AntiforgeryCoverageTests.Factory>, IDisposable
{
    private const string Admin =
        "Host=localhost;Port=5435;Database=postgres;Username=outpost2;Password=outpost2-dev";

    /// <summary>
    /// Routes that may change state WITHOUT a token, each with the reason. Keyed on the HTTP
    /// method and the route pattern exactly as the endpoint data source reports it. An entry
    /// that no longer matches a real route fails the test too, so this cannot rot into a
    /// list of things nobody remembers.
    /// <para>
    /// The test for membership is: does the request authenticate with an ambient credential
    /// a browser attaches by itself (the cookie)? If not, a forged cross-site request has
    /// nothing of the victim's to spend, and a token would only lock out the legitimate
    /// non-browser caller, which has no page to take one from.
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, string> Exempt = new()
    {
        // MCP is bearer-only: McpBearerMiddleware answers 401 to anything without a valid
        // OAuth access token, whatever cookie came with it. The client is not a browser
        // page of ours and could not read a token from one. The pattern is the SDK's own
        // ("/mcp" group + "" route). If an SDK upgrade maps more unsafe routes under /mcp
        // (a DELETE to end a session, say) this test names them, and they belong here for
        // the same reason.
        ["POST /mcp/"] = "bearer-only; no cookie authority",

        // RFC 7591 dynamic client registration. Anonymous by specification, JSON from an
        // MCP client's fetch(), and acts on nobody's behalf: registering a client grants
        // nothing until a signed-in person approves it on the consent page — which does
        // require a token (/oauth/approve is NOT on this list).
        ["POST /oauth/register"] = "anonymous OAuth client registration; acts for no user",

        // The OAuth token endpoint. The client proves itself with the authorization code
        // plus its PKCE verifier, or a refresh token; the cookie is never consulted, so a
        // cross-site post has no credential of the victim's to use.
        ["POST /oauth/token"] = "OAuth back channel; authenticates with code+verifier or refresh token",

        // Redeeming a one-time upload ticket (OP2-252). The ticket in the URL IS the
        // credential and is spent by the request; the caller is an agent with no cookie.
        ["PUT /files/stage/{token}"] = "single-use ticket in the URL is the credential",

        // The error page. [IgnoreAntiforgeryToken] because UseExceptionHandler re-executes
        // the FAILED request — a POST — against it, and refusing that would swap the error
        // page for a bare 400. It renders a message and changes nothing.
        ["POST Error"] = "exception-handler re-execution target; renders only",
    };

    public sealed class Factory : WebApplicationFactory<Program>
    {
        public string DbName { get; } = "op2_af_" + Guid.NewGuid().ToString("n")[..12];
        public bool Available { get; private set; }
        public string Why { get; private set; } = "";

        /// <summary>
        /// Stands in for Garage, which the integration environment does not run. The staging
        /// service above it is real, so upload and delete cross the same code as production.
        /// </summary>
        public MemoryStore Store { get; } = new();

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
            builder.UseSetting("OutPost2:GitHub:AllowedUserIds", "4242");
            builder.UseSetting("OutPost2:Entra:ClientId", "00000000-0000-0000-0000-000000000001");
            builder.UseSetting("OutPost2:Entra:ClientSecret", "test-secret");
            builder.UseSetting("OutPost2:Entra:RedirectUri", "https://localhost/signin-microsoft");

            builder.ConfigureServices(services =>
            {
                services.AddAuthentication("Test")
                    .AddScheme<AuthenticationSchemeOptions, StubAuth>("Test", _ => { });

                services.PostConfigure<AuthenticationOptions>(o =>
                {
                    o.DefaultAuthenticateScheme = "Test";
                    o.DefaultChallengeScheme = "Test";
                });

                foreach (var d in services.Where(s => s.ServiceType == typeof(IHostedService)).ToList())
                    services.Remove(d);
            });

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IObjectStore>();
                services.AddSingleton<IObjectStore>(Store);
            });

            builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning));
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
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

    public sealed class MemoryStore : IObjectStore
    {
        private readonly Dictionary<string, byte[]> _objects = [];
        private readonly Lock _gate = new();

        public int Count { get { lock (_gate) return _objects.Count; } }

        public async Task PutAsync(string key, Stream content, string contentType, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            lock (_gate) _objects[key] = ms.ToArray();
        }

        public Task<Stream> GetRangeAsync(string key, long from, long toInclusive, CancellationToken ct = default)
        {
            lock (_gate) return Task.FromResult<Stream>(new MemoryStream(_objects[key][(int)from..(int)(toInclusive + 1)]));
        }

        public Task<Stream> GetAsync(string key, CancellationToken ct = default)
        {
            lock (_gate) return Task.FromResult<Stream>(new MemoryStream(_objects[key]));
        }

        public Task DeleteAsync(string key, CancellationToken ct = default)
        {
            lock (_gate) _objects.Remove(key);
            return Task.CompletedTask;
        }

        public Task<bool> ExistsAsync(string key, CancellationToken ct = default)
        {
            lock (_gate) return Task.FromResult(_objects.ContainsKey(key));
        }
    }

    private sealed class StubAuth(
        IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        internal static readonly Guid UserId = Guid.CreateVersion7();

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
                [new Claim("op2:uid", UserId.ToString()), new Claim(ClaimTypes.Name, "tester")], "Test");

            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private readonly Factory _factory;
    private readonly HttpClient _client;
    private readonly ITestOutputHelper _out;

    public AntiforgeryCoverageTests(Factory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
        _client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,   // the redirect is what says the handler ran
        });
    }

    public void Dispose() => _client.Dispose();

    private static readonly string[] Unsafe = ["POST", "PUT", "DELETE", "PATCH"];

    /// <summary>
    /// The marker on the enforcement middleware's refusal page
    /// (AntiforgeryEnforcement.RefusalMarker), so a 400 for a missing token can be told
    /// from a 400 for a missing parameter. Spelled out rather than referenced so this file
    /// compiles against code that predates the fix, which is how it was shown to fail.
    /// </summary>
    private const string Refusal = "data-antiforgery-refused";

    // ── coverage: every route, enumerated from the app itself ────────────────

    [SkippableFact]
    public async Task Every_state_changing_route_refuses_a_request_without_a_token()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        // The antiforgery COOKIE is in the jar, as it would be in a victim's browser: a
        // forged request carries every cookie. What it cannot carry is the form token.
        using (var warm = await _client.GetAsync("/connections"))
            Assert.Equal(HttpStatusCode.OK, warm.StatusCode);

        var probes = StateChangingRoutes().ToList();
        Assert.NotEmpty(probes);

        var failures = new List<string>();
        var seenExempt = new HashSet<string>();

        foreach (var (key, method, path, isPage) in probes)
        {
            using var req = new HttpRequestMessage(new HttpMethod(method), path)
            {
                Content = new FormUrlEncodedContent([new("field", "value")]),
            };
            using var resp = await _client.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();

            _out.WriteLine($"{key,-45} {path,-60} -> {(int)resp.StatusCode}{(isPage ? " (page)" : "")}{(body.Contains(Refusal) ? " (refused: antiforgery)" : "")}");

            if (Exempt.ContainsKey(key))
            {
                seenExempt.Add(key);

                // An exemption has to be real, not just listed: if the route demands a
                // token anyway, its legitimate caller (an MCP client, an agent holding a
                // ticket) is locked out.
                if (body.Contains(Refusal))
                    failures.Add($"{key}: exempt, but refused for want of an antiforgery token");

                // Again as JSON, because a JSON-only route (/oauth/register) answers a form
                // body from routing's own 415 endpoint and the handler is never reached.
                using var asJson = new HttpRequestMessage(new HttpMethod(method), path)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                };
                using var jsonResp = await _client.SendAsync(asJson);
                if ((await jsonResp.Content.ReadAsStringAsync()).Contains(Refusal))
                    failures.Add($"{key}: exempt, but a JSON request was refused for want of a token");
                continue;
            }

            if (resp.StatusCode != HttpStatusCode.BadRequest)
            {
                failures.Add($"{key}: expected 400 without a token, got {(int)resp.StatusCode}");
                continue;
            }

            // A 400 is not proof by itself — a missing parameter is a 400 too. Minimal-API
            // routes must carry the enforcement middleware's marker. Razor Pages are refused
            // by MVC's own antiforgery filter, whose 400 has no body; a page has no other
            // way to produce a 400 for a bare form post, so the status is the evidence.
            if (!isPage && !body.Contains(Refusal))
                failures.Add($"{key}: 400, but not the antiforgery refusal (binding error?)");
        }

        var stale = Exempt.Keys.Where(k => !seenExempt.Contains(k)).ToList();
        foreach (var k in stale)
            failures.Add($"{k}: listed as exempt but no such route exists — remove it");

        Assert.True(failures.Count == 0,
            "Antiforgery coverage failures:\n  " + string.Join("\n  ", failures));
    }

    [SkippableFact]
    public async Task Routing_rejections_keep_their_own_status_codes()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        // Routing answers a wrong method or content type with an endpoint of its own. Those
        // run no handler, and dressing them up as a 400 antiforgery refusal would send
        // whoever is debugging the call in entirely the wrong direction.
        using (var wrongMethod = await _client.PostAsync("/healthz", new FormUrlEncodedContent([])))
            Assert.Equal(HttpStatusCode.MethodNotAllowed, wrongMethod.StatusCode);

        using (var wrongType = await _client.PostAsync("/oauth/register",
                   new FormUrlEncodedContent([new("client_name", "x")])))
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, wrongType.StatusCode);
    }

    /// <summary>
    /// Every (method, route) pair that can change state, straight from the app's endpoint
    /// data source, with route parameters filled in so the request actually matches.
    /// </summary>
    private IEnumerable<(string Key, string Method, string Path, bool IsPage)> StateChangingRoutes()
    {
        var source = _factory.Services.GetRequiredService<EndpointDataSource>();

        foreach (var endpoint in source.Endpoints.OfType<RouteEndpoint>())
        {
            var pattern = endpoint.RoutePattern;
            var isPage = endpoint.Metadata.Any(m =>
                m.GetType().FullName == "Microsoft.AspNetCore.Mvc.RazorPages.CompiledPageActionDescriptor"
                || m.GetType().FullName == "Microsoft.AspNetCore.Mvc.RazorPages.PageActionDescriptor");

            // No method metadata means the endpoint answers any method — which is what a
            // Razor Page is, and exactly the case that is easy to forget.
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } m
                ? m
                : (IReadOnlyList<string>)["POST"];

            foreach (var method in methods.Where(x => Unsafe.Contains(x, StringComparer.OrdinalIgnoreCase)))
                yield return ($"{method.ToUpperInvariant()} {pattern.RawText}", method, Fill(pattern), isPage);
        }
    }

    private static string Fill(RoutePattern pattern)
    {
        var sb = new StringBuilder();
        foreach (var segment in pattern.PathSegments)
        {
            sb.Append('/');
            foreach (var part in segment.Parts)
            {
                sb.Append(part switch
                {
                    RoutePatternLiteralPart l => l.Content,
                    RoutePatternSeparatorPart s => s.Content,
                    RoutePatternParameterPart p when p.ParameterPolicies.Any(x => x.Content == "guid")
                        => Guid.NewGuid().ToString(),
                    RoutePatternParameterPart => "x",
                    _ => "",
                });
            }
        }
        return sb.Length == 0 ? "/" : sb.ToString();
    }

    // ── the real UI still works: token scraped from the page that hosts the form ─

    [SkippableFact]
    public async Task Sign_out_from_the_page_lands_on_the_signed_out_sign_in_page()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        using var resp = await SubmitAsync("/", "/signout");

        // OP2-354: the anonymous sign-in page, saying so — not "/", which challenges.
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/signin?signedOut=1", resp.Headers.Location!.ToString());
    }

    [SkippableFact]
    public async Task Connection_check_default_undefault_and_delete_forms_go_through()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        // GitHub: its check is a redirect with no network call, unlike YouTrack's.
        var id = await SeedConnectionAsync("af-repo");

        using (var check = await SubmitAsync("/connections", $"/connections/{id}/check"))
            AssertRedirect(check, "/connections");

        using (var def = await SubmitAsync("/connections", $"/connections/{id}/default"))
            AssertRedirect(def, "/connections");
        Assert.True((await ConnectionAsync(id))!.IsDefaultForProvider);

        using (var undef = await SubmitAsync("/connections", $"/connections/{id}/undefault"))
            AssertRedirect(undef, "/connections");
        Assert.False((await ConnectionAsync(id))!.IsDefaultForProvider);

        using (var del = await SubmitAsync("/connections", $"/connections/{id}/delete"))
            AssertRedirect(del, "/connections");
        Assert.Null(await ConnectionAsync(id));
    }

    [SkippableFact]
    public async Task File_upload_and_delete_forms_go_through()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var before = _factory.Store.Count;

        // Multipart, as the browser sends the upload form, with the token as a form field.
        var (action, hidden) = await FormOnPageAsync("/files", "/files/upload");
        using var multipart = new MultipartFormDataContent();
        foreach (var (k, v) in hidden) multipart.Add(new StringContent(v), k);
        multipart.Add(new StringContent("af-upload"), "name");
        var file = new ByteArrayContent("synthetic bytes"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        multipart.Add(file, "file", "af-upload.txt");

        using (var up = await _client.PostAsync(action, multipart))
        {
            Assert.Equal(HttpStatusCode.Redirect, up.StatusCode);
            Assert.StartsWith("/files?added=", up.Headers.Location!.ToString());
        }
        Assert.Equal(before + 1, _factory.Store.Count);

        Guid fileId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OutPostDbContext>();
            fileId = (await db.StagedFiles.SingleAsync(f => f.UserId == StubAuth.UserId && f.Name == "af-upload")).Id;
        }

        using (var del = await SubmitAsync("/files", $"/files/{fileId}/delete"))
            AssertRedirect(del, "/files");
        Assert.Equal(before, _factory.Store.Count);
    }

    [SkippableFact]
    public async Task Job_approve_and_cancel_forms_go_through()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var approveMe = await SeedJobAsync("af-approve");
        var cancelMe = await SeedJobAsync("af-cancel");

        using (var ok = await SubmitAsync("/jobs", $"/jobs/{approveMe}/approve"))
            AssertRedirect(ok, "/jobs");
        Assert.NotEqual(JobState.AwaitingApproval, (await JobAsync(approveMe)).State);

        using (var no = await SubmitAsync("/jobs", $"/jobs/{cancelMe}/cancel"))
            AssertRedirect(no, "/jobs");
        Assert.Equal(JobState.Cancelled, (await JobAsync(cancelMe)).State);
    }

    [SkippableFact]
    public async Task Revoking_an_app_from_connected_apps_goes_through()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (hash, access) = await SeedAppTokenAsync();

        using (var resp = await SubmitAsync("/connected-apps", $"/oauth/revoke-token?hash={Uri.EscapeDataString(hash)}"))
            AssertRedirect(resp, "/connections");

        using var scope = _factory.Services.CreateScope();
        var oauth = scope.ServiceProvider.GetRequiredService<IOAuthService>();
        Assert.Null(await oauth.ValidateAsync(access));
    }

    [SkippableFact]
    public async Task Every_post_form_on_the_signed_in_pages_carries_a_token()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        // Data on every page, so the forms that only appear next to a row are rendered.
        await SeedConnectionAsync("af-forms");
        await SeedJobAsync("af-forms");
        await SeedAppTokenAsync();

        var missing = new List<string>();
        foreach (var page in new[] { "/", "/connections", "/files", "/jobs", "/repo-names",
                                     "/preview-links", "/notifications", "/connected-apps" })
        {
            var html = await _client.GetStringAsync(page);
            foreach (Match form in FormBlock.Matches(html))
            {
                if (!PostMethod.IsMatch(form.Groups["open"].Value)) continue;
                if (!form.Value.Contains("name=\"__RequestVerificationToken\""))
                    missing.Add($"{page}: {form.Groups["open"].Value}");
            }
        }

        Assert.True(missing.Count == 0, "POST forms with no antiforgery token:\n  " + string.Join("\n  ", missing));
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static readonly Regex FormBlock = new(
        "(?<open><form\\b[^>]*>).*?</form>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PostMethod = new(
        "method=\"post\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ActionAttr = new(
        "action=\"([^\"]*)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HiddenInput = new(
        "<input\\b(?=[^>]*type=\"hidden\")(?=[^>]*name=\"([^\"]+)\")(?=[^>]*value=\"([^\"]*)\")[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Finds the form on <paramref name="page"/> that posts to <paramref name="action"/> and
    /// returns its hidden fields — the token among them — exactly as the browser would send
    /// them. Fails if the page has no such form: a test that posts to an endpoint the UI no
    /// longer offers proves nothing about the UI.
    /// </summary>
    private async Task<(string Action, List<(string Key, string Value)> Hidden)> FormOnPageAsync(
        string page, string action)
    {
        var html = await _client.GetStringAsync(page);

        foreach (Match form in FormBlock.Matches(html))
        {
            var a = ActionAttr.Match(form.Groups["open"].Value);
            if (!a.Success || WebUtility.HtmlDecode(a.Groups[1].Value) != action) continue;

            var hidden = HiddenInput.Matches(form.Value)
                .Select(h => (WebUtility.HtmlDecode(h.Groups[1].Value), WebUtility.HtmlDecode(h.Groups[2].Value)))
                .ToList();

            Assert.Contains(hidden, h => h.Item1 == "__RequestVerificationToken");
            return (action, hidden);
        }

        Assert.Fail($"{page} has no form posting to {action}");
        throw new UnreachableException();
    }

    private async Task<HttpResponseMessage> SubmitAsync(string page, string action)
    {
        var (target, hidden) = await FormOnPageAsync(page, action);
        return await _client.PostAsync(target, new FormUrlEncodedContent(
            hidden.Select(h => new KeyValuePair<string, string>(h.Key, h.Value))));
    }

    private static void AssertRedirect(HttpResponseMessage resp, string to)
    {
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal(to, resp.Headers.Location!.ToString());
    }

    private async Task EnsureUserAsync(OutPostDbContext db)
    {
        if (await db.Users.AnyAsync(u => u.Id == StubAuth.UserId)) return;
        db.Users.Add(new OutPost2.Core.Users.User
        {
            Id = StubAuth.UserId, GitHubUserId = 4242, GitHubLogin = "tester",
        });
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); /* another test seeded it first */ }
    }

    private async Task<Guid> SeedConnectionAsync(string label)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OutPostDbContext>();
        await EnsureUserAsync(db);

        var c = new Connection
        {
            UserId = StubAuth.UserId,
            Label = label + "-" + Guid.NewGuid().ToString("n")[..6],
            Provider = ProviderKind.GitHub,
            Instance = "https://api.github.invalid",
            AuthKind = AuthKind.PersonalAccessToken,
            SealedCredential = "{}",
            State = ConnectionState.Active,
        };
        db.Connections.Add(c);
        await db.SaveChangesAsync();
        return c.Id;
    }

    private async Task<Connection?> ConnectionAsync(Guid id)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OutPostDbContext>();
        return await db.Connections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id);
    }

    private async Task<Guid> SeedJobAsync(string description)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OutPostDbContext>();
        await EnsureUserAsync(db);

        var job = new Job
        {
            UserId = StubAuth.UserId,
            Kind = JobKind.SendMail,
            State = JobState.AwaitingApproval,
            Description = description,
            Payload = "{}",
            IdempotencyKey = Guid.NewGuid().ToString("n"),
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job.Id;
    }

    private async Task<Job> JobAsync(Guid id)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OutPostDbContext>();
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id);
    }

    /// <summary>
    /// A connected app with a live access token, minted through the real OAuth service
    /// (register, code, PKCE redemption) so the Connected apps page lists it.
    /// </summary>
    private async Task<(string Hash, string AccessToken)> SeedAppTokenAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OutPostDbContext>();
        await EnsureUserAsync(db);
        var oauth = scope.ServiceProvider.GetRequiredService<IOAuthService>();

        const string Redirect = "https://client.invalid/cb";
        var client = await oauth.RegisterClientAsync("af-client", [Redirect]);

        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var code = await oauth.IssueAuthCodeAsync(
            client.ClientId, StubAuth.UserId, Redirect, challenge, ConnectionLimit.All);
        var grant = await oauth.RedeemCodeAsync(code, client.ClientId, Redirect, verifier);
        Assert.NotNull(grant);

        var token = await oauth.ValidateAsync(grant.AccessToken);
        Assert.NotNull(token);
        return (token.TokenHash, grant.AccessToken);
    }
}
