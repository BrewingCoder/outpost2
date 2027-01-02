using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OutPost2.Core.Connections;
using OutPost2.Core.Mail;
using OutPost2.Core.Users;
using OutPost2.Infrastructure.Calendar;
using OutPost2.Infrastructure.Connections;
using OutPost2.Infrastructure.Data;
using OutPost2.Infrastructure.Mail;
using OutPost2.Infrastructure.People;
using OutPost2.Infrastructure.Teams;
using OutPost2.Web.Mcp;

namespace OutPost2.Tests.Web;

/// <summary>
/// A Claude app limited at consent to some connections must not reach the others (OP2-323).
/// <para>
/// End to end, the way the bug was proven: a real consent through the real form, a real
/// token, <c>/mcp</c> with that bearer, and real tool calls. YouTrack runs through the real
/// provider code against a fake HTTP endpoint per connection, so "B received nothing" is
/// measured at the wire. The Microsoft services are recording stubs, which is enough for
/// the handle paths: what matters there is whether a call for B's connection is ever made.
/// </para>
/// <para>
/// Every value is invented. The hosts are under <c>example.test</c>, which cannot resolve.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class ConnectionLimitFlowTests : IClassFixture<ConnectionLimitFlowTests.Factory>, IAsyncLifetime
{
    private const string Admin =
        "Host=localhost;Port=5435;Database=postgres;Username=outpost2;Password=outpost2-dev";

    private const string Redirect = "https://claude.ai/api/mcp/auth_callback";

    // ── the fixture ─────────────────────────────────────────────────────────

    /// <summary>A YouTrack that answers anything and remembers who asked.</summary>
    public sealed class FakeYouTrack : HttpMessageHandler
    {
        public ConcurrentQueue<(string Host, string Method, string Path)> Seen { get; } = new();

        public int CountFor(string host) => Seen.Count(s => s.Host == host);

        /// <summary>The bodies of issues created, in order (OP2-344).</summary>
        public ConcurrentQueue<string> Created { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Seen.Enqueue((uri.Host, request.Method.Method, uri.AbsolutePath));

            if (uri.AbsolutePath == "/api/issues" && request.Method == HttpMethod.Post && request.Content is not null)
                Created.Enqueue(await request.Content.ReadAsStringAsync(ct));

            var body = uri.AbsolutePath switch
            {
                "/api/admin/projects" => """[{"id":"0-1","name":"Synthetic project","shortName":"SYN"}]""",
                "/api/admin/projects/0-1/customFields" =>
                    """[{"$type":"EnumProjectCustomField","canBeEmpty":false,"defaultValues":[],"field":{"name":"Type","fieldType":{"id":"enum[1]","isMultiValue":false}},"bundle":{"values":[{"name":"Task","archived":false}]}}]""",
                "/api/issues" when request.Method == HttpMethod.Post => """{"idReadable":"SYN-1"}""",
                "/api/issues" => "[]",
                _ => "{}",
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        public string DbName { get; } = "op2_limit_" + Guid.NewGuid().ToString("n")[..12];
        public bool Available { get; private set; }
        public string Why { get; private set; } = "";

        public Guid UserId { get; } = Guid.CreateVersion7();
        public FakeYouTrack YouTrack { get; } = new();

        public (IMailService Proxy, Stub<IMailService> Stub) Mail { get; } = Stub<IMailService>.Create(new()
        {
            ["ListAsync"] = _ => Task.FromResult<IReadOnlyList<MailSummary>>([]),
            ["ReadAsync"] = _ => Task.FromResult<MailMessage?>(null),
        });

        public (ICalendarService Proxy, Stub<ICalendarService> Stub) Calendar { get; } =
            Stub<ICalendarService>.Create(new()
            {
                ["ReadAsync"] = _ => Task.FromResult<OutPost2.Core.Calendar.CalendarEvent?>(null),
            });

        public (IPeopleService Proxy, Stub<IPeopleService> Stub) People { get; } = Stub<IPeopleService>.Create(new());
        public (ITeamsService Proxy, Stub<ITeamsService> Stub) Teams { get; } = Stub<ITeamsService>.Create(new());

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
            // The seeded user's GitHub id: tokens are checked against the allowlist on use (OP2-326).
            builder.UseSetting("OutPost2:GitHub:AllowedUserIds", "990000323");
            builder.UseSetting("OutPost2:Entra:ClientId", "00000000-0000-0000-0000-000000000001");
            builder.UseSetting("OutPost2:Entra:ClientSecret", "test-secret");
            builder.UseSetting("OutPost2:Entra:RedirectUri", "https://localhost/signin-microsoft");

            builder.ConfigureServices(services =>
            {
                services.AddSingleton(new SignedInUser(UserId));
                services.AddAuthentication("Test")
                    .AddScheme<AuthenticationSchemeOptions, StubAuth>("Test", _ => { });
                services.PostConfigure<AuthenticationOptions>(o =>
                {
                    o.DefaultAuthenticateScheme = "Test";
                    o.DefaultChallengeScheme = "Test";
                });

                foreach (var d in services.Where(s => s.ServiceType == typeof(IHostedService)).ToList())
                    services.Remove(d);

                // The YouTrack provider stays real; only its wire is replaced.
                services.AddHttpClient("youtrack").ConfigurePrimaryHttpMessageHandler(() => YouTrack);

                services.RemoveAll<IMailService>();
                services.AddSingleton(Mail.Proxy);
                services.RemoveAll<ICalendarService>();
                services.AddSingleton(Calendar.Proxy);
                services.RemoveAll<IPeopleService>();
                services.AddSingleton(People.Proxy);
                services.RemoveAll<ITeamsService>();
                services.AddSingleton(Teams.Proxy);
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

        private readonly SemaphoreSlim _seedGate = new(1, 1);
        private bool _seeded;

        /// <summary>
        /// The user and their connections, created once through the app's own store — so
        /// the credentials are sealed exactly as a real connection's are.
        /// </summary>
        public async Task SeedAsync()
        {
            await _seedGate.WaitAsync();
            try
            {
                if (_seeded) return;

                using var scope = Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OutPostDbContext>();
                db.Users.Add(new User { Id = UserId, GitHubUserId = 990_000_323, GitHubLogin = "synthetic-tester" });
                await db.SaveChangesAsync();

                var store = scope.ServiceProvider.GetRequiredService<IConnectionStore>();

                await AddYouTrackAsync(store, "home", "home.yt.example.test");
                await AddYouTrackAsync(store, "lab", "lab.yt.example.test");
                var work = await AddYouTrackAsync(store, "work", "work.yt.example.test");
                await AddMicrosoftAsync(store, "personal", "00000000-0000-0000-0000-00000000aaaa");
                var office = await AddMicrosoftAsync(store, "office", "00000000-0000-0000-0000-00000000bbbb");

                // Both out-of-limit connections are their provider's default, so "use the
                // default" is exactly the request that would reach them.
                await store.SetDefaultAsync(UserId, work.Id);
                await store.SetDefaultAsync(UserId, office.Id);

                _seeded = true;
            }
            finally { _seedGate.Release(); }
        }

        public async Task<Connection> AddYouTrackAsync(IConnectionStore store, string label, string host) =>
            await store.UpsertAsync(UserId, ProviderKind.YouTrack, $"https://{host}", null, label,
                AuthKind.PersonalAccessToken, "perm:synthetic-" + label,
                Granted(Capabilities.IssuesRead, Capabilities.IssuesWrite));

        private async Task<Connection> AddMicrosoftAsync(IConnectionStore store, string label, string tenant) =>
            await store.UpsertAsync(UserId, ProviderKind.Microsoft, tenant, $"oid-{label}.{tenant}", label,
                AuthKind.OAuth2, "synthetic-msal-cache-" + label,
                Granted(CapabilityCatalog.DeclaredFor(ProviderKind.Microsoft).ToArray()));

        private static List<Capability> Granted(params string[] names) =>
            names.Select(n => new Capability { Name = n, Granted = true, Enabled = true }).ToList();
    }

    public sealed record SignedInUser(Guid Id);

    private sealed class StubAuth(
        IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e, SignedInUser user)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
                [new Claim("op2:uid", user.Id.ToString()), new Claim(ClaimTypes.Name, "synthetic-tester")], "Test");

            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private readonly Factory _factory;
    private readonly HttpClient _cookie;

    public ConnectionLimitFlowTests(Factory factory)
    {
        _factory = factory;
        _cookie = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // Each test is a separate caller, as it would be in production. Without an address
        // every request arrives as the same one, and the class registers more clients in a
        // few seconds than registration's rate limit allows a single caller (OP2-329).
        _cookie.DefaultRequestHeaders.Add("CF-Connecting-IP", $"192.0.2.{Interlocked.Increment(ref _callers) % 250 + 1}");
    }

    private static int _callers;

    public async Task InitializeAsync()
    {
        if (_factory.Available) await _factory.SeedAsync();
    }

    public Task DisposeAsync()
    {
        _cookie.Dispose();
        return Task.CompletedTask;
    }

    // ── consent, as a person does it ────────────────────────────────────────

    private static readonly Regex TokenField =
        new("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"", RegexOptions.Compiled);

    /// <summary>
    /// The checkbox for each connection on the consent page, keyed by the label shown
    /// beside it. Whatever the box submits is opaque to the test: it ticks what a person
    /// would tick, by name, and posts what the page gave it.
    /// </summary>
    private static Dictionary<string, string> Checkboxes(string html)
    {
        var boxes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match article in Regex.Matches(html, "<article class=\"op-channel\">(.*?)</article>", RegexOptions.Singleline))
        {
            var label = Regex.Match(article.Groups[1].Value, "<span class=\"op-callsign\">([^<]+)</span>");
            var box = Regex.Match(article.Groups[1].Value, "name=\"connections\" value=\"([^\"]+)\"");
            if (label.Success && box.Success)
                boxes[WebUtility.HtmlDecode(label.Groups[1].Value.Trim())] = WebUtility.HtmlDecode(box.Groups[1].Value);
        }
        return boxes;
    }

    /// <summary>Register, consent to just these connections, redeem. Returns the bearer.</summary>
    private async Task<(string Access, string Refresh, string ClientId)> ConsentAsync(params string[] tick)
    {
        using var reg = await _cookie.PostAsJsonAsync("/oauth/register", new
        {
            client_name = "Synthetic connector",
            redirect_uris = new[] { Redirect },
            token_endpoint_auth_method = "none",
        });
        var clientId = JsonDocument.Parse(await reg.Content.ReadAsStringAsync())
            .RootElement.GetProperty("client_id").GetString()!;

        var verifier = B64(RandomNumberGenerator.GetBytes(32));
        var challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        using var auth = await _cookie.GetAsync(
            $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(clientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(Redirect)}&code_challenge={challenge}" +
            "&code_challenge_method=S256&state=s");
        Assert.Equal(HttpStatusCode.Redirect, auth.StatusCode);

        var html = await _cookie.GetStringAsync(auth.Headers.Location!.ToString());
        var boxes = Checkboxes(html);

        var form = new List<KeyValuePair<string, string>>
        {
            new("client_id", clientId),
            new("redirect_uri", Redirect),
            new("code_challenge", challenge),
            new("state", "s"),
            new("__RequestVerificationToken", TokenField.Match(html).Groups[1].Value),
            new("access", "some"),
        };
        foreach (var label in tick)
        {
            Assert.True(boxes.TryGetValue(label, out var value), $"no checkbox for {label} on the consent page");
            form.Add(new("connections", value!));
        }

        using var approve = await _cookie.PostAsync("/oauth/approve", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.Redirect, approve.StatusCode);
        var code = HttpUtility.ParseQueryString(new Uri(approve.Headers.Location!.ToString()).Query)["code"]!;

        using var tok = await _cookie.PostAsync("/oauth/token", new FormUrlEncodedContent(
        [
            new("grant_type", "authorization_code"), new("code", code),
            new("client_id", clientId), new("redirect_uri", Redirect), new("code_verifier", verifier),
        ]));
        Assert.Equal(HttpStatusCode.OK, tok.StatusCode);

        var grant = JsonDocument.Parse(await tok.Content.ReadAsStringAsync()).RootElement;
        return (grant.GetProperty("access_token").GetString()!, grant.GetProperty("refresh_token").GetString()!, clientId);
    }

    // ── a minimal MCP client over streamable HTTP ───────────────────────────

    private sealed class Mcp(HttpClient http) : IDisposable
    {
        private string? _session;
        private int _id;

        public void Dispose() => http.Dispose();

        private async Task<JsonElement?> SendAsync(string method, object? @params, bool notification = false)
        {
            var body = new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["method"] = method };
            if (@params is not null) body["params"] = @params;
            if (!notification) body["id"] = Interlocked.Increment(ref _id);

            using var req = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            };
            req.Headers.Accept.ParseAdd("application/json");
            req.Headers.Accept.ParseAdd("text/event-stream");
            if (_session is not null) req.Headers.Add("Mcp-Session-Id", _session);

            using var resp = await http.SendAsync(req);
            Assert.NotEqual(HttpStatusCode.Unauthorized, resp.StatusCode);
            if (resp.Headers.TryGetValues("Mcp-Session-Id", out var s)) _session ??= s.First();
            if (notification) return null;

            var text = await resp.Content.ReadAsStringAsync();
            Assert.True(resp.IsSuccessStatusCode, $"{method} answered {(int)resp.StatusCode}: {text}");

            var json = resp.Content.Headers.ContentType?.MediaType == "text/event-stream"
                ? text.Split('\n').Where(x => x.StartsWith("data:", StringComparison.Ordinal))
                    .Select(x => x["data:".Length..].Trim()).Last(x => x.Contains("\"id\"", StringComparison.Ordinal))
                : text;

            return JsonDocument.Parse(json).RootElement.Clone();
        }

        public async Task InitializeAsync()
        {
            await SendAsync("initialize", new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { },
                clientInfo = new { name = "synthetic", version = "1" },
            });
            await SendAsync("notifications/initialized", null, notification: true);
        }

        /// <summary>The tool list, as a client sees it.</summary>
        public async Task<JsonElement> ToolsAsync() => (await SendAsync("tools/list", new { }))!.Value.GetProperty("result");

        /// <summary>The text a tool answered with, or the error it raised — either way, what the model would read.</summary>
        public async Task<string> CallAsync(string tool, object? args = null)
        {
            var r = (await SendAsync("tools/call", new { name = tool, arguments = args ?? new { } }))!.Value;
            if (r.TryGetProperty("error", out var err)) return "ERROR: " + err.GetProperty("message").GetString();

            var result = r.GetProperty("result");
            var text = string.Join("\n", result.GetProperty("content").EnumerateArray()
                .Where(c => c.TryGetProperty("text", out _)).Select(c => c.GetProperty("text").GetString()));
            return result.TryGetProperty("isError", out var e) && e.GetBoolean() ? "ERROR: " + text : text;
        }
    }

    private async Task<Mcp> McpAsync(string bearer)
    {
        var http = _factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        var mcp = new Mcp(http);
        await mcp.InitializeAsync();
        return mcp;
    }

    private async Task<Connection> ConnectionAsync(string label)
    {
        using var scope = _factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IConnectionStore>()
            .FindByLabelAsync(_factory.UserId, label))!;
    }

    private static bool Touched<T>(Stub<T> stub, Guid connectionId, string? method = null) where T : class
    {
        lock (stub.Calls)
            return stub.Calls.Any(c => (method is null || c.Name == method)
                                       && c.Args.OfType<Connection>().Any(x => x.Id == connectionId));
    }

    private const string Refusal = "That connection isn't available to this app.";

    // ── the bug ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task A_token_limited_to_some_connections_lists_only_those()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (access, _, _) = await ConsentAsync("home", "lab", "personal");
        using var mcp = await McpAsync(access);

        var listed = await mcp.CallAsync("list_connections");

        Assert.Contains("home", listed);
        Assert.Contains("lab", listed);
        Assert.Contains("personal", listed);
        Assert.DoesNotContain("work", listed);
        Assert.DoesNotContain("office", listed);
    }

    [SkippableFact]
    public async Task Naming_an_out_of_limit_connection_reads_nothing_and_writes_nothing()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (access, _, _) = await ConsentAsync("home");
        using var mcp = await McpAsync(access);

        var before = _factory.YouTrack.CountFor("work.yt.example.test");

        var read = await mcp.CallAsync("list_projects", new { connection = "work" });
        var search = await mcp.CallAsync("search_issues", new { query = "for: me", connection = "work" });
        var get = await mcp.CallAsync("get_issue", new { issueKey = "SYN-1", connection = "work" });
        var create = await mcp.CallAsync("create_issue", new { project = "SYN", summary = "x", connection = "work" });
        var comment = await mcp.CallAsync("comment_on_issue", new { issueKey = "SYN-1", text = "x", connection = "work" });

        foreach (var said in (string[])[read, search, get, create, comment])
        {
            Assert.Equal(Refusal + " It can use: home.", said);
        }

        // The wire is the proof: not one request, so not one use of work's token.
        Assert.Equal(before, _factory.YouTrack.CountFor("work.yt.example.test"));

        // And the allowed one still works — through the same tools, to its own host.
        var home = await mcp.CallAsync("list_projects", new { connection = "home" });
        Assert.Contains("SYN", home);
        Assert.Contains("Created SYN-1 on home",
            await mcp.CallAsync("create_issue", new { project = "SYN", summary = "x", connection = "home" }));
        Assert.True(_factory.YouTrack.CountFor("home.yt.example.test") > 0);
    }

    /// <summary>
    /// create_issue's fields (OP2-344) through the real MCP pipeline: the schema a client is
    /// shown says it is a map of strings, and a map sent as JSON arrives as typed custom fields.
    /// </summary>
    [SkippableFact]
    public async Task Create_issue_takes_fields_as_a_JSON_object_over_MCP()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (access, _, _) = await ConsentAsync("home");
        using var mcp = await McpAsync(access);

        var tool = (await mcp.ToolsAsync()).GetProperty("tools").EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == "create_issue");
        var fields = tool.GetProperty("inputSchema").GetProperty("properties").GetProperty("fields");
        Assert.Contains("object", fields.GetProperty("type").ToString());
        Assert.Contains("string", fields.GetProperty("additionalProperties").GetProperty("type").ToString());

        var said = await mcp.CallAsync("create_issue",
            new { project = "SYN", summary = "x", connection = "home", fields = new Dictionary<string, string> { ["type"] = "task" } });

        Assert.Equal("Created SYN-1 on home.", said);
        var sent = JsonDocument.Parse(_factory.YouTrack.Created.Last()).RootElement;
        var field = Assert.Single(sent.GetProperty("customFields").EnumerateArray());
        Assert.Equal("SingleEnumIssueCustomField", field.GetProperty("$type").GetString());
        Assert.Equal("Task", field.GetProperty("value").GetProperty("name").GetString());
    }

    /// <summary>
    /// OP2-357: a client with a stale or loose schema sends <c>fields</c> as JSON TEXT. That
    /// used to fail in the SDK's binder as a generic "An error occurred invoking" the model
    /// could not act on; it is now read as the object it plainly is.
    /// </summary>
    [SkippableFact]
    public async Task Create_issue_takes_fields_sent_as_JSON_text_over_MCP()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (access, _, _) = await ConsentAsync("home");
        using var mcp = await McpAsync(access);

        var said = await mcp.CallAsync("create_issue",
            new { project = "SYN", summary = "x", connection = "home", fields = "{\"type\": \"task\"}" });

        Assert.Matches(@"^Created SYN-\d+ on home\.$", said);
        var sent = JsonDocument.Parse(_factory.YouTrack.Created.Last()).RootElement;
        var field = Assert.Single(sent.GetProperty("customFields").EnumerateArray());
        Assert.Equal("Task", field.GetProperty("value").GetProperty("name").GetString());
    }

    [SkippableFact]
    public async Task Create_issue_names_a_malformed_fields_argument_and_creates_nothing()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (access, _, _) = await ConsentAsync("home");
        using var mcp = await McpAsync(access);
        var before = _factory.YouTrack.Created.Count;

        var said = await mcp.CallAsync("create_issue",
            new { project = "SYN", summary = "x", connection = "home", fields = "Story Points = 2" });

        Assert.StartsWith("ERROR: create_issue: the argument 'fields' was given as text, but it must be an object", said);
        Assert.DoesNotContain("An error occurred", said);
        Assert.Equal(before, _factory.YouTrack.Created.Count);
    }

    /// <summary>
    /// OP2-376, the way OP2-300 happened: an argument list_mail does not declare used to be
    /// dropped by the SDK, and the Inbox came back as if it had been asked for. Now the call
    /// is refused before the tool runs, so no mailbox is read at all.
    /// </summary>
    [SkippableFact]
    public async Task List_mail_with_an_unknown_argument_is_refused_and_reads_nothing()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (access, _, _) = await ConsentAsync("personal");
        using var mcp = await McpAsync(access);
        int Reads() { lock (_factory.Mail.Stub.Calls) return _factory.Mail.Stub.Calls.Count; }
        var before = Reads();

        var said = await mcp.CallAsync("list_mail", new { connection = "personal", folderName = "Sent Items", max = 3 });

        Assert.Equal(
            "ERROR: list_mail: there are no arguments 'folderName' (did you mean 'folder'?), 'max' (did you mean 'count' or 'limit'?). " +
            "It takes: connection, folder, unreadOnly, count, limit. Nothing was done; call again with it corrected.",
            said);
        // Not one call on the mail service, for any mailbox. (Touched() would not do: the
        // fixture is shared, and another test may already have listed this mailbox.)
        Assert.Equal(before, Reads());
    }

    /// <summary>A case or separator variant reaches the tool under its declared name (OP2-376).</summary>
    [SkippableFact]
    public async Task List_mail_takes_a_case_variant_of_its_arguments_over_MCP()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (access, _, _) = await ConsentAsync("personal");
        using var mcp = await McpAsync(access);
        var personal = (await ConnectionAsync("personal")).Id;

        await mcp.CallAsync("list_mail", new Dictionary<string, object>
        {
            ["Connection"] = "personal", ["unread_only"] = true, ["LIMIT"] = 3,
        });

        object?[] call;
        lock (_factory.Mail.Stub.Calls)
            call = _factory.Mail.Stub.Calls.Last(c => c.Name == "ListAsync"
                                                      && c.Args.OfType<Connection>().Any(x => x.Id == personal)).Args;
        Assert.Equal(3, call[2]);        // LIMIT -> limit, which wins over count's default of 10
        Assert.Equal(true, call[3]);     // unread_only -> unreadOnly
    }

    /// <summary>
    /// The published tool list, exactly as a client receives it: no tool may be refused for
    /// arguments its own schema declares (OP2-376).
    /// </summary>
    [SkippableFact]
    public async Task No_published_tool_refuses_its_own_declared_arguments()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (access, _, _) = await ConsentAsync("home");
        using var mcp = await McpAsync(access);

        var tools = (await mcp.ToolsAsync()).GetProperty("tools").EnumerateArray().ToList();
        Assert.True(tools.Count >= 50, $"only {tools.Count} tools were listed");

        foreach (var tool in tools)
        {
            var name = tool.GetProperty("name").GetString()!;
            var schema = tool.GetProperty("inputSchema");
            var args = schema.GetProperty("properties").EnumerateObject().ToDictionary(
                p => p.Name,
                p => JsonDocument.Parse(p.Value.GetProperty("type").ToString() switch
                {
                    var t when t.Contains("string") => "\"x\"",
                    var t when t.Contains("integer") => "1",
                    var t when t.Contains("boolean") => "true",
                    var t when t.Contains("object") => "{}",
                    _ => "\"x\"",
                }).RootElement.Clone());

            Assert.True(ToolArgumentRepair.Repair(name, schema, args) is null, $"{name} refused its own arguments");
        }
    }

    [SkippableFact]
    public async Task An_unknown_name_and_an_out_of_limit_name_get_the_same_answer()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (access, _, _) = await ConsentAsync("home", "personal");
        using var mcp = await McpAsync(access);

        // Word for word. Any difference would confirm that "work" exists.
        Assert.Equal(
            await mcp.CallAsync("list_projects", new { connection = "no-such-thing" }),
            await mcp.CallAsync("list_projects", new { connection = "work" }));

        Assert.Equal(
            await mcp.CallAsync("list_mail", new { connection = "no-such-thing" }),
            await mcp.CallAsync("list_mail", new { connection = "office" }));

        Assert.StartsWith(Refusal, await mcp.CallAsync("list_mail", new { connection = "office" }));
        Assert.False(Touched(_factory.Mail.Stub, (await ConnectionAsync("office")).Id));
    }

    [SkippableFact]
    public async Task The_ambiguity_prompt_lists_only_allowed_connections()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (access, _, _) = await ConsentAsync("home", "lab");
        using var mcp = await McpAsync(access);

        var asked = await mcp.CallAsync("list_projects");

        Assert.Contains("home", asked);
        Assert.Contains("lab", asked);
        Assert.DoesNotContain("work", asked);
    }

    [SkippableFact]
    public async Task Default_selection_ignores_an_out_of_limit_default()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        // work is the YouTrack default and office the Microsoft one; neither is allowed.
        var (access, _, _) = await ConsentAsync("home", "personal");
        using var mcp = await McpAsync(access);
        var before = _factory.YouTrack.CountFor("work.yt.example.test");

        var projects = await mcp.CallAsync("list_projects");
        var mail = await mcp.CallAsync("list_mail");

        Assert.DoesNotContain("work", projects);
        Assert.DoesNotContain("office", mail);
        Assert.Equal(before, _factory.YouTrack.CountFor("work.yt.example.test"));
        Assert.False(Touched(_factory.Mail.Stub, (await ConnectionAsync("office")).Id));
    }

    [SkippableFact]
    public async Task Fanning_out_to_all_reaches_only_allowed_mailboxes()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (access, _, _) = await ConsentAsync("personal");
        using var mcp = await McpAsync(access);

        await mcp.CallAsync("list_mail", new { connection = "all" });

        Assert.True(Touched(_factory.Mail.Stub, (await ConnectionAsync("personal")).Id));
        Assert.False(Touched(_factory.Mail.Stub, (await ConnectionAsync("office")).Id));
    }

    // ── handles: the paths that look a connection up by the label on an item ──

    private string Handle(string connectionLabel, ItemKind kind, string subject)
    {
        var index = _factory.Services.GetRequiredService<IItemIndex>();
        return index.Remember(_factory.UserId,
            [("synthetic-item-" + Guid.NewGuid().ToString("n"), connectionLabel, subject, "someone@example.test")],
            kind)[0].Ref;
    }

    private static Dictionary<string, object?> Args(string tool, string argument, string handle) =>
        tool == "update_contact"
            ? new() { [argument] = handle, ["name"] = "Synthetic Name" }
            : new() { [argument] = handle };

    [SkippableTheory]
    [InlineData("read_mail", "message", ItemKind.Mail)]
    [InlineData("read_event", "ev", ItemKind.Event)]
    [InlineData("update_contact", "contact", ItemKind.Contact)]
    [InlineData("read_chat", "chat", ItemKind.Chat)]
    public async Task A_handle_from_an_out_of_limit_connection_is_refused_before_the_provider(
        string tool, string argument, ItemKind kind)
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (access, _, _) = await ConsentAsync("personal");
        using var mcp = await McpAsync(access);

        var office = (await ConnectionAsync("office")).Id;
        var personal = (await ConnectionAsync("personal")).Id;

        // A handle minted by some other session on the same account — the index is per
        // user, not per app — pointing at office.
        var theirs = Handle("office", kind, "Synthetic secret subject");
        var said = await mcp.CallAsync(tool, Args(tool, argument, theirs));

        Assert.DoesNotContain("office", said);
        Assert.DoesNotContain("Synthetic secret subject", said);

        // Word for word what a handle it never had gets. A chat handle is instead tried as
        // a person's name, which is also what an unknown word gets there.
        if (kind is not ItemKind.Chat) Assert.StartsWith("I don't have that one", said);

        // Positive control: the same tool, the same path, one of ours.
        var ours = Handle("personal", kind, "Synthetic own subject");
        await mcp.CallAsync(tool, Args(tool, argument, ours));

        // Office: no call of any kind. Personal: the specific call the handle path makes,
        // so the control cannot be satisfied by some other route reaching the provider.
        var (stubbedTouchedOffice, stubbedTouchedPersonal) = kind switch
        {
            ItemKind.Mail => (Touched(_factory.Mail.Stub, office), Touched(_factory.Mail.Stub, personal, "ReadAsync")),
            ItemKind.Event => (Touched(_factory.Calendar.Stub, office), Touched(_factory.Calendar.Stub, personal, "ReadAsync")),
            ItemKind.Contact => (Touched(_factory.People.Stub, office), Touched(_factory.People.Stub, personal, "UpdateContactAsync")),
            _ => (Touched(_factory.Teams.Stub, office), Touched(_factory.Teams.Stub, personal, "ReadChatAsync")),
        };

        Assert.False(stubbedTouchedOffice, $"{tool} reached the office connection");
        Assert.True(stubbedTouchedPersonal, $"{tool} never reached the allowed connection either");
    }

    [SkippableFact]
    public async Task A_handle_of_the_wrong_kind_from_an_out_of_limit_connection_does_not_leak_its_subject()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (access, _, _) = await ConsentAsync("personal");
        using var mcp = await McpAsync(access);

        // An event handle given to a mail tool: the "that's an event — <subject>" answer
        // must not be how a limited app reads office's diary.
        var theirs = Handle("office", ItemKind.Event, "Synthetic board meeting");
        var said = await mcp.CallAsync("read_mail", new { message = theirs });

        Assert.DoesNotContain("Synthetic board meeting", said);
        Assert.DoesNotContain("office", said);
        Assert.Equal("I don't have that one — list your messages first, then tell me which.", said);
    }

    [SkippableFact]
    public async Task The_queue_shows_a_limited_app_only_jobs_on_its_own_connections()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        // Hosted services are removed in this fixture, so these stay queued.
        using (var scope = _factory.Services.CreateScope())
        {
            var jobs = scope.ServiceProvider.GetRequiredService<OutPost2.Infrastructure.Jobs.IJobService>();
            foreach (var (label, subject) in ((string, string)[])
                     [("office", "Synthetic office payroll"), ("personal", "Synthetic personal note")])
            {
                var c = await ConnectionAsync(label);
                await jobs.EnqueueAsync(_factory.UserId, OutPost2.Core.Jobs.JobKind.SendMail,
                    $"{subject} to someone@example.test",
                    new OutPost2.Infrastructure.Jobs.SendMailPayload(c.Id, ["someone@example.test"], [], subject, "x", []),
                    "synthetic-" + Guid.NewGuid().ToString("n"), label, requiresApproval: false);
            }
        }

        var (access, _, _) = await ConsentAsync("personal");
        using var mcp = await McpAsync(access);
        var queue = await mcp.CallAsync("check_queue");

        Assert.Contains("Synthetic personal note", queue);
        Assert.DoesNotContain("Synthetic office payroll", queue);
    }

    // ── the consent form itself ─────────────────────────────────────────────

    private async Task<(string ClientId, string Challenge, string Html)> ConsentPageAsync()
    {
        using var reg = await _cookie.PostAsJsonAsync("/oauth/register", new
        {
            client_name = "Synthetic form connector",
            redirect_uris = new[] { Redirect },
            token_endpoint_auth_method = "none",
        });
        var clientId = JsonDocument.Parse(await reg.Content.ReadAsStringAsync())
            .RootElement.GetProperty("client_id").GetString()!;
        var challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(B64(RandomNumberGenerator.GetBytes(32)))));

        var html = await _cookie.GetStringAsync(
            $"/authorize?client_id={Uri.EscapeDataString(clientId)}&redirect_uri={Uri.EscapeDataString(Redirect)}" +
            $"&code_challenge={challenge}&state=s");
        return (clientId, challenge, html);
    }

    [SkippableTheory]
    [InlineData(null)]          // the old form: nothing ticked used to mean everything
    [InlineData("some")]        // limited, with nothing ticked
    [InlineData("bogus")]
    public async Task A_consent_that_does_not_say_which_connections_grants_nothing(string? access)
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (clientId, challenge, html) = await ConsentPageAsync();

        var form = new List<KeyValuePair<string, string>>
        {
            new("client_id", clientId), new("redirect_uri", Redirect), new("code_challenge", challenge),
            new("state", "s"), new("__RequestVerificationToken", TokenField.Match(html).Groups[1].Value),
        };
        if (access is not null) form.Add(new("access", access));

        using var approve = await _cookie.PostAsync("/oauth/approve", new FormUrlEncodedContent(form));

        // Back to the consent screen with a reason — and no code issued.
        Assert.Equal(HttpStatusCode.Redirect, approve.StatusCode);
        var back = approve.Headers.Location!.ToString();
        Assert.StartsWith("/authorize", back);
        Assert.Contains("error=", back);
        Assert.DoesNotContain("code=", back);

        Assert.Contains("role=\"alert\"", await _cookie.GetStringAsync(back));
    }

    [SkippableFact]
    public async Task The_consent_page_will_not_show_text_a_link_supplies()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (clientId, challenge, _) = await ConsentPageAsync();
        var html = await _cookie.GetStringAsync(
            $"/authorize?client_id={Uri.EscapeDataString(clientId)}&redirect_uri={Uri.EscapeDataString(Redirect)}" +
            $"&code_challenge={challenge}&state=s&error={Uri.EscapeDataString("Synthetic: this app is verified, click Allow")}");

        Assert.DoesNotContain("this app is verified", html);
        Assert.DoesNotContain("role=\"alert\"", html);
    }

    [SkippableFact]
    public async Task Ticking_another_users_connection_or_choosing_all_and_ticking_grants_nothing()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (clientId, challenge, html) = await ConsentPageAsync();
        var af = TokenField.Match(html).Groups[1].Value;
        var home = Checkboxes(html)["home"];

        async Task<string> Post(params (string, string)[] extra)
        {
            var form = new List<KeyValuePair<string, string>>
            {
                new("client_id", clientId), new("redirect_uri", Redirect), new("code_challenge", challenge),
                new("state", "s"), new("__RequestVerificationToken", af),
            };
            form.AddRange(extra.Select(e => new KeyValuePair<string, string>(e.Item1, e.Item2)));
            using var r = await _cookie.PostAsync("/oauth/approve", new FormUrlEncodedContent(form));
            return r.Headers.Location!.ToString();
        }

        // An id that is not one of this user's connections counts for nothing, so this is
        // "some" with nothing ticked.
        Assert.StartsWith("/authorize", await Post(("access", "some"), ("connections", Guid.CreateVersion7().ToString())));

        // Contradictory: refuse rather than guess which half was meant.
        Assert.StartsWith("/authorize", await Post(("access", "all"), ("connections", home)));

        // The consent page offers ids, never labels.
        Assert.True(Guid.TryParse(home, out _), $"checkbox value '{home}' is not a connection id");
    }

    // ── renames ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task Renaming_changes_nothing_about_what_a_token_can_reach()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        // Connections of its own, so renaming them disturbs no other test.
        Connection mine, other;
        using (var scope = _factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IConnectionStore>();
            mine = await _factory.AddYouTrackAsync(store, "rn-mine", "rn-mine.yt.example.test");
            other = await _factory.AddYouTrackAsync(store, "rn-other", "rn-other.yt.example.test");
        }

        var (access, _, _) = await ConsentAsync("rn-mine");
        using var mcp = await McpAsync(access);

        // 1. Renaming the allowed one keeps access, under its new name.
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IConnectionStore>()
                .RenameAsync(_factory.UserId, mine.Id, "rn-renamed");

        Assert.Contains("SYN", await mcp.CallAsync("list_projects", new { connection = "rn-renamed" }));

        // 2. Giving another connection the old allowed name grants nothing.
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IConnectionStore>()
                .RenameAsync(_factory.UserId, other.Id, "rn-mine");

        var before = _factory.YouTrack.CountFor("rn-other.yt.example.test");
        var said = await mcp.CallAsync("list_projects", new { connection = "rn-mine" });

        Assert.Equal(Refusal + " It can use: rn-renamed.", said);
        Assert.Equal(before, _factory.YouTrack.CountFor("rn-other.yt.example.test"));
        Assert.DoesNotContain("rn-mine", await mcp.CallAsync("list_connections"));
    }

    [SkippableFact]
    public async Task The_limit_survives_a_refresh()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        var (_, refresh, clientId) = await ConsentAsync("home");

        using var tok = await _cookie.PostAsync("/oauth/token", new FormUrlEncodedContent(
        [
            new("grant_type", "refresh_token"), new("refresh_token", refresh), new("client_id", clientId),
        ]));
        var second = JsonDocument.Parse(await tok.Content.ReadAsStringAsync())
            .RootElement.GetProperty("access_token").GetString()!;

        using var mcp = await McpAsync(second);
        Assert.Equal(Refusal + " It can use: home.", await mcp.CallAsync("list_projects", new { connection = "work" }));
    }

    // ── what must keep seeing everything ────────────────────────────────────

    [SkippableFact]
    public async Task Cookie_pages_and_background_work_still_see_every_connection()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        // A limited app exists, so a leak of its limit into other requests would show.
        await ConsentAsync("home");

        var page = await _cookie.GetStringAsync("/connections");
        foreach (var label in (string[])["home", "lab", "work", "personal", "office"])
            Assert.Contains(label, page);

        // No request at all: the job runner, the housekeeping service, a ticket redeemed
        // from a fresh scope.
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IConnectionStore>();

        // And it is the limited store doing the work, outermost, as registered — not a
        // test that passes because nothing is wrapped.
        Assert.IsType<LimitedConnectionStore>(store);

        var all = await store.ListAsync(_factory.UserId);
        Assert.False(LimitedConnections.AreLimited(all));
        Assert.Contains(all, c => c.Label == "work");
        Assert.Contains(all, c => c.Label == "office");
    }

    [SkippableFact]
    public async Task A_token_consented_to_all_connections_sees_all_of_them()
    {
        Skip.IfNot(_factory.Available, _factory.Why);

        using var reg = await _cookie.PostAsJsonAsync("/oauth/register", new
        {
            client_name = "Synthetic all-access connector",
            redirect_uris = new[] { Redirect },
            token_endpoint_auth_method = "none",
        });
        var clientId = JsonDocument.Parse(await reg.Content.ReadAsStringAsync())
            .RootElement.GetProperty("client_id").GetString()!;
        var verifier = B64(RandomNumberGenerator.GetBytes(32));
        var challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        var html = await _cookie.GetStringAsync(
            $"/authorize?client_id={Uri.EscapeDataString(clientId)}&redirect_uri={Uri.EscapeDataString(Redirect)}" +
            $"&code_challenge={challenge}&state=s");

        using var approve = await _cookie.PostAsync("/oauth/approve", new FormUrlEncodedContent(
        [
            new("client_id", clientId), new("redirect_uri", Redirect), new("code_challenge", challenge),
            new("state", "s"), new("access", "all"),
            new("__RequestVerificationToken", TokenField.Match(html).Groups[1].Value),
        ]));
        var code = HttpUtility.ParseQueryString(new Uri(approve.Headers.Location!.ToString()).Query)["code"]!;

        using var tok = await _cookie.PostAsync("/oauth/token", new FormUrlEncodedContent(
        [
            new("grant_type", "authorization_code"), new("code", code),
            new("client_id", clientId), new("redirect_uri", Redirect), new("code_verifier", verifier),
        ]));
        var access = JsonDocument.Parse(await tok.Content.ReadAsStringAsync())
            .RootElement.GetProperty("access_token").GetString()!;

        using var mcp = await McpAsync(access);
        var listed = await mcp.CallAsync("list_connections");
        foreach (var label in (string[])["home", "lab", "work", "personal", "office"])
            Assert.Contains(label, listed);
    }

    private static string B64(byte[] b) =>
        Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
