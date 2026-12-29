using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OutPost2.Core.Connections;
using OutPost2.Core.Files;
using OutPost2.Infrastructure.Connections;
using OutPost2.Infrastructure.Data;
using OutPost2.Infrastructure.Files;
using OutPost2.Infrastructure.Issues;
using OutPost2.Infrastructure.Jobs;
using OutPost2.Infrastructure.Mail;
using OutPost2.Web.Files;

namespace OutPost2.Tests.Files;

/// <summary>
/// One-use download links for YouTrack attachments (OP2-307), through the real
/// <c>GET /files/attachment/{token}</c> endpoint and the real ticket table.
/// <para>
/// The endpoint is the part the service tests cannot see — the mail version of this shipped
/// once refusing every connection it was meant to serve, because nothing crossed it. So
/// these mint real tickets in their own database and redeem them over HTTP, with the
/// providers faked. Every value is invented.
/// </para>
/// </summary>
[Collection("database")]
public sealed class IssueAttachmentDownloadTests(IssueAttachmentDownloadTests.Database database)
    : IAsyncLifetime, IClassFixture<IssueAttachmentDownloadTests.Database>
{
    /// <summary>
    /// One database for the class, created and migrated once: each test has its own user,
    /// and every query here is scoped to it.
    /// </summary>
    public sealed class Database : IAsyncLifetime
    {
        private const string Admin = "Host=localhost;Port=5435;Database=postgres;Username=outpost2;Password=outpost2-dev";
        private readonly string _name = "op2_iad_" + Guid.NewGuid().ToString("n")[..12];
        public string ConnectionString => Admin.Replace("Database=postgres", $"Database={_name}");
        public string? Unavailable { get; private set; }

        public async Task InitializeAsync()
        {
            try
            {
                await using (var a = new OutPostDbContext(new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Admin).Options))
                    await a.Database.ExecuteSqlRawAsync($"CREATE DATABASE {_name}");
                await using var db = new OutPostDbContext(
                    new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(ConnectionString).Options);
                await db.Database.MigrateAsync();
            }
            catch (Exception ex) { Unavailable = "Postgres unavailable: " + ex.Message; }
        }

        public async Task DisposeAsync()
        {
            try
            {
                await using var a = new OutPostDbContext(new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Admin).Options);
                await a.Database.ExecuteSqlRawAsync($"DROP DATABASE IF EXISTS {_name} WITH (FORCE)");
            }
            catch { /* nothing was created */ }
        }
    }

    private string Db => database.ConnectionString;

    private readonly Guid _user = Guid.CreateVersion7();
    private Connection _yt = null!;
    private Connection _mail = null!;
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private bool _ready;
    private string _why = "";

    /// <summary>What the fake YouTrack hands over, by attachment id.</summary>
    private readonly Dictionary<string, IssueAttachmentFile> _files = new();
    private readonly List<(Guid Connection, string IssueKey, string AttachmentId)> _opened = [];
    private int _mailOpened;

    public async Task InitializeAsync()
    {
        if (database.Unavailable is { } why) { _why = why; return; }

        _yt = Conn("lab", ProviderKind.YouTrack, "https://yt.example.test");
        _mail = Conn("work", ProviderKind.Microsoft, "tenant");

        var (store, _) = Stub<IConnectionStore>.Create(new()
        {
            ["GetAsync"] = args => Task.FromResult(new[] { _yt, _mail }.FirstOrDefault(c =>
                c.UserId == (Guid)args[0]! && c.Id == (Guid)args[1]!)),
        });
        var (youtrack, _) = Stub<IYouTrackService>.Create(new()
        {
            ["OpenIssueAttachmentAsync"] = args =>
            {
                var c = (Connection)args[0]!;
                var id = (string)args[2]!;
                lock (_opened) _opened.Add((c.Id, (string)args[1]!, id));
                return Task.FromResult(_files.GetValueOrDefault(id));
            },
        });
        var (mail, _) = Stub<IMailService>.Create(new()
        {
            ["OpenAttachmentAsync"] = _ =>
            {
                Interlocked.Increment(ref _mailOpened);
                return Task.FromResult<Stream?>(new MemoryStream("%PDF-1.4 synthetic"u8.ToArray()));
            },
        });

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization();
        builder.Services.AddDbContext<OutPostDbContext>(o => o.UseNpgsql(Db));
        builder.Services.AddScoped<IDownloadTicketService, DownloadTicketService>();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(youtrack);
        builder.Services.AddSingleton(mail);

        // Mapped alongside, never called here; registered so the endpoints can bind.
        builder.Services.AddSingleton(Stub<IUploadTicketService>.Create(new()).Proxy);
        builder.Services.AddSingleton(Stub<IStagingService>.Create(new()).Proxy);
        builder.Services.AddSingleton(Stub<IJobService>.Create(new()).Proxy);

        _app = builder.Build();
        _app.MapFileEndpoints();
        await _app.StartAsync();
        _http = _app.GetTestClient();
        _ready = true;
    }

    public async Task DisposeAsync()
    {
        _http?.Dispose();
        if (_app is not null) await _app.DisposeAsync();
    }

    private OutPostDbContext Context() => new(new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Db).Options);

    private Connection Conn(string label, ProviderKind provider, string instance)
    {
        var c = new Connection
        {
            UserId = _user, Label = label, Provider = provider, Instance = instance,
            AuthKind = provider == ProviderKind.YouTrack ? AuthKind.PersonalAccessToken : AuthKind.OAuth2,
            SealedCredential = "sealed", State = ConnectionState.Active,
        };
        foreach (var name in CapabilityCatalog.DeclaredFor(provider))
            c.Capabilities.Add(new Capability { Name = name, Granted = true, Enabled = true });
        return c;
    }

    private async Task<string> MintIssueAsync(string id, string fileName, byte[] bytes, string mime)
    {
        _files[id] = new IssueAttachmentFile(fileName, mime, bytes);
        await using var db = Context();
        var svc = new DownloadTicketService(db, NullLogger<DownloadTicketService>.Instance);
        return (await svc.MintForIssueAsync(_user, _yt.Id, "OP2-900", [new DownloadRequest(id, fileName, bytes.Length)]))[0].Token;
    }

    private async Task<string> MintMailAsync()
    {
        await using var db = Context();
        var svc = new DownloadTicketService(db, NullLogger<DownloadTicketService>.Instance);
        return (await svc.MintAsync(_user, _mail.Id, "msg-1", [new DownloadRequest("att-1", "invoice.pdf", 18)]))[0].Token;
    }

    private Task<HttpResponseMessage> Get(string token) =>
        _http.GetAsync($"/files/attachment/{Uri.EscapeDataString(token)}");

    // ── the guarantees ──────────────────────────────────────────────────────

    [SkippableFact]
    public async Task An_issue_ticket_serves_the_original_once()
    {
        Skip.IfNot(_ready, _why);
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        var token = await MintIssueAsync("12-1", "login-screen.png", png, "image/png");

        using var first = await Get(token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(png, await first.Content.ReadAsByteArrayAsync());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant(),
            first.Headers.GetValues("X-Content-SHA256").Single());
        Assert.Equal((_yt.Id, "OP2-900", "12-1"), _opened.Single());

        using var second = await Get(token);
        Assert.Equal(HttpStatusCode.Forbidden, second.StatusCode);
        Assert.Single(_opened);
    }

    [SkippableTheory]
    [InlineData("page.html", "text/html", "<html><script>alert(document.cookie)</script></html>")]
    [InlineData("logo.svg", "image/svg+xml", "<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"/>")]
    [InlineData("login-screen.png", "image/png", "not really a png")]
    [InlineData("notes.txt", "text/plain", "plain")]
    public async Task Every_issue_attachment_is_a_download_never_rendered(string name, string mime, string body)
    {
        Skip.IfNot(_ready, _why);
        var token = await MintIssueAsync("12-2", name, Encoding.UTF8.GetBytes(body), mime);

        using var r = await Get(token);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("attachment", r.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(name, r.Content.Headers.ContentDisposition?.FileNameStar ?? r.Content.Headers.ContentDisposition?.FileName);

        // Never the uploader's type: that is what would make a browser render it.
        Assert.Equal("application/octet-stream", r.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("sandbox", r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("no-store", r.Headers.CacheControl!.ToString());
    }

    [SkippableFact]
    public async Task A_ticket_is_refused_once_the_connection_loses_issues_read()
    {
        Skip.IfNot(_ready, _why);
        var token = await MintIssueAsync("12-3", "spec.pdf", "%PDF"u8.ToArray(), "application/pdf");

        // Switched off between minting and use — inside the fifteen minutes.
        _yt.Capabilities.Single(c => c.Name == Capabilities.IssuesRead).Enabled = false;
        try
        {
            using var r = await Get(token);

            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            Assert.Empty(_opened);
        }
        finally { _yt.Capabilities.Single(c => c.Name == Capabilities.IssuesRead).Enabled = true; }

        // And spent: switching it back on does not revive the link.
        using var again = await Get(token);
        Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
    }

    [SkippableFact]
    public async Task A_ticket_is_refused_when_the_connection_is_suspended()
    {
        Skip.IfNot(_ready, _why);
        var token = await MintIssueAsync("12-4", "a.png", [1], "image/png");
        var was = _yt.State;
        _yt.State = Enum.GetValues<ConnectionState>().First(s => s is not (ConnectionState.Active or ConnectionState.Consented));
        try
        {
            using var r = await Get(token);
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            Assert.Empty(_opened);
        }
        finally { _yt.State = was; }
    }

    [SkippableFact]
    public async Task Mail_read_does_not_open_an_issue_ticket()
    {
        Skip.IfNot(_ready, _why);

        // A ticket pointing at the mail connection, as if for an issue: the capability that
        // matters is issues.read on a YouTrack connection, and mail.read is not it.
        await using (var db = Context())
        {
            var svc = new DownloadTicketService(db, NullLogger<DownloadTicketService>.Instance);
            var token = (await svc.MintForIssueAsync(_user, _mail.Id, "OP2-900", [new DownloadRequest("12-5", "a.png", 1)]))[0].Token;

            using var r = await Get(token);
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }
        Assert.Empty(_opened);
    }

    [SkippableFact]
    public async Task An_attachment_that_has_gone_is_a_404_and_the_link_is_spent()
    {
        Skip.IfNot(_ready, _why);
        var token = await MintIssueAsync("12-6", "gone.png", [1], "image/png");
        _files.Remove("12-6");

        using var r = await Get(token);
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);

        using var again = await Get(token);
        Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
    }

    [SkippableFact]
    public async Task A_refused_fetch_is_explained_without_naming_the_token()
    {
        Skip.IfNot(_ready, _why);
        var token = await MintIssueAsync("12-7", "a.png", [1], "image/png");
        _files.Remove("12-7");

        using var r = await Get(token);
        var body = await r.Content.ReadAsStringAsync();

        Assert.DoesNotContain(token, body);
    }

    // ── mail is unaffected ──────────────────────────────────────────────────

    [SkippableFact]
    public async Task A_mail_ticket_still_serves_once_as_before()
    {
        Skip.IfNot(_ready, _why);
        var token = await MintMailAsync();

        using var r = await Get(token);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("%PDF-1.4 synthetic", await r.Content.ReadAsStringAsync());
        Assert.Equal("attachment", r.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(1, _mailOpened);
        Assert.Empty(_opened);

        using var again = await Get(token);
        Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
    }

    [SkippableFact]
    public async Task A_mail_ticket_is_still_refused_without_mail_read()
    {
        Skip.IfNot(_ready, _why);
        var token = await MintMailAsync();
        _mail.Capabilities.Single(c => c.Name == Capabilities.MailRead).Enabled = false;
        try
        {
            using var r = await Get(token);
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            Assert.Equal(0, _mailOpened);
        }
        finally { _mail.Capabilities.Single(c => c.Name == Capabilities.MailRead).Enabled = true; }
    }

    [SkippableFact]
    public async Task A_mail_ticket_minted_the_old_way_reads_as_mail()
    {
        Skip.IfNot(_ready, _why);
        await MintMailAsync();

        await using var db = Context();
        var stored = await db.DownloadTickets.AsNoTracking().SingleAsync(t => t.UserId == _user);
        Assert.Equal(DownloadSource.Mail, stored.Source);
        Assert.Null(stored.IssueKey);
        Assert.Equal("msg-1", stored.MessageId);
    }

    // ── the table ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task Issue_tickets_share_the_outstanding_cap_with_mail()
    {
        Skip.IfNot(_ready, _why);
        await using var db = Context();
        var svc = new DownloadTicketService(db, NullLogger<DownloadTicketService>.Instance);
        await svc.MintAsync(_user, _mail.Id, "msg-1",
            Enumerable.Range(0, DownloadTicket.MaxOutstanding).Select(i => new DownloadRequest($"a{i}", $"f{i}.pdf", 1)).ToList());

        await Assert.ThrowsAsync<TooManyTicketsException>(() =>
            svc.MintForIssueAsync(_user, _yt.Id, "OP2-900", [new DownloadRequest("12-1", "a.png", 1)]));
    }

    [SkippableFact]
    public async Task The_token_is_stored_only_as_a_hash()
    {
        Skip.IfNot(_ready, _why);
        var token = await MintIssueAsync("12-8", "a.png", [1], "image/png");

        await using var db = Context();
        var stored = await db.DownloadTickets.AsNoTracking().SingleAsync(t => t.UserId == _user);
        Assert.DoesNotContain(token, stored.TokenHash);
        Assert.Equal("OP2-900", stored.IssueKey);
        Assert.Null(stored.MessageId);
        Assert.Equal(DownloadSource.IssueAttachment, stored.Source);
    }

    [SkippableTheory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_ticket_naming_both_or_neither_cannot_be_stored(bool message, bool issue)
    {
        Skip.IfNot(_ready, _why);
        await using var db = Context();
        db.DownloadTickets.Add(new DownloadTicket
        {
            TokenHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            UserId = _user, ConnectionId = _yt.Id,
            MessageId = message ? "msg-1" : null, IssueKey = issue ? "OP2-900" : null,
            AttachmentId = "12-1", FileName = "a.png", SizeBytes = 1,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15),
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [SkippableFact]
    public async Task Racing_the_same_issue_token_serves_it_once()
    {
        Skip.IfNot(_ready, _why);
        var token = await MintIssueAsync("12-9", "a.png", [1, 2, 3], "image/png");

        var results = await Task.WhenAll(Get(token), Get(token));

        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        foreach (var r in results) r.Dispose();
    }
}
