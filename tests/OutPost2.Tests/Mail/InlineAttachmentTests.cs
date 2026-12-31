using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using OutPost2.Core.Connections;
using OutPost2.Core.Files;
using OutPost2.Core.Mail;
using OutPost2.Infrastructure.Calendar;
using OutPost2.Infrastructure.Connections;
using OutPost2.Infrastructure.Files;
using OutPost2.Infrastructure.Jobs;
using OutPost2.Infrastructure.Mail;
using OutPost2.Web;
using OutPost2.Web.Mcp;

namespace OutPost2.Tests.Mail;

/// <summary>
/// Images embedded in the body (OP2-297). A picture pasted into a message — a related MIME
/// part with a Content-ID, shown by <c>cid:</c> from the HTML; Graph's <c>isInline</c> — was
/// left out of every listing. list_attachments answered "That message has no attachments",
/// save_attachment the same, and an agent trusting it told its user there was no image.
/// </summary>
public sealed class InlineAttachmentTests
{
    // ── Graph ────────────────────────────────────────────────────────────────

    private static readonly Connection Work = new()
    {
        UserId = Guid.Empty, Label = "work", Provider = ProviderKind.Microsoft,
        Instance = "tenant", AuthKind = AuthKind.OAuth2, SealedCredential = "sealed",
        State = ConnectionState.Active,
    };

    private sealed class Wire(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var url = Uri.UnescapeDataString(r.RequestUri!.PathAndQuery);
            lock (Urls) Urls.Add(url);
            return Task.FromResult(respond(url));
        }
    }

    private sealed class OneClient(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    private sealed class MsTokens : IMicrosoftConnectionServiceAccessor
    {
        public Task<string?> GetAccessTokenAsync(Connection c, CancellationToken ct = default) => Task.FromResult<string?>("token");
    }

    private static HttpResponseMessage Ok(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (MailService Mail, Wire Wire) Graph(Func<string, HttpResponseMessage> respond)
    {
        var wire = new Wire(respond);
        return (new MailService(new MsTokens(), new OneClient(wire), NullLogger<MailService>.Instance), wire);
    }

    /// <summary>Graph lists the inline image first, as it does when it was pasted above the attachment.</summary>
    private const string GraphAttachments = """
        {"value":[
          {"@odata.type":"#microsoft.graph.fileAttachment","id":"AAMk-img","name":"image001.png",
           "contentType":"image/png","size":4021,"isInline":true},
          {"@odata.type":"#microsoft.graph.fileAttachment","id":"AAMk-pdf","name":"report.pdf",
           "contentType":"application/pdf","size":48213,"isInline":false},
          {"@odata.type":"#microsoft.graph.fileAttachment","id":"AAMk-img2","name":"image002.jpg",
           "contentType":"image/jpeg","size":900,"isInline":true}
        ]}
        """;

    [Fact]
    public async Task Graph_inline_images_are_listed_marked_and_after_the_ordinary_attachments()
    {
        var (mail, wire) = Graph(_ => Ok(GraphAttachments));

        var list = await mail.ListAttachmentsAsync(Work, "msg-1");

        // The ordinary one first, so it keeps the number it always had; the inline ones
        // after it, in Graph's own order.
        Assert.Equal(["report.pdf", "image001.png", "image002.jpg"], list.Select(a => a.Name));
        Assert.Equal([false, true, true], list.Select(a => a.IsInline));
        Assert.Equal("AAMk-img", list[1].Id);

        // The query is the one that has always worked; nothing extra for Graph to refuse.
        Assert.Contains("/attachments?$select=id,name,contentType,size,isInline", Assert.Single(wire.Urls));
    }

    [Fact]
    public async Task Graph_a_message_whose_only_picture_is_inline_no_longer_lists_as_empty()
    {
        var (mail, _) = Graph(_ => Ok("""
            {"value":[{"@odata.type":"#microsoft.graph.fileAttachment","id":"AAMk-img","name":"image001.png",
                       "contentType":"image/png","size":4021,"isInline":true}]}
            """));

        var item = Assert.Single(await mail.ListAttachmentsAsync(Work, "msg-1"));
        Assert.True(item.IsInline);
    }

    [Fact]
    public async Task Graph_an_inline_image_opens_like_any_other_attachment()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var (mail, wire) = Graph(url => url.EndsWith("/attachments/AAMk-img/$value")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(png) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        await using var bytes = await mail.OpenAttachmentAsync(Work, "msg-1", "AAMk-img");

        using var ms = new MemoryStream();
        await bytes!.CopyToAsync(ms);
        Assert.Equal(png, ms.ToArray());
    }

    // ── Gmail ────────────────────────────────────────────────────────────────

    private static readonly Connection Personal = new()
    {
        UserId = Guid.Empty, Label = "personal", Provider = ProviderKind.Google, Instance = "google",
        AuthKind = AuthKind.OAuth2, SealedCredential = "sealed", State = ConnectionState.Active,
    };

    private sealed class GTokens : IGoogleTokenAccessor
    {
        public Task<string?> GetAccessTokenAsync(Connection connection, CancellationToken ct = default) =>
            Task.FromResult<string?>("ya29.synthetic");
    }

    private static (GmailService Mail, Wire Wire) Gmail(string message)
    {
        var wire = new Wire(url => url.Contains("messages/18c1?format=full")
            ? Ok(message)
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        return (new GmailService(new GTokens(), new OneClient(wire), NullLogger<GmailService>.Instance), wire);
    }

    private static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string B64Url(string s) => B64Url(Encoding.UTF8.GetBytes(s));

    private static string H(string name, string value) =>
        $$"""{"name":{{JsonSerializer.Serialize(name)}},"value":{{JsonSerializer.Serialize(value)}}}""";

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A];

    private static string Message(string payload) => $$"""
        {"id":"18c1","threadId":"18c1","labelIds":["INBOX"],"internalDate":"1762162200000",
         "payload":{{payload}} }
        """;

    /// <summary>
    /// What a webmail client sends when an image is dragged into the body: multipart/related
    /// holding the text and an image that has a Content-ID and no filename — here beside an
    /// ordinary PDF attachment. The text body is marked inline too, as some clients do.
    /// </summary>
    private static readonly string Related = Message($$"""
        {"partId":"","mimeType":"multipart/mixed","filename":"",
         "headers":[{{H("From", "Ann <ann@example.com>")}},{{H("Subject", "See picture below")}},{{H("Date", "Mon, 3 Nov 2026 09:00:00 +0000")}}],
         "body":{"size":0},
         "parts":[
           {"partId":"0","mimeType":"multipart/related","filename":"","headers":[],"body":{"size":0},
            "parts":[
              {"partId":"0.0","mimeType":"text/html","filename":"",
               "headers":[{{H("Content-Type", "text/html; charset=UTF-8")}},{{H("Content-Disposition", "inline")}}],
               "body":{"size":40,"data":"{{B64Url("<p>See below</p><img src=\"cid:ii_lq8x1\">")}}"} },
              {"partId":"0.1","mimeType":"image/png","filename":"",
               "headers":[{{H("Content-Type", "image/png")}},{{H("Content-ID", "<ii_lq8x1>")}},{{H("Content-Disposition", "inline")}}],
               "body":{"size":6,"data":"{{B64Url(Png)}}"} }]},
           {"partId":"1","mimeType":"application/pdf","filename":"notes.pdf",
            "headers":[{{H("Content-Disposition", "attachment; filename=\"notes.pdf\"")}}],
            "body":{"attachmentId":"ANGjdJ-pdf","size":48213} }]}
        """);

    [Fact]
    public async Task Gmail_an_inline_image_with_no_filename_is_listed_with_its_content_id()
    {
        var (mail, _) = Gmail(Related);

        var list = await mail.ListAttachmentsAsync(Personal, "18c1");

        Assert.Equal(["1", "0.1"], list.Select(a => a.Id));   // the attachment keeps number 1
        Assert.False(list[0].IsInline);
        Assert.Null(list[0].ContentId);

        var image = list[1];
        Assert.True(image.IsInline);
        Assert.Equal("ii_lq8x1", image.ContentId);            // as the HTML's cid: names it
        Assert.Equal("image/png", image.ContentType);
        Assert.Equal("inline image.png", image.Name);         // a name that opens when saved
        Assert.Equal(6, image.SizeBytes);

        // The text body is marked inline as well, and is still not an attachment.
        Assert.DoesNotContain(list, a => a.Id == "0.0");
    }

    [Fact]
    public async Task Gmail_an_inline_image_opens_by_its_part_id()
    {
        var (mail, _) = Gmail(Related);

        await using var bytes = await mail.OpenAttachmentAsync(Personal, "18c1", "0.1");

        using var ms = new MemoryStream();
        await bytes!.CopyToAsync(ms);
        Assert.Equal(Png, ms.ToArray());
    }

    [Fact]
    public async Task Gmail_a_content_id_with_no_disposition_is_inline_and_named_from_its_content_type()
    {
        var (mail, _) = Gmail(Message($$"""
            {"partId":"","mimeType":"multipart/related","filename":"",
             "headers":[{{H("Subject", "Logo")}}],"body":{"size":0},
             "parts":[
               {"partId":"0","mimeType":"text/html","filename":"","headers":[],
                "body":{"size":20,"data":"{{B64Url("<img src=\"cid:logo@x\">")}}"} },
               {"partId":"1","mimeType":"image/jpeg","filename":"",
                "headers":[{{H("Content-Type", "image/jpeg; name=\"brand.jpg\"")}},{{H("Content-ID", "<logo@x>")}}],
                "body":{"attachmentId":"ANGjdJ-logo","size":3000} }]}
            """));

        var image = Assert.Single(await mail.ListAttachmentsAsync(Personal, "18c1"));
        Assert.True(image.IsInline);
        Assert.Equal("logo@x", image.ContentId);
        Assert.Equal("brand.jpg", image.Name);
    }

    [Fact]
    public async Task Gmail_read_mail_still_says_no_attachments_for_a_picture_in_the_body()
    {
        // "Has attachments" keeps its meaning — an image in the body is not one, and Graph's
        // flag does not count it either — so read_mail is unchanged.
        var (mail, _) = Gmail(Message($$"""
            {"partId":"","mimeType":"multipart/related","filename":"",
             "headers":[{{H("From", "Ann <ann@example.com>")}},{{H("Subject", "Pic")}}],"body":{"size":0},
             "parts":[
               {"partId":"0","mimeType":"text/html","filename":"","headers":[],
                "body":{"size":20,"data":"{{B64Url("<img src=\"cid:a\">")}}"} },
               {"partId":"1","mimeType":"image/png","filename":"",
                "headers":[{{H("Content-ID", "<a>")}}],"body":{"size":6,"data":"{{B64Url(Png)}}"} }]}
            """));

        var m = await mail.ReadAsync(Personal, "18c1");
        Assert.False(m!.HasAttachments);
        Assert.Single(await mail.ListAttachmentsAsync(Personal, "18c1"));
    }

    [Fact]
    public async Task Gmail_an_ordinary_message_lists_exactly_as_before()
    {
        var (mail, _) = Gmail(Message($$"""
            {"partId":"","mimeType":"multipart/mixed","filename":"","headers":[{{H("Subject", "Invoice")}}],"body":{"size":0},
             "parts":[
               {"partId":"0","mimeType":"text/plain","filename":"","headers":[],"body":{"size":5,"data":"{{B64Url("hello")}}"} },
               {"partId":"1","mimeType":"application/pdf","filename":"Invoice.pdf",
                "headers":[{{H("Content-Disposition", "attachment; filename=\"Invoice.pdf\"")}}],
                "body":{"attachmentId":"ANGjdJ-pdf","size":100} }]}
            """));

        var a = Assert.Single(await mail.ListAttachmentsAsync(Personal, "18c1"));
        Assert.Equal(("1", "Invoice.pdf", false, (string?)null), (a.Id, a.Name, a.IsInline, a.ContentId));
    }

    // ── through the tools ────────────────────────────────────────────────────

    private static readonly Guid User = Guid.CreateVersion7();

    private static MailAttachment File(string id, string name, string type, bool inline = false, string? cid = null) => new()
    {
        Id = id, Name = name, ContentType = type, SizeBytes = 2048, IsInline = inline, ContentId = cid,
    };

    private sealed record ToolWorld(MailTools Tools, string Handle, List<IReadOnlyList<DownloadRequest>> Minted);

    private static ToolWorld Tools(IReadOnlyList<MailAttachment> attachments)
    {
        var conn = new Connection
        {
            UserId = User, Label = "work", Provider = ProviderKind.Microsoft, Instance = "x",
            AuthKind = AuthKind.OAuth2, SealedCredential = "sealed", State = ConnectionState.Active,
        };
        foreach (var name in CapabilityCatalog.DeclaredFor(ProviderKind.Microsoft))
            conn.Capabilities.Add(new Capability { Name = name, Granted = true, Enabled = true });
        IReadOnlyList<Connection> all = [conn];

        var (store, _) = Stub<IConnectionStore>.Create(new()
        {
            ["ListAsync"] = _ => Task.FromResult(all),
            ["FindByLabelAsync"] = a => Task.FromResult(all.FirstOrDefault(c => c.Label == (string)a[1]!)),
        });
        var (mail, _) = Stub<IMailService>.Create(new()
        {
            ["ListAttachmentsAsync"] = _ => Task.FromResult(attachments),
        });

        var minted = new List<IReadOnlyList<DownloadRequest>>();
        var (downloads, _) = Stub<IDownloadTicketService>.Create(new()
        {
            ["MintAsync"] = a =>
            {
                var wanted = (IReadOnlyList<DownloadRequest>)a[3]!;
                minted.Add(wanted);
                IReadOnlyList<(DownloadTicket, string)> tickets = wanted.Select((w, i) => (new DownloadTicket
                {
                    TokenHash = "h", UserId = User, ConnectionId = conn.Id, AttachmentId = w.AttachmentId,
                    FileName = w.FileName, SizeBytes = w.SizeBytes, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
                }, $"tok{i}")).ToList();
                return Task.FromResult(tickets);
            },
        });
        var (jobs, _) = Stub<IJobService>.Create([]);
        var http = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("op2:uid", User.ToString())], "test")),
            },
        };

        var index = new ItemIndex();
        var handle = index.Remember(User, [("msg-1", "work", "See picture below", "ann@example.com")])[0].Ref;

        var tools = new MailTools(http, store, mail, index, new SearchContinuations(),
            new AttachmentExtractor(NullLogger<AttachmentExtractor>.Instance), jobs,
            new MailboxZones([], NullLogger<MailboxZones>.Instance), downloads, new PublicUrls("https://op2.example"));

        return new ToolWorld(tools, handle, minted);
    }

    [Fact]
    public async Task List_attachments_marks_inline_ones_and_says_how_many_are_in_the_body()
    {
        var w = Tools([
            File("a1", "report.pdf", "application/pdf"),
            File("i1", "image001.png", "image/png", inline: true, cid: "image001.png@01DA"),
        ]);

        var said = await w.Tools.ListAttachments(w.Handle);

        Assert.StartsWith("1 attachment, and 1 inline image embedded in the body:", said);
        Assert.Contains("1. report.pdf (2 KB) — I can read this", said);
        Assert.Contains("2. image001.png (2 KB) — inline in the body (cid:image001.png@01DA)", said);
    }

    [Fact]
    public async Task List_attachments_on_a_message_with_only_an_inline_image_does_not_say_none()
    {
        var w = Tools([File("i1", "image001.png", "image/png", inline: true)]);

        var said = await w.Tools.ListAttachments(w.Handle);

        Assert.DoesNotContain("has no attachments", said);
        Assert.StartsWith("No attachments as such, but 1 inline image embedded in the body:", said);
        Assert.Contains("1. image001.png (2 KB) — inline in the body", said);
    }

    [Fact]
    public async Task List_attachments_with_nothing_inline_reads_exactly_as_it_did()
    {
        var w = Tools([File("a1", "report.pdf", "application/pdf"), File("a2", "photo.jpg", "image/jpeg")]);

        var said = await w.Tools.ListAttachments(w.Handle);

        Assert.Equal("2 attachments:\n1. report.pdf (2 KB) — I can read this\n2. photo.jpg (2 KB)", said.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Save_attachment_saves_an_inline_image_by_number()
    {
        var w = Tools([File("a1", "report.pdf", "application/pdf"), File("i1", "image001.png", "image/png", inline: true)]);

        var said = await w.Tools.SaveAttachment(w.Handle, attachment: "2");

        Assert.Equal("i1", Assert.Single(Assert.Single(w.Minted)).AttachmentId);
        Assert.Contains("image001.png", said);
    }

    [Fact]
    public async Task Save_all_keeps_to_the_ordinary_attachments_and_says_what_it_left_in_the_body()
    {
        var w = Tools([File("a1", "report.pdf", "application/pdf"), File("i1", "image001.png", "image/png", inline: true)]);

        var said = await w.Tools.SaveAttachment(w.Handle, all: true);

        Assert.Equal(["a1"], Assert.Single(w.Minted).Select(d => d.AttachmentId));
        Assert.Contains("1 inline image embedded in the body", said);
        Assert.Contains("includeInline=true", said);
    }

    [Fact]
    public async Task Save_all_with_include_inline_saves_the_images_in_the_body_too()
    {
        var w = Tools([File("a1", "report.pdf", "application/pdf"), File("i1", "image001.png", "image/png", inline: true)]);

        var said = await w.Tools.SaveAttachment(w.Handle, all: true, includeInline: true);

        Assert.Equal(["a1", "i1"], Assert.Single(w.Minted).Select(d => d.AttachmentId));
        Assert.DoesNotContain("includeInline", said);
    }

    [Fact]
    public async Task Save_all_on_a_message_with_only_inline_images_saves_them()
    {
        // The reporter's case: all=true on a message whose one picture was in the body.
        var w = Tools([File("i1", "image001.png", "image/png", inline: true)]);

        var said = await w.Tools.SaveAttachment(w.Handle, all: true);

        Assert.Equal(["i1"], Assert.Single(w.Minted).Select(d => d.AttachmentId));
        Assert.DoesNotContain("has no attachments", said);
    }
}
