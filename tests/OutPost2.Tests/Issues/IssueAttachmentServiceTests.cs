using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using OutPost2.Core.Connections;
using OutPost2.Infrastructure.Connections;
using OutPost2.Infrastructure.Issues;

namespace OutPost2.Tests.Issues;

/// <summary>
/// Listing and fetching YouTrack attachments (OP2-307), against a fake YouTrack.
/// <para>
/// The shapes are those 2026.1 returned to read-only probes on 2026-12-28: attachments carry
/// <c>id</c>, <c>name</c>, <c>size</c>, <c>mimeType</c>, <c>created</c>, <c>removed</c>,
/// <c>author</c>, <c>comment</c> and a RELATIVE, SIGNED <c>url</c>
/// (<c>/api/files/12-21?sign=…&amp;updated=…</c>); <c>/api/files/{id}</c> without the
/// signature is refused even with a valid token; and a bad signature is answered with
/// 200 and an HTML page rather than an error. Every value here is invented.
/// </para>
/// </summary>
public sealed class IssueAttachmentServiceTests
{
    private const string Instance = "https://yt.example.test";
    private const string Token = "perm:synthetic-test-token-0000";
    private const string Sign = "c3ludGhldGljLXNpZ25hdHVyZQ";

    private static readonly byte[] Png =
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52];

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var r = respond(request);
            r.RequestMessage ??= request;
            return Task.FromResult(r);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public List<string> Names { get; } = [];
        public HttpClient CreateClient(string name)
        {
            Names.Add(name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private static readonly Connection Conn = new()
    {
        UserId = Guid.CreateVersion7(), Label = "lab", Provider = ProviderKind.YouTrack, Instance = Instance,
        AuthKind = AuthKind.PersonalAccessToken, SealedCredential = "sealed", State = ConnectionState.Active,
    };

    private static (YouTrackService Svc, Handler Http, Factory Factory) Service(
        Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var (store, _) = Stub<IConnectionStore>.Create(new()
        {
            ["GetCredentialAsync"] = _ => Task.FromResult<string?>(Token),
            ["TouchAsync"] = _ => Task.CompletedTask,
        });
        var http = new Handler(respond);
        var factory = new Factory(http);
        return (new YouTrackService(factory, store, NullLogger<YouTrackService>.Instance), http, factory);
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Bytes(byte[] bytes, string type = "image/png") =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) { Headers = { { "Content-Type", type } } } };

    private static string Att(string id, string name, long created, long size = 16, string mime = "image/png",
        string? comment = null, bool removed = false, string? url = null) =>
        $$"""
        {"id":"{{id}}","name":"{{name}}","size":{{size}},"mimeType":"{{mime}}","created":{{created}},
         "removed":{{(removed ? "true" : "false")}},"author":{"login":"ada","fullName":"Ada Example"},
         "comment":{{(comment is null ? "null" : $"{{\"id\":\"{comment}\"}}")}}
         {{(url is null ? "" : $",\"url\":{System.Text.Json.JsonSerializer.Serialize(url)}")}}}
        """;

    // ── listing ─────────────────────────────────────────────────────────────

    /// <summary>
    /// An issue with two files of its own, one on its second comment that the issue's list
    /// ALSO reports (with a comment reference), one only on the first comment's list, and a
    /// removed one. Listed in no particular order; ids and times agree, as they do on a
    /// real instance (see <c>NumberAttachments</c>).
    /// </summary>
    private static string Listing(bool deletedIsRemoved = true) => $$"""
        {"idReadable":"OP2-900",
         "attachments":[
           {{Att("12-5", "later.pdf", 3000, mime: "application/pdf")}},
           {{Att("12-1", "first.png", 1000)}},
           {{Att("12-9", "on-second-comment.png", 4000, comment: "7-2")}},
           {{Att("12-7", "deleted.png", 3500, removed: deletedIsRemoved)}}
         ],
         "comments":[
           {"id":"7-1","attachments":[{{Att("12-3", "on-first-comment.txt", 2000, mime: "text/plain")}}]},
           {"id":"7-2","attachments":[{{Att("12-9", "on-second-comment.png", 4000)}}]}
         ]}
        """;

    [Fact]
    public async Task Lists_the_issue_and_comment_attachments_once_each_oldest_first()
    {
        var (svc, _, _) = Service(_ => Json(Listing()));

        var list = await svc.ListIssueAttachmentsAsync(Conn, "OP2-900");

        Assert.NotNull(list);
        Assert.Equal(["first.png", "on-first-comment.txt", "later.pdf", "deleted.png", "on-second-comment.png"],
            list.Select(a => a.Name));
        Assert.Equal([1, 2, 3, 4, 5], list.Select(a => a.Number));
        Assert.Equal([false, false, false, true, false], list.Select(a => a.Removed));

        Assert.Null(list[0].CommentNumber);
        Assert.Equal(1, list[1].CommentNumber);
        Assert.Null(list[2].CommentNumber);
        Assert.Equal(2, list[4].CommentNumber);

        Assert.Equal("Ada Example", list[0].Author);
        Assert.Equal("text/plain", list[1].MimeType);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1000), list[0].Created);
    }

    [Fact]
    public async Task A_removed_attachment_keeps_its_number_and_is_marked_removed()
    {
        var (svc, _, _) = Service(_ => Json(Listing()));

        var list = await svc.ListIssueAttachmentsAsync(Conn, "OP2-900");

        var gone = Assert.Single(list!, a => a.Name == "deleted.png");
        Assert.True(gone.Removed);
        Assert.Equal(4, gone.Number);
    }

    [Fact]
    public async Task Removing_a_file_does_not_renumber_the_ones_after_it()
    {
        // The review's case: a #5 copied from get_issue, then #4 is removed. Before, removed
        // files were dropped before numbering, so #5 became #4 and "#5" opened nothing — or,
        // with one more file on the issue, a different file.
        var before = await Service(_ => Json(Listing(deletedIsRemoved: false))).Svc.ListIssueAttachmentsAsync(Conn, "OP2-900");
        var after = await Service(_ => Json(Listing(deletedIsRemoved: true))).Svc.ListIssueAttachmentsAsync(Conn, "OP2-900");

        Assert.Equal(before!.Select(a => (a.Id, a.Number)), after!.Select(a => (a.Id, a.Number)));
        Assert.Equal(5, after!.Single(a => a.Name == "on-second-comment.png").Number);
    }

    [Fact]
    public async Task An_undated_file_keeps_its_number_when_a_dated_one_arrives()
    {
        // No created at all on 12-2. Ordered by date with undated last, it was #2 and then
        // became #3 when 12-3 arrived.
        var undated = """{"id":"12-2","name":"undated.png","size":1,"mimeType":"image/png","removed":false}""";
        var before = $$"""{"attachments":[{{Att("12-1", "a.png", 1000)}},{{undated}}],"comments":[]}""";
        var after = $$"""{"attachments":[{{Att("12-1", "a.png", 1000)}},{{undated}},{{Att("12-3", "c.png", 3000)}}],"comments":[]}""";

        var one = await Service(_ => Json(before)).Svc.ListIssueAttachmentsAsync(Conn, "OP2-1");
        var two = await Service(_ => Json(after)).Svc.ListIssueAttachmentsAsync(Conn, "OP2-1");

        Assert.Equal(2, one!.Single(a => a.Id == "12-2").Number);
        Assert.Equal(2, two!.Single(a => a.Id == "12-2").Number);
        Assert.Equal(3, two!.Single(a => a.Id == "12-3").Number);
    }

    [Fact]
    public async Task A_new_attachment_is_appended_so_existing_numbers_do_not_move()
    {
        var before = await Service(_ => Json(Listing())).Svc.ListIssueAttachmentsAsync(Conn, "OP2-900");

        var withNew = Listing().Replace("\"attachments\":[", $"\"attachments\":[{Att("12-10", "newest.png", 9000)},");
        var after = await Service(_ => Json(withNew)).Svc.ListIssueAttachmentsAsync(Conn, "OP2-900");

        foreach (var a in before!)
            Assert.Equal(a.Number, after!.Single(x => x.Id == a.Id).Number);
        Assert.Equal(6, after!.Single(x => x.Name == "newest.png").Number);
    }

    [Fact]
    public async Task Ids_with_equal_times_sort_as_numbers_not_text()
    {
        var json = $$"""{"attachments":[{{Att("12-21", "b.png", 1000)}},{{Att("12-3", "a.png", 1000)}}],"comments":[]}""";
        var list = await Service(_ => Json(json)).Svc.ListIssueAttachmentsAsync(Conn, "OP2-1");

        Assert.Equal(["12-3", "12-21"], list!.Select(a => a.Id));
    }

    [Fact]
    public async Task Listing_never_asks_for_the_signed_url()
    {
        var (svc, http, _) = Service(_ => Json(Listing()));

        await svc.ListIssueAttachmentsAsync(Conn, "OP2-900");

        var asked = Uri.UnescapeDataString(http.Requests.Single().RequestUri!.Query);
        Assert.Contains("attachments(", asked);
        Assert.DoesNotContain("url", asked);
    }

    [Fact]
    public async Task An_issue_that_does_not_exist_lists_as_null()
    {
        var (svc, _, _) = Service(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Null(await svc.ListIssueAttachmentsAsync(Conn, "OP2-404"));
    }

    [Fact]
    public async Task Get_issue_carries_the_same_numbered_attachments()
    {
        var issue = Listing().Replace("{\"idReadable\":\"OP2-900\",",
            "{\"id\":\"2-900\",\"idReadable\":\"OP2-900\",\"summary\":\"s\",\"project\":{\"shortName\":\"OP2\"},");
        issue = issue.Replace("{\"id\":\"7-1\",", "{\"id\":\"7-1\",\"text\":\"one\",")
                     .Replace("{\"id\":\"7-2\",", "{\"id\":\"7-2\",\"text\":\"two\",");
        var (svc, http, _) = Service(_ => Json(issue));

        var i = await svc.GetIssueAsync(Conn, "OP2-900");

        Assert.NotNull(i);
        Assert.Equal(5, i.Attachments.Count);
        Assert.Equal(4, i.Attachments.Count(a => !a.Removed));
        Assert.Equal(2, i.Attachments.Single(a => a.Name == "on-second-comment.png").CommentNumber);
        Assert.DoesNotContain("url", Uri.UnescapeDataString(http.Requests.Single().RequestUri!.Query)
            .Replace("idReadable", "").Replace("customFields", ""));
    }

    // ── fetching ────────────────────────────────────────────────────────────

    private static string Signed(string url, long size = 16) => $$"""
        {"attachments":[{{Att("12-1", "first.png", 1000, size, url: url)}}],"comments":[]}
        """;

    private static Func<HttpRequestMessage, HttpResponseMessage> Server(string meta, byte[]? file = null) =>
        r => r.RequestUri!.AbsolutePath.StartsWith("/api/files/", StringComparison.Ordinal)
            ? Bytes(file ?? Png)
            : Json(meta);

    [Fact]
    public async Task Fetches_from_the_connections_own_host_with_a_path_built_from_the_id()
    {
        var (svc, http, factory) = Service(Server(Signed($"/api/files/12-1?sign={Sign}&updated=1000")));

        var file = await svc.OpenIssueAttachmentAsync(Conn, "OP2-900", "12-1", 1024);

        Assert.NotNull(file);
        Assert.Equal(Png, file.Bytes);
        Assert.Equal("first.png", file.Name);

        var fetch = http.Requests.Last().RequestUri!;
        Assert.Equal("yt.example.test", fetch.Host);
        Assert.Equal("/api/files/12-1", fetch.AbsolutePath);
        Assert.Equal($"?sign={Sign}", fetch.Query);

        // The redirect-less client, not the API one.
        Assert.All(factory.Names, n => Assert.Equal(YouTrackService.FilesClient, n));
    }

    [Fact]
    public async Task A_comment_attachment_is_found_in_the_comments_list_too()
    {
        var meta = $$"""
            {"attachments":[],"comments":[{"attachments":[{{Att("12-4", "c.png", 1, url: $"/api/files/12-4?sign={Sign}")}}]}]}
            """;
        var (svc, _, _) = Service(Server(meta));

        Assert.NotNull(await svc.OpenIssueAttachmentAsync(Conn, "OP2-900", "12-4", 1024));
    }

    [Theory]
    [InlineData("https://evil.example/api/files/12-1?sign=x")]
    [InlineData("//evil.example/api/files/12-1?sign=x")]
    [InlineData("\\\\evil.example/api/files/12-1?sign=x")]
    [InlineData("http://yt.example.test/api/files/12-1?sign=x")]          // another scheme is another origin
    [InlineData("https://yt.example.test:8443/api/files/12-1?sign=x")]    // and another port
    [InlineData("https://yt.example.test.evil.example/api/files/12-1?sign=x")]
    [InlineData("https://ada@evil.example/api/files/12-1?sign=x")]
    [InlineData("file:///etc/passwd?sign=x")]
    public async Task An_absolute_url_to_anywhere_else_is_refused_and_never_requested(string url)
    {
        var (svc, http, _) = Service(Server(Signed(url)));

        var ex = await Assert.ThrowsAsync<YouTrackAttachmentException>(() =>
            svc.OpenIssueAttachmentAsync(Conn, "OP2-900", "12-1", 1024));

        Assert.Contains("another host", ex.Message);
        Assert.All(http.Requests, r => Assert.Equal("yt.example.test", r.RequestUri!.Host));
        Assert.DoesNotContain(http.Requests, r => r.RequestUri!.AbsolutePath.StartsWith("/api/files/"));
    }

    [Fact]
    public async Task An_absolute_url_on_the_same_origin_is_accepted_but_only_its_signature_is_used()
    {
        var (svc, http, _) = Service(Server(Signed($"https://yt.example.test/elsewhere/api/files/99-99?sign={Sign}")));

        await svc.OpenIssueAttachmentAsync(Conn, "OP2-900", "12-1", 1024);

        Assert.Equal("/api/files/12-1", http.Requests.Last().RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task An_instance_under_a_path_keeps_its_path()
    {
        var sub = new Connection
        {
            UserId = Conn.UserId, Label = "sub", Provider = ProviderKind.YouTrack, Instance = Instance + "/youtrack/",
            AuthKind = AuthKind.PersonalAccessToken, SealedCredential = "sealed", State = ConnectionState.Active,
        };
        var (svc, http, _) = Service(r => r.RequestUri!.AbsolutePath.Contains("/api/files/")
            ? Bytes(Png) : Json(Signed($"/youtrack/api/files/12-1?sign={Sign}")));

        await svc.OpenIssueAttachmentAsync(sub, "OP2-900", "12-1", 1024);

        Assert.Equal("/youtrack/api/files/12-1", http.Requests.Last().RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task A_redirect_is_not_followed()
    {
        var (svc, http, _) = Service(r => r.RequestUri!.AbsolutePath.StartsWith("/api/files/")
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://evil.example/x") } }
            : Json(Signed($"/api/files/12-1?sign={Sign}")));

        var ex = await Assert.ThrowsAsync<YouTrackAttachmentException>(() =>
            svc.OpenIssueAttachmentAsync(Conn, "OP2-900", "12-1", 1024));

        Assert.Contains("redirect", ex.Message);
        Assert.DoesNotContain(http.Requests, r => r.RequestUri!.Host == "evil.example");
    }

    [Fact]
    public async Task A_response_that_ended_up_on_another_host_is_refused()
    {
        // Whatever handler a deployment configures: if the bytes came from elsewhere, no.
        var (svc, _, _) = Service(r => r.RequestUri!.AbsolutePath.StartsWith("/api/files/")
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Png),
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://evil.example/api/files/12-1"),
            }
            : Json(Signed($"/api/files/12-1?sign={Sign}")));

        var ex = await Assert.ThrowsAsync<YouTrackAttachmentException>(() =>
            svc.OpenIssueAttachmentAsync(Conn, "OP2-900", "12-1", 1024));
        Assert.Contains("another host", ex.Message);
    }

    [Fact]
    public async Task YouTracks_200_error_page_for_a_bad_signature_is_not_taken_for_the_file()
    {
        var page = Encoding.UTF8.GetBytes("<!doctype html><html><head></head><body>error</body></html>");
        var (svc, _, _) = Service(r => r.RequestUri!.AbsolutePath.StartsWith("/api/files/")
            ? Bytes(page, "text/html")
            : Json(Signed($"/api/files/12-1?sign={Sign}", size: 85045)));

        var ex = await Assert.ThrowsAsync<YouTrackAttachmentException>(() =>
            svc.OpenIssueAttachmentAsync(Conn, "OP2-900", "12-1", 1_000_000));
        Assert.Contains("not the file", ex.Message);
    }

    [Fact]
    public async Task A_file_larger_than_the_cap_is_refused_before_it_is_fetched()
    {
        var (svc, http, _) = Service(Server(Signed($"/api/files/12-1?sign={Sign}", size: 10_000)));

        await Assert.ThrowsAsync<YouTrackAttachmentException>(() =>
            svc.OpenIssueAttachmentAsync(Conn, "OP2-900", "12-1", 1024));
        Assert.DoesNotContain(http.Requests, r => r.RequestUri!.AbsolutePath.StartsWith("/api/files/"));
    }

    [Fact]
    public async Task A_body_that_runs_past_the_cap_is_refused_whatever_the_size_said()
    {
        var (svc, _, _) = Service(Server(Signed($"/api/files/12-1?sign={Sign}", size: 0), new byte[4096]));

        await Assert.ThrowsAsync<YouTrackAttachmentException>(() =>
            svc.OpenIssueAttachmentAsync(Conn, "OP2-900", "12-1", 1024));
    }

    [Fact]
    public async Task An_attachment_that_is_gone_opens_as_null()
    {
        var (svc, _, _) = Service(Server(Signed($"/api/files/12-1?sign={Sign}")));

        Assert.Null(await svc.OpenIssueAttachmentAsync(Conn, "OP2-900", "12-2", 1024));
    }

    [Fact]
    public async Task The_token_and_the_signature_appear_in_no_refusal()
    {
        foreach (var url in new[] { "https://evil.example/api/files/12-1?sign=" + Sign, "/api/files/12-1" })
        {
            var (svc, _, _) = Service(Server(Signed(url)));
            var ex = await Assert.ThrowsAsync<YouTrackAttachmentException>(() =>
                svc.OpenIssueAttachmentAsync(Conn, "OP2-900", "12-1", 1024));

            Assert.DoesNotContain(Token, ex.Message);
            Assert.DoesNotContain(Sign, ex.Message);
            Assert.DoesNotContain("evil.example", ex.Message);
        }
    }

    [Theory]
    [InlineData("12-1/../../admin")]
    [InlineData("../12-1")]
    [InlineData("12-1?x=1")]
    [InlineData("")]
    public void An_id_that_is_not_a_YouTrack_id_never_reaches_a_path(string id)
    {
        Assert.Throws<YouTrackAttachmentException>(() =>
            YouTrackService.FileAddress(Instance, id, $"/api/files/12-1?sign={Sign}"));
    }

    [Fact]
    public void A_url_without_a_signature_is_refused()
    {
        Assert.Throws<YouTrackAttachmentException>(() =>
            YouTrackService.FileAddress(Instance, "12-1", "/api/files/12-1?updated=5"));
    }

    [Fact]
    public void The_address_is_relative_so_it_can_only_resolve_against_the_connection()
    {
        var path = YouTrackService.FileAddress(Instance, "12-1", $"/api/files/12-1?sign={Sign}&updated=5");

        Assert.Equal($"api/files/12-1?sign={Sign}", path);
        Assert.False(Uri.TryCreate(path, UriKind.Absolute, out var abs) && abs.Scheme.StartsWith("http"));
    }
}
