using System.Net;
using System.Security.Claims;
using System.Text;
using System.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Net.Http.Headers;
using OutPost2.Core.Connections;
using OutPost2.Core.Files;
using OutPost2.Infrastructure.Connections;
using OutPost2.Infrastructure.Files;
using OutPost2.Infrastructure.Issues;
using OutPost2.Web.Mcp;

namespace OutPost2.Tests.Issues;

/// <summary>
/// attach_to_issue (OP2-307) against a YouTrack that exists only in this file. Nothing here
/// touches a real tracker: attaching is a write, and a test that attached to the real OP2
/// project would leave a file on it every run.
/// <para>
/// What is pinned is the wire format of both upload forms, and the rules: every file reported
/// on its own, nothing called attached that YouTrack did not accept, unknown names refused
/// before anything is sent, YouTrack's size limit said plainly, and a lost answer looked
/// for — a few times, without sleeping here — and never followed by a second send.
/// </para>
/// </summary>
public sealed class AttachToIssueTests
{
    // Synthetic, and shaped nothing like a real YouTrack token (CLAUDE.md: fixtures that look
    // real are how a real one got committed).
    private const string Token = "synthetic-yt-credential-for-tests";
    private const string Instance = "https://yt.example.test";

    // ── a YouTrack that is a function ───────────────────────────────────────

    private sealed record Req(
        HttpMethod Method, string Path, System.Collections.Specialized.NameValueCollection Query,
        string? ContentType, byte[] Body, string? Authorization);

    private sealed class Tracker(Func<Req, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Req> Requests { get; } = [];

        /// <summary>Every wait the service asked for after a lost answer. Recorded, never slept.</summary>
        public List<TimeSpan> Waits { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var body = r.Content is null ? [] : await r.Content.ReadAsByteArrayAsync(ct);
            var req = new Req(r.Method, r.RequestUri!.AbsolutePath, HttpUtility.ParseQueryString(r.RequestUri.Query),
                r.Content?.Headers.ContentType?.ToString(), body, r.Headers.Authorization?.ToString());
            lock (Requests) Requests.Add(req);
            return respond(req);
        }

        public List<Req> Posts(string pathEnd) =>
            Requests.Where(x => x.Method == HttpMethod.Post && x.Path.EndsWith(pathEnd)).ToList();
    }

    private sealed class OneClient(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Lost() =>
        throw new TaskCanceledException("simulated timeout", new TimeoutException());

    private static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

    private static readonly DateTimeOffset StagedAt = DateTimeOffset.UtcNow.AddMinutes(-2);

    private static Connection Conn(bool canWrite = true)
    {
        var c = new Connection
        {
            UserId = Guid.Empty, Label = "lab", Provider = ProviderKind.YouTrack, Instance = Instance,
            AuthKind = AuthKind.PersonalAccessToken, SealedCredential = "sealed", State = ConnectionState.Active,
            IsDefaultForProvider = true,
        };
        foreach (var name in CapabilityCatalog.DeclaredFor(ProviderKind.YouTrack))
            c.Capabilities.Add(new Capability
            {
                Name = name, Granted = true, Enabled = name != Capabilities.IssuesWrite || canWrite,
            });
        return c;
    }

    private static IConnectionStore Store(Connection c)
    {
        var (store, _) = Stub<IConnectionStore>.Create(new()
        {
            ["ListAsync"] = _ => Task.FromResult<IReadOnlyList<Connection>>([c]),
            ["GetCredentialAsync"] = _ => Task.FromResult<string?>(Token),
            ["TouchAsync"] = _ => Task.CompletedTask,
        });
        return store;
    }

    /// <summary>Three looks after a lost answer, as in production, but waited instantly.</summary>
    private static readonly TimeSpan[] Checks = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(12)];

    private static YouTrackService NewService(Tracker http) =>
        new(new OneClient(http), Store(Conn()), NullLogger<YouTrackService>.Instance)
        {
            LostAnswerChecks = Checks,
            Wait = (d, _) => { lock (http.Waits) http.Waits.Add(d); return Task.CompletedTask; },
        };

    private static (YouTrackService Service, Tracker Http) Service(Func<Req, HttpResponseMessage> respond)
    {
        var http = new Tracker(respond);
        return (NewService(http), http);
    }

    private static AttachmentToSend File(string name, int size, string type = "image/png", DateTimeOffset? staged = null)
    {
        var bytes = Enumerable.Range(0, size).Select(i => (byte)(i * 31 + name.Length)).ToArray();
        return new AttachmentToSend(name, type, size, staged ?? StagedAt,
            _ => Task.FromResult<Stream>(new MemoryStream(bytes)));
    }

    private static byte[] BytesOf(AttachmentToSend f) => ((MemoryStream)f.Open(default).Result).ToArray();

    /// <summary>
    /// A tracker with issue OP2-14 on it and whatever attachments the test adds. Every upload
    /// that is answered is remembered, so the listing after it shows it — the behaviour the
    /// check-before-retry depends on.
    /// </summary>
    private sealed class FakeYouTrack
    {
        /// <summary>The token's own user, as /api/users/me reports it.</summary>
        public const string Me = "1-7";

        public List<(string Id, string Name, long Size, long Created, string? Comment)> Attachments { get; } = [];
        public List<(string Id, string Text, long Created, string Author)> Comments { get; } = [];
        public long? Limit { get; set; } = 10 * 1024 * 1024;
        public Func<Req, int, HttpResponseMessage?>? OnUpload { get; set; }
        public Func<Req, int, HttpResponseMessage?>? OnComment { get; set; }
        public Func<Req, HttpResponseMessage?>? OnIssue { get; set; }
        public Func<string, string>? Rename { get; set; }

        /// <summary>
        /// For an upload or comment whose answer is lost: how many looks it takes before it
        /// shows up. 0 is "already there at the first look"; YouTrack still processing an
        /// upload a gateway gave up on is 2 or 3.
        /// </summary>
        public int RevealAfterLooks { get; set; }

        /// <summary>YouTrack will not say who the token is.</summary>
        public bool MeFails { get; set; }

        private readonly List<((string Id, string Name, long Size, long Created, string? Comment) A, int Left)> _pendingFiles = [];
        private readonly List<((string Id, string Text, long Created, string Author) C, int Left)> _pendingComments = [];
        private int _uploads, _comments, _ids = 100;

        private void Look<T>(List<(T Item, int Left)> pending, List<T> into)
        {
            for (var k = pending.Count - 1; k >= 0; k--)
            {
                var (item, left) = pending[k];
                if (left <= 1) { into.Add(item); pending.RemoveAt(k); }
                else pending[k] = (item, left - 1);
            }
        }

        public HttpResponseMessage Respond(Req r)
        {
            if (r.Method == HttpMethod.Get && r.Path == "/api/admin/globalSettings")
                return Limit is { } l
                    ? Json($$"""{"systemSettings":{"maxUploadFileSize":{{l}},"$type":"SystemSettings"},"$type":"GlobalSettings"}""")
                    : Json("""{"error":"Forbidden","error_description":"Not allowed"}""", HttpStatusCode.Forbidden);

            if (r.Method == HttpMethod.Get && r.Path == "/api/users/me")
                return MeFails
                    ? Json("""{"error":"Forbidden"}""", HttpStatusCode.Forbidden)
                    : Json($$"""{"id":"{{Me}}","login":"tester","$type":"Me"}""");

            if (r.Method == HttpMethod.Get && r.Path == "/api/issues/OP2-14")
            {
                if (OnIssue?.Invoke(r) is { } custom) return custom;
                Look(_pendingComments, Comments);
                var comments = string.Join(",", Comments.Select(c =>
                    $$"""{"id":"{{c.Id}}","text":{{System.Text.Json.JsonSerializer.Serialize(c.Text)}},"created":{{c.Created}},"deleted":false,"author":{"id":"{{c.Author}}"},"attachments":[{{string.Join(",", Attachments.Where(a => a.Comment == c.Id).Select(a => $$"""{"id":"{{a.Id}}","name":"{{a.Name}}","size":{{a.Size}},"removed":false}"""))}}]}"""));
                return Json($$"""{"id":"2-14","idReadable":"OP2-14","comments":[{{comments}}]}""");
            }

            if (r.Method == HttpMethod.Get && System.Text.RegularExpressions.Regex.IsMatch(r.Path, "^/api/issues/[^/]+$"))
                return Json("""{"error":"Not Found","error_description":"Entity with id OP2-404 not found"}""", HttpStatusCode.NotFound);

            if (r.Method == HttpMethod.Post && r.Path == "/api/issues/OP2-14/comments")
            {
                var text = System.Text.Json.JsonDocument.Parse(r.Body).RootElement.GetProperty("text").GetString()!;
                var id = $"4-{_ids++}";
                var made = (id, text, Ms(DateTimeOffset.UtcNow), Me);

                var custom = OnComment?.Invoke(r, ++_comments);
                if (custom is { StatusCode: HttpStatusCode.Accepted }) // stored, answer lost
                {
                    if (RevealAfterLooks > 0) _pendingComments.Add((made, RevealAfterLooks)); else Comments.Add(made);
                    return Lost();
                }
                if (custom is not null) return custom;

                Comments.Add(made);
                return Json($$"""{"id":"{{id}}","$type":"IssueComment"}""");
            }

            var commentMatch = System.Text.RegularExpressions.Regex.Match(r.Path, "^/api/issues/OP2-14/comments/([^/]+)/attachments$");
            var isIssue = r.Path == "/api/issues/OP2-14/attachments";
            if (isIssue || commentMatch.Success)
            {
                var comment = commentMatch.Success ? commentMatch.Groups[1].Value : null;
                if (r.Method == HttpMethod.Get)
                {
                    Look(_pendingFiles, Attachments);
                    var on = Attachments.Where(a => comment is null || a.Comment == comment);
                    return Json("[" + string.Join(",", on.Select(a =>
                        $$"""{"id":"{{a.Id}}","name":"{{a.Name}}","size":{{a.Size}},"created":{{a.Created}},"removed":false,"comment":{{(a.Comment is null ? "null" : $"{{\"id\":\"{a.Comment}\"}}")}},"$type":"IssueAttachment"}""")) + "]");
                }

                var n = ++_uploads;
                var part = Parts(r).Single();
                var stored = Rename?.Invoke(part.FileName) ?? part.FileName;
                var id = $"12-{_ids++}";

                // Decided before it is stored, so a test can make the upload never happen; or
                // after, with "stored" set, for an upload whose answer is lost.
                var custom = OnUpload?.Invoke(r, n);
                if (custom is { StatusCode: HttpStatusCode.Accepted }) // the marker for "stored, answer lost"
                {
                    var landed = (id, stored, (long)part.Bytes.Length, Ms(DateTimeOffset.UtcNow), comment);
                    if (RevealAfterLooks > 0) _pendingFiles.Add((landed, RevealAfterLooks)); else Attachments.Add(landed);
                    return Lost();
                }
                if (custom is not null) return custom;

                Attachments.Add((id, stored, part.Bytes.Length, Ms(DateTimeOffset.UtcNow), comment));
                return Json($$"""[{"id":"{{id}}","name":"{{stored}}","size":{{part.Bytes.Length}},"url":"/api/files/{{id}}?sign=SIGNATURE-NOT-TO-BE-PASSED-ON&updated=1","$type":"IssueAttachment"}]""");
            }

            return Json("""{"error":"unexpected"}""", HttpStatusCode.InternalServerError);
        }
    }

    /// <summary>A marker response: store the upload, then lose the answer.</summary>
    private static HttpResponseMessage StoredThenLost() => new(HttpStatusCode.Accepted);

    private sealed record Part(string Name, string FileName, string? ContentType, byte[] Bytes);

    /// <summary>Reads a multipart body the way a server would, from the bytes on the wire.</summary>
    private static List<Part> Parts(Req r)
    {
        var boundary = HeaderUtilities.RemoveQuotes(MediaTypeHeaderValue.Parse(r.ContentType).Boundary).Value!;
        var reader = new MultipartReader(boundary, new MemoryStream(r.Body));
        var parts = new List<Part>();
        while (reader.ReadNextSectionAsync().Result is { } section)
        {
            var cd = ContentDispositionHeaderValue.Parse(section.ContentDisposition);
            using var ms = new MemoryStream();
            section.Body.CopyTo(ms);
            parts.Add(new Part(HeaderUtilities.RemoveQuotes(cd.Name).Value!,
                HeaderUtilities.RemoveQuotes(cd.FileName).Value!, section.ContentType, ms.ToArray()));
        }
        return parts;
    }

    private static (YouTrackService, Tracker, FakeYouTrack) Fake()
    {
        var yt = new FakeYouTrack();
        var (svc, http) = Service(yt.Respond);
        return (svc, http, yt);
    }

    // ── the wire ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Attaching_to_the_issue_posts_one_multipart_part_per_file_and_reports_the_stored_name()
    {
        var (svc, http, yt) = Fake();
        yt.Rename = n => n == "shot.png" ? "shot (1).png" : n;
        var shot = File("shot.png", 300);

        var report = await svc.AttachAsync(Conn(), "OP2-14", [shot], comment: null);

        var post = Assert.Single(http.Posts("/attachments"));
        Assert.Equal("/api/issues/OP2-14/attachments", post.Path);
        Assert.Equal($"Bearer {Token}", post.Authorization);
        Assert.StartsWith("multipart/form-data", post.ContentType);

        // Asked for what is needed back, and never for url — it comes back signed.
        var fields = post.Query["fields"]!.Split(',');
        Assert.Contains("name", fields);
        Assert.Contains("size", fields);
        Assert.Contains("id", fields);
        Assert.DoesNotContain("url", fields);

        var part = Assert.Single(Parts(post));
        Assert.Equal("upload", part.Name);
        Assert.Equal("shot.png", part.FileName);
        Assert.Equal("image/png", part.ContentType);
        Assert.Equal(BytesOf(shot), part.Bytes);

        Assert.Null(report.Refusal);
        var r = Assert.Single(report.Files);
        Assert.Equal(AttachmentOutcome.Attached, r.Outcome);
        Assert.Equal("shot (1).png", r.Stored!.Name);   // the name to use in ![](…)
        Assert.Equal(300, r.Stored.SizeBytes);
        Assert.Equal($"{Instance}/issue/OP2-14", report.Link);
    }

    [Fact]
    public async Task With_a_comment_the_comment_is_made_first_and_every_file_goes_on_it()
    {
        var (svc, http, yt) = Fake();

        var report = await svc.AttachAsync(Conn(), "OP2-14",
            [File("before.png", 120), File("after.png", 140)], comment: "Before and after ![](before.png)");

        var made = Assert.Single(http.Posts("/comments"));
        Assert.Equal("/api/issues/OP2-14/comments", made.Path);
        Assert.Contains("Before and after", Encoding.UTF8.GetString(made.Body));

        var cid = Assert.Single(yt.Comments).Id;
        var uploads = http.Posts("/attachments");
        Assert.Equal(2, uploads.Count);
        Assert.All(uploads, u => Assert.Equal($"/api/issues/OP2-14/comments/{cid}/attachments", u.Path));
        Assert.Equal(["before.png", "after.png"], uploads.Select(u => Parts(u).Single().FileName));

        // The comment was made after every lookup, so posting it is the first write and
        // nothing is uploaded to the issue itself.
        Assert.Empty(http.Requests.Where(x => x.Method == HttpMethod.Post && x.Path == "/api/issues/OP2-14/attachments"));
        Assert.Equal(cid, report.CommentId);
        Assert.False(report.CommentReused);
        Assert.Equal($"{Instance}/issue/OP2-14#focus=Comments-{cid}.0-0", report.Link);
        Assert.All(report.Files, f => Assert.Equal(AttachmentOutcome.Attached, f.Outcome));
    }

    // ── per file ────────────────────────────────────────────────────────────

    [Fact]
    public async Task One_refusal_is_reported_on_its_own_file_and_the_rest_still_go()
    {
        var (svc, http, yt) = Fake();
        yt.OnUpload = (r, n) => n == 2
            ? Json("""{"error":"bad request","error_description":"Unsupported attachment"}""", HttpStatusCode.BadRequest)
            : null;

        var report = await svc.AttachAsync(Conn(), "OP2-14",
            [File("a.png", 10), File("b.png", 20), File("c.png", 30)], null);

        Assert.Equal(3, http.Posts("/attachments").Count);
        Assert.Equal(
            [AttachmentOutcome.Attached, AttachmentOutcome.Refused, AttachmentOutcome.Attached],
            report.Files.Select(f => f.Outcome));
        Assert.Null(report.Files[1].Stored);
        Assert.Contains("Unsupported attachment", report.Files[1].Reason);

        var said = IssueTools.DescribeAttachments(report, "lab");
        Assert.StartsWith("NOT everything was attached", said);
        Assert.Contains("\"b.png\" (20 B): NOT attached", said);
        Assert.DoesNotContain("Attached 3", said);
    }

    [Fact]
    public async Task A_permission_refusal_stops_the_files_after_it_rather_than_hammering()
    {
        var (svc, http, yt) = Fake();
        yt.OnUpload = (_, _) => Json("""{"error":"Forbidden"}""", HttpStatusCode.Forbidden);

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("a.png", 10), File("b.png", 20)], null);

        Assert.Single(http.Posts("/attachments"));
        Assert.Equal([AttachmentOutcome.Refused, AttachmentOutcome.NotSent], report.Files.Select(f => f.Outcome));
        Assert.Contains("not allowed", report.Files[0].Reason);

        var said = IssueTools.DescribeAttachments(report, "lab");
        Assert.Contains("\"a.png\" (10 B): NOT attached", said);
        Assert.Contains("\"b.png\" (20 B): not attached, not sent", said);
    }

    [Fact]
    public async Task An_issue_that_cannot_be_found_is_refused_before_anything_is_sent()
    {
        var (svc, http, _) = Fake();

        var report = await svc.AttachAsync(Conn(), "OP2-404", [File("a.png", 10)], "hello");

        Assert.NotNull(report.Refusal);
        Assert.Contains("no issue OP2-404", report.Refusal);
        Assert.Empty(http.Requests.Where(r => r.Method == HttpMethod.Post));
        Assert.All(report.Files, f => Assert.Equal(AttachmentOutcome.NotSent, f.Outcome));
    }

    // ── the size limit ──────────────────────────────────────────────────────

    [Fact]
    public async Task Over_the_limit_YouTrack_reports_the_whole_call_is_refused_up_front_in_plain_words()
    {
        var (svc, http, yt) = Fake();
        yt.Limit = 10 * 1024 * 1024;
        var big = new AttachmentToSend("big.zip", "application/zip", 14 * 1024 * 1024, StagedAt,
            _ => throw new InvalidOperationException("must not be read"));

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("small.png", 10), big], "both");

        Assert.Equal("YouTrack on lab takes files up to 10 MB, and \"big.zip\" is 14 MB. Nothing was attached.",
            report.Refusal);
        Assert.Empty(http.Requests.Where(r => r.Method == HttpMethod.Post));   // not even the comment
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "<html>413 Request Entity Too Large</html>")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"bad_request","error_description":"File size exceeds the allowed maximum"}""")]
    public async Task When_the_limit_cannot_be_read_YouTrack_s_own_refusal_is_said_plainly(HttpStatusCode status, string body)
    {
        var (svc, _, yt) = Fake();
        yt.Limit = null;   // a non-admin token cannot read the setting
        yt.OnUpload = (_, _) => new HttpResponseMessage(status) { Content = new StringContent(body) };

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("big.png", 2048)], null);

        var r = Assert.Single(report.Files);
        Assert.Equal(AttachmentOutcome.Refused, r.Outcome);
        Assert.Equal("YouTrack refused it as too large at 2 KB: its limit is set by the YouTrack administrator", r.Reason);
        Assert.DoesNotContain("<html>", IssueTools.DescribeAttachments(report, "lab"));
    }

    [Fact]
    public async Task A_comment_left_without_its_files_is_said_rather_than_discovered()
    {
        // The limit could not be read, so the comment went up before YouTrack refused the file.
        var (svc, _, yt) = Fake();
        yt.Limit = null;
        yt.OnUpload = (_, _) => new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge);

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("big.png", 2048)], "Here it is");
        var said = IssueTools.DescribeAttachments(report, "lab");

        Assert.StartsWith("NOT everything was attached to OP2-14 on lab, on a new comment.", said);
        Assert.Contains("The comment is on the issue without any of the files", said);
        Assert.DoesNotContain("![](name)", said);
    }

    // ── never twice ─────────────────────────────────────────────────────────

    [Fact]
    public async Task A_timeout_after_YouTrack_stored_the_file_is_checked_and_not_sent_again()
    {
        var (svc, http, yt) = Fake();
        yt.OnUpload = (_, n) => n == 1 ? StoredThenLost() : null;

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("shot.png", 500)], null);

        Assert.Single(http.Posts("/attachments"));
        Assert.Single(yt.Attachments);
        var r = Assert.Single(report.Files);
        Assert.Equal(AttachmentOutcome.Attached, r.Outcome);
        Assert.Contains("confirmed by looking", r.Reason);

        // The look happened between the lost answer and the end, not before the upload only.
        var post = http.Requests.FindIndex(x => x.Method == HttpMethod.Post);
        Assert.Contains(http.Requests.Skip(post + 1),
            x => x.Method == HttpMethod.Get && x.Path == "/api/issues/OP2-14/attachments");
    }

    [Fact]
    public async Task A_timeout_where_nothing_arrived_is_never_sent_again_and_is_reported_unknown()
    {
        var (svc, http, yt) = Fake();
        yt.OnUpload = (_, n) => n == 1 ? Lost() : null;

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("shot.png", 500)], null);

        Assert.Single(http.Posts("/attachments"));
        Assert.Empty(yt.Attachments);
        var r = report.Files.Single();
        Assert.Equal(AttachmentOutcome.Unknown, r.Outcome);
        Assert.Contains("not sent again", r.Reason);
        Assert.Contains("Check get_issue before trying again", r.Reason);

        // Looked three times after the lost answer, waiting the configured backoff first.
        var post = http.Requests.FindIndex(x => x.Method == HttpMethod.Post);
        Assert.Equal(3, http.Requests.Skip(post + 1)
            .Count(x => x.Method == HttpMethod.Get && x.Path == "/api/issues/OP2-14/attachments"));
        Assert.Equal(Checks, http.Waits);

        var said = IssueTools.DescribeAttachments(report, "lab");
        Assert.Contains("\"shot.png\" (500 B): MAY OR MAY NOT be attached", said);
        Assert.Contains("Check get_issue before trying again", said);
        Assert.DoesNotContain("Attached 1", said);
    }

    [Fact]
    public async Task A_file_that_lands_after_the_first_look_is_found_and_not_sent_twice()
    {
        // The review's case: a 524 while YouTrack was still storing the upload. It is not
        // on the issue at the first look, only at the second. Looking once and re-sending
        // put it there twice.
        var (svc, http, yt) = Fake();
        yt.RevealAfterLooks = 2;
        yt.OnUpload = (_, n) => n == 1 ? StoredThenLost() : null;

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("shot.png", 500)], null);

        Assert.Single(http.Posts("/attachments"));
        Assert.Single(yt.Attachments);
        var r = report.Files.Single();
        Assert.Equal(AttachmentOutcome.Attached, r.Outcome);
        Assert.Contains("confirmed by looking", r.Reason);
        Assert.Equal(Checks[..2], http.Waits);   // stopped looking once it was there
    }

    [Fact]
    public async Task A_gateway_timeout_is_treated_as_a_lost_answer_not_a_refusal()
    {
        // Cloudflare's 524: the origin was still working when the proxy stopped waiting.
        var (svc, http, yt) = Fake();
        yt.OnUpload = (_, n) => n == 1 ? new HttpResponseMessage((HttpStatusCode)524) : null;

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("shot.png", 500)], null);

        // Not stored, so the looks find nothing — and it is still not sent again.
        Assert.Single(http.Posts("/attachments"));
        Assert.Empty(yt.Attachments);
        var r = report.Files.Single();
        Assert.Equal(AttachmentOutcome.Unknown, r.Outcome);
        Assert.Contains("HTTP 524", r.Reason);
    }

    [Fact]
    public void Production_looks_three_times_over_about_twenty_seconds()
    {
        var waits = YouTrackService.DefaultLostAnswerChecks;
        Assert.Equal(3, waits.Count);
        Assert.InRange(waits.Aggregate(TimeSpan.Zero, (a, b) => a + b).TotalSeconds, 15, 25);
        Assert.True(waits.Zip(waits.Skip(1)).All(p => p.Second >= p.First), "backoff should not shrink");
    }

    [Fact]
    public async Task A_lost_comment_answer_is_looked_for_and_the_comment_is_never_posted_twice()
    {
        var (svc, http, yt) = Fake();
        yt.RevealAfterLooks = 2;
        yt.OnComment = (_, n) => n == 1 ? StoredThenLost() : null;

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("a.png", 10)], "Screens");

        Assert.Single(http.Posts("/comments"));
        var c = Assert.Single(yt.Comments);
        Assert.Equal(c.Id, report.CommentId);
        Assert.Equal(AttachmentOutcome.Attached, report.Files.Single().Outcome);
        Assert.All(yt.Attachments, a => Assert.Equal(c.Id, a.Comment));
    }

    [Fact]
    public async Task A_lost_comment_that_never_shows_up_is_unknown_and_no_file_is_sent()
    {
        var (svc, http, yt) = Fake();
        yt.OnComment = (_, _) => Lost();

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("a.png", 10), File("b.png", 20)], "Screens");

        Assert.Single(http.Posts("/comments"));
        Assert.Empty(http.Posts("/attachments"));
        Assert.Contains("MAY OR MAY NOT have been added", report.Refusal);
        Assert.Contains("check get_issue before trying again", report.Refusal);
        Assert.Contains("No files were sent", report.Refusal);
        Assert.All(report.Files, f => Assert.Equal(AttachmentOutcome.NotSent, f.Outcome));
        Assert.Equal(Checks, http.Waits);
    }

    [Fact]
    public async Task Calling_again_after_a_timeout_does_not_attach_the_file_twice()
    {
        var (svc, http, yt) = Fake();
        var shot = File("shot.png", 500);

        // The first call's answer was lost somewhere above the service — the MCP client
        // gave up — but YouTrack has the file.
        await svc.AttachAsync(Conn(), "OP2-14", [shot], null);
        var before = http.Posts("/attachments").Count;

        var again = await svc.AttachAsync(Conn(), "OP2-14", [shot], null);

        Assert.Equal(before, http.Posts("/attachments").Count);
        Assert.Single(yt.Attachments);
        var r = again.Files.Single();
        Assert.Equal(AttachmentOutcome.AlreadyThere, r.Outcome);
        Assert.Contains("already there", IssueTools.DescribeAttachments(again, "lab"));
        Assert.Contains("not sent again", IssueTools.DescribeAttachments(again, "lab"));
    }

    [Fact]
    public async Task An_older_file_with_the_same_name_and_size_is_not_taken_for_this_one()
    {
        var (svc, http, yt) = Fake();
        // On the issue since last week: it cannot be this upload, which was staged today.
        yt.Attachments.Add(("12-1", "shot.png", 500, Ms(DateTimeOffset.UtcNow.AddDays(-7)), null));

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("shot.png", 500)], null);

        Assert.Single(http.Posts("/attachments"));
        Assert.Equal(AttachmentOutcome.Attached, report.Files.Single().Outcome);
    }

    [Fact]
    public async Task A_different_file_whose_name_starts_with_the_same_stem_is_still_sent()
    {
        var (svc, http, yt) = Fake();
        // Added a minute ago, same size: the old prefix rule took it for "shot.png".
        yt.Attachments.Add(("12-1", "shot-final.png", 500, Ms(DateTimeOffset.UtcNow.AddMinutes(-1)), null));

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("shot.png", 500)], null);

        Assert.Single(http.Posts("/attachments"));
        Assert.Equal(AttachmentOutcome.Attached, report.Files.Single().Outcome);
        Assert.Equal("shot.png", report.Files.Single().Stored!.Name);
    }

    [Fact]
    public async Task Calling_again_with_a_comment_reuses_the_comment_instead_of_making_a_second()
    {
        var (svc, http, yt) = Fake();
        var files = new[] { File("a.png", 10), File("b.png", 20) };
        // The first call made the comment and got the first file onto it; the second never
        // got an answer, so the caller tries the whole call again.
        yt.OnUpload = (_, n) => n >= 2 ? Lost() : null;
        var first = await svc.AttachAsync(Conn(), "OP2-14", files, "Screens");
        Assert.Equal([AttachmentOutcome.Attached, AttachmentOutcome.Unknown], first.Files.Select(f => f.Outcome));
        yt.OnUpload = null;

        var again = await svc.AttachAsync(Conn(), "OP2-14", files, "Screens");

        Assert.Single(yt.Comments);
        Assert.Single(http.Posts("/comments"));
        Assert.True(again.CommentReused);
        Assert.Equal([AttachmentOutcome.AlreadyThere, AttachmentOutcome.Attached], again.Files.Select(f => f.Outcome));
        Assert.Equal(2, yt.Attachments.Count);
        Assert.All(yt.Attachments, a => Assert.Equal(yt.Comments[0].Id, a.Comment));
        Assert.Contains("on the comment an earlier call added", IssueTools.DescribeAttachments(again, "lab"));
    }

    // ── which comment may be reused ─────────────────────────────────────────

    private static long JustNow => Ms(DateTimeOffset.UtcNow.AddSeconds(-30));

    [Fact]
    public async Task A_comment_with_the_same_text_by_someone_else_is_not_reused()
    {
        var (svc, http, yt) = Fake();
        yt.Comments.Add(("4-1", "Screens", JustNow, "1-99"));   // a colleague, same words, a minute ago

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("a.png", 10)], "Screens");

        Assert.Single(http.Posts("/comments"));
        Assert.False(report.CommentReused);
        Assert.NotEqual("4-1", report.CommentId);
        Assert.DoesNotContain(yt.Attachments, a => a.Comment == "4-1");
    }

    [Fact]
    public async Task Our_own_comment_carrying_some_other_file_is_not_reused()
    {
        // An earlier call that finished: "Screens" with a different screenshot on it. New
        // files never go on a comment like that.
        var (svc, http, yt) = Fake();
        yt.Comments.Add(("4-1", "Screens", JustNow, FakeYouTrack.Me));
        yt.Attachments.Add(("12-1", "yesterday.png", 77, JustNow, "4-1"));

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("a.png", 10)], "Screens");

        Assert.Single(http.Posts("/comments"));
        Assert.False(report.CommentReused);
        Assert.Equal(["yesterday.png"], yt.Attachments.Where(a => a.Comment == "4-1").Select(a => a.Name));
    }

    [Fact]
    public async Task Our_own_empty_comment_from_before_the_files_were_staged_is_not_reused()
    {
        var (svc, http, yt) = Fake();
        yt.Comments.Add(("4-1", "Screens", Ms(DateTimeOffset.UtcNow.AddDays(-1)), FakeYouTrack.Me));

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("a.png", 10)], "Screens");

        Assert.Single(http.Posts("/comments"));
        Assert.False(report.CommentReused);
    }

    [Fact]
    public async Task Our_own_empty_comment_made_since_staging_is_reused()
    {
        // The plain case: the comment went up, the answer was lost before any file did.
        var (svc, http, yt) = Fake();
        yt.Comments.Add(("4-1", "Screens", JustNow, FakeYouTrack.Me));

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("a.png", 10)], "Screens");

        Assert.Empty(http.Posts("/comments"));
        Assert.True(report.CommentReused);
        Assert.Equal("4-1", report.CommentId);
        Assert.Equal("4-1", yt.Attachments.Single().Comment);
    }

    [Fact]
    public async Task When_YouTrack_will_not_say_who_we_are_no_comment_is_reused()
    {
        var (svc, http, yt) = Fake();
        yt.MeFails = true;
        yt.Comments.Add(("4-1", "Screens", JustNow, FakeYouTrack.Me));

        var report = await svc.AttachAsync(Conn(), "OP2-14", [File("a.png", 10)], "Screens");

        Assert.Single(http.Posts("/comments"));
        Assert.False(report.CommentReused);
        Assert.Equal(AttachmentOutcome.Attached, report.Files.Single().Outcome);
    }

    [Fact]
    public async Task Repeating_a_call_that_fully_succeeded_puts_nothing_new_anywhere()
    {
        // The only files on the comment are this call's own, so it is the same call again:
        // everything is already there, and neither a second comment nor a second copy is made.
        var (svc, http, yt) = Fake();
        var files = new[] { File("a.png", 10), File("b.png", 20) };
        await svc.AttachAsync(Conn(), "OP2-14", files, "Screens");

        var again = await svc.AttachAsync(Conn(), "OP2-14", files, "Screens");

        Assert.Single(yt.Comments);
        Assert.Equal(2, yt.Attachments.Count);
        Assert.True(again.CommentReused);
        Assert.All(again.Files, f => Assert.Equal(AttachmentOutcome.AlreadyThere, f.Outcome));
    }

    [Theory]
    [InlineData("shot.png", "shot.png", true)]
    [InlineData("SHOT.PNG", "shot.png", true)]
    [InlineData("shot (1).png", "shot.png", true)]
    [InlineData("shot_2.png", "shot.png", true)]
    [InlineData("Shot (12).PNG", "shot.png", true)]
    [InlineData("shot.jpg", "shot.png", false)]
    [InlineData("screenshot.png", "shot.png", false)]
    // A longer name that merely starts with the stem is a different file, not a rename.
    [InlineData("shot-final.png", "shot.png", false)]
    [InlineData("shot2.png", "shot.png", false)]
    [InlineData("shot (final).png", "shot.png", false)]
    [InlineData("shot_v2.png", "shot.png", false)]
    [InlineData("shot (1) (2).png", "shot.png", false)]
    [InlineData("shot (1).png.png", "shot.png", false)]
    [InlineData("README (1)", "README", true)]
    [InlineData("README-old", "README", false)]
    public void A_stored_name_matches_the_sent_one_or_a_rename_of_it(string stored, string sent, bool same)
    {
        Assert.Equal(same, YouTrackService.SameName(stored, sent));
    }

    // ── the tool ────────────────────────────────────────────────────────────

    private static IHttpContextAccessor SignedIn() => new HttpContextAccessor
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("op2:uid", Guid.Empty.ToString())], "test")),
        },
    };

    private static StagedFile Staged(string name, string fileName, int size) => new()
    {
        UserId = Guid.Empty, Name = name, FileName = fileName, ContentType = "image/png", SizeBytes = size,
        StorageKey = "k-" + name, ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), UploadedAt = StagedAt,
    };

    private static (IStagingService Staging, Stub<IStagingService> Stub) Staging(params StagedFile[] files)
    {
        return Stub<IStagingService>.Create(new()
        {
            ["FindByNameAsync"] = a => Task.FromResult(files.FirstOrDefault(f =>
                f.Name.StartsWith((string)a[1]!, StringComparison.OrdinalIgnoreCase))),
            ["ListAsync"] = _ => Task.FromResult<IReadOnlyList<StagedFile>>(files),
            ["OpenAsync"] = a => Task.FromResult<Stream>(new MemoryStream(new byte[((StagedFile)a[0]!).SizeBytes])),
        });
    }

    [Fact]
    public async Task The_tool_attaches_staged_files_by_name_and_says_what_YouTrack_stored()
    {
        var conn = Conn();
        var yt = new FakeYouTrack();
        var http = new Tracker(yt.Respond);
        var svc = NewService(http);
        var (staging, stub) = Staging(Staged("login screen", "login.png", 2048), Staged("error dialog", "error.png", 4096));
        var tools = new IssueTools(SignedIn(), Store(conn), svc, Stub<IDownloadTicketService>.Create(new()).Item1, new OutPost2.Infrastructure.Mail.AttachmentExtractor(NullLogger<OutPost2.Infrastructure.Mail.AttachmentExtractor>.Instance), new OutPost2.Web.PublicUrls("https://op2.example"), staging);

        var said = await tools.AttachToIssue("OP2-14", "login screen, error dialog", comment: "Two screens");

        Assert.StartsWith("Attached 2 files to OP2-14 on lab, on a new comment:", said);
        Assert.Contains("\"login.png\" (2 KB): attached as \"login.png\", 2 KB, attachment 12-", said);
        Assert.Contains("#focus=Comments-", said);
        Assert.Contains("![](name)", said);

        // Not consumed: the staged copies stay for a second ticket or an email.
        Assert.Equal(0, stub.Count("DeleteAsync"));

        // The token is a header and nothing else; the signed url YouTrack answered with is
        // never asked for and never repeated.
        Assert.DoesNotContain(Token, said);
        Assert.DoesNotContain("sign=", said);
        Assert.DoesNotContain("SIGNATURE", said);
    }

    [Fact]
    public async Task An_unknown_staged_name_refuses_the_whole_call_before_anything_is_sent()
    {
        var conn = Conn();
        var yt = new FakeYouTrack();
        var http = new Tracker(yt.Respond);
        var svc = NewService(http);
        var (staging, stub) = Staging(Staged("login screen", "login.png", 2048));
        var tools = new IssueTools(SignedIn(), Store(conn), svc, Stub<IDownloadTicketService>.Create(new()).Item1, new OutPost2.Infrastructure.Mail.AttachmentExtractor(NullLogger<OutPost2.Infrastructure.Mail.AttachmentExtractor>.Instance), new OutPost2.Web.PublicUrls("https://op2.example"), staging);

        var said = await tools.AttachToIssue("OP2-14", "login screen, nope", comment: "Two screens");

        Assert.Contains("couldn't find \"nope\"", said);
        Assert.Contains("nothing was attached", said);
        Assert.Contains("login screen", said);
        Assert.Empty(http.Requests);          // not the comment, not the known file, not a lookup
        Assert.Equal(0, stub.Count("OpenAsync"));
    }

    [Fact]
    public async Task Two_names_that_land_on_the_same_staged_file_are_refused_rather_than_attached_once()
    {
        var conn = Conn();
        var (yt, _) = Stub<IYouTrackService>.Create([]);
        var (staging, _) = Staging(Staged("login screen", "login.png", 2048));
        var tools = new IssueTools(SignedIn(), Store(conn), yt, Stub<IDownloadTicketService>.Create(new()).Item1, new OutPost2.Infrastructure.Mail.AttachmentExtractor(NullLogger<OutPost2.Infrastructure.Mail.AttachmentExtractor>.Instance), new OutPost2.Web.PublicUrls("https://op2.example"), staging);

        var said = await tools.AttachToIssue("OP2-14", "login, login screen");

        Assert.Contains("all match the staged file login screen", said);
        Assert.Contains("nothing was attached", said);
    }

    [Fact]
    public async Task Without_the_issues_write_capability_the_tool_refuses_and_touches_nothing()
    {
        var conn = Conn(canWrite: false);
        var (yt, ytStub) = Stub<IYouTrackService>.Create([]);
        var (staging, stagingStub) = Staging(Staged("login screen", "login.png", 2048));
        var tools = new IssueTools(SignedIn(), Store(conn), yt, Stub<IDownloadTicketService>.Create(new()).Item1, new OutPost2.Infrastructure.Mail.AttachmentExtractor(NullLogger<OutPost2.Infrastructure.Mail.AttachmentExtractor>.Instance), new OutPost2.Web.PublicUrls("https://op2.example"), staging);

        var said = await tools.AttachToIssue("OP2-14", "login screen");

        Assert.DoesNotContain("Attached", said);
        Assert.Empty(ytStub.Calls);
        Assert.Empty(stagingStub.Calls);
        Assert.False(ConnectionResolver.Resolve([conn], Capabilities.IssuesWrite, null, isWrite: true).IsActionable);
    }

    [Fact]
    public void The_report_never_calls_an_unconfirmed_file_attached()
    {
        var report = new AttachmentReport("OP2-14", null, null, false, $"{Instance}/issue/OP2-14", null,
        [
            new("a.png", 10, AttachmentOutcome.Attached, new StoredAttachment("12-1", "a.png", 10), null),
            new("b.png", 20, AttachmentOutcome.Unknown, null, "YouTrack did not answer in time, and YouTrack would not show what is on the issue afterwards"),
        ]);

        var said = IssueTools.DescribeAttachments(report, "lab");

        Assert.StartsWith("NOT everything was attached to OP2-14 on lab. 1 attached, 0 already there, 0 not attached, "
                          + "1 MAY OR MAY NOT be attached:", said);
        Assert.Contains("\"b.png\" (20 B): MAY OR MAY NOT be attached", said);
        Assert.Contains("Check get_issue before trying again", said);
    }
}
