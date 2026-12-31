using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using OutPost2.Core.Calendar;
using OutPost2.Core.Connections;
using OutPost2.Core.Files;
using OutPost2.Core.Mail;
using OutPost2.Infrastructure.Calendar;
using OutPost2.Infrastructure.Connections;
using OutPost2.Infrastructure.Files;
using OutPost2.Infrastructure.Jobs;
using OutPost2.Infrastructure.Mail;
using OutPost2.Web.Mcp;

namespace OutPost2.Tests.Mail;

/// <summary>
/// Choosing how a body goes out (OP2-306). Every send rendered the body from Markdown to
/// HTML, with no way round it: a message of source code arrived garbled, and the only
/// workaround was attaching it as a .txt file. These assert what actually goes on the wire
/// — Graph's JSON, and the MIME a Gmail recipient would parse — for each format, on every
/// path that composes a body.
/// </summary>
public sealed class BodyFormatTests
{
    /// <summary>
    /// The kind of body that broke: indentation, Markdown-looking punctuation and markup
    /// characters that must all arrive exactly as written.
    /// </summary>
    private const string Code = "def greet(name):\n    # **not bold**, `not code`\n    if a < b and c > d:\n        return f\"<b>{name}</b> & co\"\n\n- not a bullet\n";

    private const string CallerHtml = "<table><tr><td style=\"color:red\">Q3 &amp; Q4</td></tr></table>";

    // ── what callers say ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, MailBodyFormat.Markdown)]
    [InlineData("", MailBodyFormat.Markdown)]
    [InlineData("markdown", MailBodyFormat.Markdown)]
    [InlineData(" Markdown ", MailBodyFormat.Markdown)]
    [InlineData("text", MailBodyFormat.Text)]
    [InlineData("plain", MailBodyFormat.Text)]
    [InlineData("TEXT", MailBodyFormat.Text)]
    [InlineData("html", MailBodyFormat.Html)]
    [InlineData("HTML", MailBodyFormat.Html)]
    public void What_callers_say_is_understood(string? said, MailBodyFormat expected)
    {
        Assert.Null(MailTools.BodyFormatProblem(said, out var format));
        Assert.Equal(expected, format);
    }

    [Theory]
    [InlineData("rtf")]
    [InlineData("txt-ish")]
    public void Anything_else_is_refused_listing_the_valid_values(string said)
    {
        // Quietly rendering it as Markdown would be the very breakage a caller asking for
        // plain text was trying to avoid.
        var problem = MailTools.BodyFormatProblem(said, out _);

        Assert.NotNull(problem);
        Assert.Contains("markdown", problem);
        Assert.Contains("text", problem);
        Assert.Contains("html", problem);
        Assert.Contains("Nothing was sent", problem);
    }

    // ── Graph ────────────────────────────────────────────────────────────────

    private static readonly Connection Work = new()
    {
        UserId = Guid.Empty, Label = "work", Provider = ProviderKind.Microsoft,
        Instance = "tenant", AuthKind = AuthKind.OAuth2, SealedCredential = "sealed",
        State = ConnectionState.Active,
    };

    private sealed record Call(string Method, string Url, string? Body);

    private sealed class Graph(Func<Call, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var call = new Call(r.Method.Method, r.RequestUri!.AbsoluteUri,
                r.Content is null ? null : await r.Content.ReadAsStringAsync(ct));
            lock (Calls) Calls.Add(call);
            return respond(call);
        }
    }

    private sealed class OneClient(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class MsTokens : IMicrosoftConnectionServiceAccessor
    {
        public Task<string?> GetAccessTokenAsync(Connection c, CancellationToken ct = default) =>
            Task.FromResult<string?>("token");
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (MailService Mail, Graph Wire) GraphMail(Func<Call, HttpResponseMessage> respond)
    {
        var wire = new Graph(respond);
        return (new MailService(new MsTokens(), new OneClient(wire), NullLogger<MailService>.Instance), wire);
    }

    /// <summary>The <c>body</c> object of a Graph message, wherever in the payload it sits.</summary>
    private static (string ContentType, string Content) GraphBody(string? json)
    {
        var root = JsonDocument.Parse(json!).RootElement;
        var body = (root.TryGetProperty("message", out var m) ? m : root).GetProperty("body");
        return (body.GetProperty("contentType").GetString()!, body.GetProperty("content").GetString()!);
    }

    [Fact]
    public async Task Text_goes_to_graph_as_text_exactly_as_written()
    {
        var (mail, wire) = GraphMail(_ => new HttpResponseMessage(HttpStatusCode.Accepted));

        await mail.SendAsync(Work, new OutgoingMail
        {
            To = ["a@example.com"], Subject = "the script", Body = Code, Format = MailBodyFormat.Text,
        });

        var (type, content) = GraphBody(Assert.Single(wire.Calls).Body);
        Assert.Equal("Text", type);
        Assert.Equal(Code, content);
    }

    [Fact]
    public async Task Html_goes_to_graph_as_given_not_escaped_or_rendered_again()
    {
        var (mail, wire) = GraphMail(_ => new HttpResponseMessage(HttpStatusCode.Accepted));

        await mail.SendAsync(Work, new OutgoingMail
        {
            To = ["a@example.com"], Subject = "figures", Body = CallerHtml, Format = MailBodyFormat.Html,
        });

        var (type, content) = GraphBody(Assert.Single(wire.Calls).Body);
        Assert.Equal("HTML", type);
        Assert.Equal(CallerHtml, content);
    }

    [Fact]
    public async Task The_default_is_still_markdown_rendered_to_html()
    {
        // Existing callers pass no format and must see no change at all.
        var (mail, wire) = GraphMail(_ => new HttpResponseMessage(HttpStatusCode.Accepted));

        await mail.SendAsync(Work, new OutgoingMail { To = ["a@example.com"], Subject = "s", Body = "Bring **the figures**." });

        var (type, content) = GraphBody(Assert.Single(wire.Calls).Body);
        Assert.Equal("HTML", type);
        Assert.Equal(MarkdownToHtml.Render("Bring **the figures**."), content);
        Assert.Contains("<strong>the figures</strong>", content);
    }

    private const string Draft = """
        {
          "id": "draft-1", "subject": "RE: Script",
          "from": { "emailAddress": { "name": "Me", "address": "me@example.com" } },
          "toRecipients": [ { "emailAddress": { "name": "Ann", "address": "ann@example.com" } } ],
          "ccRecipients": [],
          "receivedDateTime": "2026-11-03T01:00:00Z", "isRead": true, "hasAttachments": false,
          "body": { "contentType": "html", "content": "<html><body><p>the original</p></body></html>" }
        }
        """;

    private static HttpResponseMessage DraftThenOk(Call c) =>
        c.Url.Contains("/createReply") || c.Url.Contains("/createForward")
            ? Json(Draft, HttpStatusCode.Created)
            : new HttpResponseMessage(HttpStatusCode.Accepted);

    [Fact]
    public async Task A_text_reply_goes_above_the_thread_escaped_and_never_rendered()
    {
        var (mail, wire) = GraphMail(DraftThenOk);

        await mail.SendReplyAsync(Work, "m1", ReplyKind.Sender, Code, format: MailBodyFormat.Text);

        var (type, content) = GraphBody(Assert.Single(wire.Calls, c => c.Method == "PATCH").Body);
        Assert.Equal("HTML", type);   // the quoted thread is HTML, and stays so
        Assert.Contains(MailBody.PreservedText(Code), content);
        Assert.Contains("**not bold**", content);
        Assert.DoesNotContain("<strong>", content);
        Assert.DoesNotContain("<li>", content);
        Assert.Contains("&lt;b&gt;{name}&lt;/b&gt; &amp; co", content);
        Assert.Contains("<p>the original</p>", content);
        Assert.True(content.IndexOf("not bold", StringComparison.Ordinal) < content.IndexOf("the original", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_html_forward_carries_the_callers_html_as_given()
    {
        var (mail, wire) = GraphMail(DraftThenOk);

        await mail.SendReplyAsync(Work, "m1", ReplyKind.Forward, CallerHtml, ["bob@example.com"],
            format: MailBodyFormat.Html);

        var (_, content) = GraphBody(Assert.Single(wire.Calls, c => c.Method == "PATCH").Body);
        Assert.Contains(CallerHtml, content);
        Assert.DoesNotContain("&lt;table", content);
    }

    [Fact]
    public async Task A_reply_with_no_format_is_rendered_as_it_always_was()
    {
        var (mail, wire) = GraphMail(DraftThenOk);

        await mail.SendReplyAsync(Work, "m1", ReplyKind.Sender, "**Yes.**");

        var (_, content) = GraphBody(Assert.Single(wire.Calls, c => c.Method == "PATCH").Body);
        Assert.Contains(MarkdownToHtml.Render("**Yes.**"), content);
    }

    // ── Graph, with attachments, from the job queue ──────────────────────────

    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7 synthetic");

    private sealed class Staged(Dictionary<Guid, byte[]> bytes) : IStagingService
    {
        public Task<Stream> OpenAsync(StagedFile file, CancellationToken ct = default) =>
            Task.FromResult<Stream>(new MemoryStream(bytes[file.Id]));
        public Task<Stream> OpenRangeAsync(StagedFile file, long from, long toInclusive, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<StagedFile> UploadAsync(Guid u, string n, string f, string c, Stream s, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<StagedFile>> ListAsync(Guid u, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<StagedFile?> FindByNameAsync(Guid u, string n, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(Guid u, Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> PurgeExpiredAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static StagedFile File(string name) => new()
    {
        UserId = Guid.Empty, Name = name, FileName = name, ContentType = "application/pdf",
        SizeBytes = Pdf.Length, StorageKey = "k", ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
    };

    [Theory]
    [InlineData(MailBodyFormat.Text, "Text")]
    [InlineData(MailBodyFormat.Html, "HTML")]
    public async Task A_graph_send_with_attachments_keeps_the_body_as_written(MailBodyFormat format, string graphType)
    {
        var wire = new Graph(c =>
            c.Url.EndsWith("/send") ? new HttpResponseMessage(HttpStatusCode.Accepted)
            : c.Method == "POST" && c.Url.EndsWith("me/messages") ? Json("""{"id":"draft-1"}""", HttpStatusCode.Created)
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var f = File("report.pdf");
        var sender = new LargeAttachmentSender(new MsTokens(), new Staged(new() { [f.Id] = Pdf }), new OneClient(wire),
            NullLogger<LargeAttachmentSender>.Instance);
        var body = format == MailBodyFormat.Text ? Code : CallerHtml;

        var outcome = await sender.SendAsync(Work, new OutgoingMail
        {
            To = ["a@example.com"], Subject = "report", Body = body, Format = format,
        }, [f]);

        Assert.True(outcome.Ok, outcome.Error);
        var draft = Assert.Single(wire.Calls, c => c.Method == "POST" && c.Url.EndsWith("me/messages"));
        Assert.Equal((graphType, body), GraphBody(draft.Body));
    }

    // ── Gmail ────────────────────────────────────────────────────────────────

    private const string Me = "me@example.com";

    private static readonly Connection Personal = new()
    {
        UserId = Guid.Empty, Label = "personal", Provider = ProviderKind.Google, Instance = "google",
        AuthKind = AuthKind.OAuth2, SealedCredential = "sealed", State = ConnectionState.Active,
        AccountIdentifier = Me,
    };

    /// <summary>A fake Gmail that parses what it is sent, as a receiving client would.</summary>
    private sealed class Gmail : HttpMessageHandler
    {
        public List<MimeMessage> Sent { get; } = [];
        public Func<string, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var url = r.RequestUri!.AbsoluteUri;
            if (r.Method == HttpMethod.Post && url.Contains("/upload/gmail/v1/users/me/messages/send"))
            {
                var parts = ((MultipartContent)r.Content!).ToList();
                await using var raw = await parts[1].ReadAsStreamAsync(ct);
                var message = await MimeMessage.LoadAsync(raw, ct);
                lock (Sent) Sent.Add(message);
                return Json("""{"id":"sent-1","threadId":"thread-9","labelIds":["SENT"]}""");
            }
            return Respond(url);
        }
    }

    private sealed class GTokens : IGoogleTokenAccessor
    {
        public Task<string?> GetAccessTokenAsync(Connection connection, CancellationToken ct = default) =>
            Task.FromResult<string?>("ya29.synthetic");
    }

    private static (GmailService Mail, Gmail Wire) GmailMail()
    {
        var wire = new Gmail();
        return (new GmailService(new GTokens(), new OneClient(wire), NullLogger<GmailService>.Instance), wire);
    }

    /// <summary>MIME carries CRLF line endings, as RFC 5322 requires; compared without them.</summary>
    private static string Lf(string s) => s.ReplaceLineEndings("\n");

    private static string B64Url(string s) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string H(string name, string value) =>
        $$"""{"name":{{JsonSerializer.Serialize(name)}},"value":{{JsonSerializer.Serialize(value)}}}""";

    private static readonly string Original = $$"""
        {"id":"18c1","threadId":"thread-9","labelIds":["INBOX"],"internalDate":"1762162200000",
         "payload":{"partId":"","mimeType":"text/html","filename":"",
           "headers":[{{H("From", "Ann <ann@example.com>")}},{{H("To", Me)}},{{H("Subject", "Script")}},
                      {{H("Date", "Mon, 3 Nov 2026 09:00:00 +0000")}},{{H("Message-ID", "<orig@example.com>")}},
                      {{H("Content-Type", "text/html; charset=UTF-8")}}],
           "body":{"size":20,"data":"{{B64Url("<div>the original</div>")}}"} } }
        """;

    [Fact]
    public async Task Text_goes_to_gmail_as_a_single_plain_part_exactly_as_written()
    {
        var (mail, wire) = GmailMail();

        await mail.SendAsync(Personal, new OutgoingMail
        {
            To = ["ann@example.com"], Subject = "the script", Body = Code, Format = MailBodyFormat.Text,
        });

        var m = Assert.Single(wire.Sent);
        var part = Assert.IsType<TextPart>(m.Body);
        Assert.True(part.IsPlain);
        Assert.Equal(Code, Lf(part.Text));   // MIME lines end CRLF on the wire; the text is otherwise untouched
        Assert.Null(m.HtmlBody);   // no HTML anywhere to drift from what was written
    }

    [Fact]
    public async Task Html_goes_to_gmail_as_given_with_a_plain_alternative()
    {
        var (mail, wire) = GmailMail();

        await mail.SendAsync(Personal, new OutgoingMail
        {
            To = ["ann@example.com"], Subject = "figures", Body = CallerHtml, Format = MailBodyFormat.Html,
        });

        var m = Assert.Single(wire.Sent);
        Assert.IsType<MultipartAlternative>(m.Body);
        Assert.Equal(CallerHtml, m.HtmlBody);
        Assert.Contains("Q3 & Q4", m.TextBody);
    }

    [Fact]
    public async Task A_text_reply_from_gmail_is_escaped_above_the_quote_and_never_rendered()
    {
        var (mail, wire) = GmailMail();
        wire.Respond = url => url.Contains("/messages/18c1?format=full") ? Json(Original) : new HttpResponseMessage(HttpStatusCode.NotFound);

        await mail.SendReplyAsync(Personal, "18c1", ReplyKind.Sender, Code, format: MailBodyFormat.Text);

        var html = Lf(Assert.Single(wire.Sent).HtmlBody!);
        Assert.StartsWith(MailBody.PreservedText(Code), html);
        Assert.DoesNotContain("<strong>", html);
        Assert.Contains("the original", html);
    }

    [Fact]
    public async Task A_gmail_send_with_attachments_in_text_is_plain_text_and_the_file()
    {
        var wire = new Gmail();
        var f = File("report.pdf");
        var sender = new GmailAttachmentSender(new GTokens(), new Staged(new() { [f.Id] = Pdf }), new OneClient(wire),
            NullLogger<GmailAttachmentSender>.Instance);

        var outcome = await sender.SendAsync(Personal, new OutgoingMail
        {
            To = ["ann@example.com"], Subject = "report", Body = Code, Format = MailBodyFormat.Text,
        }, [f]);

        Assert.True(outcome.Ok, outcome.Error);
        var m = Assert.Single(wire.Sent);
        Assert.Equal(Code, Lf(m.TextBody));
        Assert.Null(m.HtmlBody);
        Assert.Equal("report.pdf", Assert.IsType<MimePart>(Assert.Single(m.Attachments)).FileName);
    }

    // ── queued sends ─────────────────────────────────────────────────────────

    [Fact]
    public void A_send_queued_before_this_change_still_reads_as_markdown()
    {
        // Jobs outlive deploys. A payload written by the old code has no BodyFormat and
        // must read as what it was always sent as.
        var old = """
            {"ConnectionId":"00000000-0000-0000-0000-000000000001","To":["a@example.com"],
             "Cc":[],"Subject":"s","Body":"b","AttachmentIds":[],"Importance":0}
            """;

        Assert.Equal(MailBodyFormat.Markdown, JsonSerializer.Deserialize<SendMailPayload>(old)!.BodyFormat);
    }

    [Fact]
    public void A_queued_text_send_keeps_its_format()
    {
        var payload = new SendMailPayload(Guid.NewGuid(), ["a@example.com"], [], "s", "b", [], MailImportance.Normal, MailBodyFormat.Text);
        Assert.Equal(MailBodyFormat.Text, JsonSerializer.Deserialize<SendMailPayload>(JsonSerializer.Serialize(payload))!.BodyFormat);
    }

    // ── the calendar's invitation body ───────────────────────────────────────

    [Fact]
    public async Task An_invitation_body_can_go_as_plain_text_too()
    {
        var wire = new Graph(c =>
            c.Url.Contains("mailboxSettings") ? Json("""{"timeZone":"UTC"}""")
            : c.Method == "POST" && c.Url.Contains("me/events") ? Json("""
                {"id":"ev-1","subject":"Review","start":{"dateTime":"2026-11-03T14:00:00","timeZone":"UTC"},
                 "end":{"dateTime":"2026-11-03T14:30:00","timeZone":"UTC"},"attendees":[]}
                """, HttpStatusCode.Created)
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var calendar = new CalendarService(new MsTokens(), new OneClient(wire),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<CalendarService>.Instance);

        await calendar.CreateAsync(Work, new OutgoingEvent
        {
            Subject = "Review", Start = new DateTime(2026, 11, 3, 14, 0, 0), End = new DateTime(2026, 11, 3, 14, 30, 0),
            Body = Code, BodyFormat = MailBodyFormat.Text,
        });

        var post = Assert.Single(wire.Calls, c => c.Method == "POST" && c.Url.Contains("me/events"));
        Assert.Equal(("Text", Code), GraphBody(post.Body));
    }
}
