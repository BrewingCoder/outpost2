using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OutPost2.Core.Connections;
using OutPost2.Infrastructure.Mail;

namespace OutPost2.Tests.Mail;

/// <summary>
/// Two defects filed on 2026-11-12, during the Outlook degradation. Between them they are
/// why a provider outage got reported as tool bugs: neither error could say which it was.
/// <para>
/// <b>OP2-303</b> — reading a forward returned the forwarder's cover note and nothing else.
/// Not a parsing failure: <c>uniqueBody</c> is asked for deliberately, so that a ten-reply
/// thread does not dump ten copies of itself into context — and to Graph a forward's
/// original IS quoted history. So the one part a forward exists to carry was the part being
/// deleted, and <c>list_attachments</c> reported nothing either, leaving it unreachable.
/// </para>
/// <para>
/// <b>OP2-301</b> — a failure rendered as "could not list the folders —", ending at the
/// dash, because Graph answered with an error object whose message was an empty string.
/// </para>
/// </summary>
public class ForwardedBodyTests
{
    private static readonly Connection Work = new()
    {
        UserId = Guid.Empty, Label = "work", Provider = ProviderKind.Microsoft,
        Instance = "tenant", AuthKind = AuthKind.OAuth2, SealedCredential = "sealed",
        State = ConnectionState.Active,
    };

    private sealed class Transport(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(respond(r.RequestUri!.AbsoluteUri));
    }

    private sealed class OneClient(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Tokens : IMicrosoftConnectionServiceAccessor
    {
        public Task<string?> GetAccessTokenAsync(Connection c, CancellationToken ct = default) =>
            Task.FromResult<string?>("token");
    }

    private static MailService Service(Func<string, HttpResponseMessage> respond) =>
        new(new Tokens(), new OneClient(new Transport(respond)), NullLogger<MailService>.Instance);

    private static HttpResponseMessage Ok(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>All uniqueBody carries on a forward: the sender's own covering line.</summary>
    private const string Cover = "Sorry, I forgot to cc you.";

    /// <summary>What body carries: the cover note with the forwarded original beneath it.</summary>
    private const string Whole =
        "Sorry, I forgot to cc you.\n\nBegin forwarded message:\n\n" +
        "From: Jane Roe\nSubject: the actual complaint\n\n" +
        "The dishwasher has flooded the utility room for the third time this month.";

    private static HttpResponseMessage Message(string subject) => Ok($$"""
        {
          "id": "AAMk",
          "subject": {{JsonSerializer.Serialize(subject)}},
          "from": { "emailAddress": { "name": "Selena", "address": "s@example.com" } },
          "toRecipients": [],
          "ccRecipients": [],
          "receivedDateTime": "2026-10-30T22:27:48Z",
          "isRead": true,
          "hasAttachments": false,
          "uniqueBody": { "contentType": "text", "content": {{JsonSerializer.Serialize(Cover)}} },
          "body":       { "contentType": "text", "content": {{JsonSerializer.Serialize(Whole)}} }
        }
        """);

    // ── OP2-303 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_forward_keeps_the_message_it_forwards()
    {
        // The reported case exactly: the forwarded original was the entire point of the
        // message, and it was the only part that did not survive.
        var mail = Service(_ => Message("Fw: Scott on Sunday for the final Disaster Recovery wiring"));

        var m = await mail.ReadAsync(Work, "AAMk");

        Assert.NotNull(m);
        Assert.Contains("the actual complaint", m!.Body);
        Assert.Contains("flooded the utility room", m.Body);
        Assert.False(m.QuotedHistoryStripped);
        Assert.Equal(0, m.StrippedHistoryChars);
    }

    [Theory]
    [InlineData("FW: x")]
    [InlineData("Fwd: x")]
    [InlineData("FWD: x")]
    [InlineData("  fw: x")]
    public async Task Every_spelling_of_a_forward_counts(string subject)
    {
        var mail = Service(_ => Message(subject));

        var m = await mail.ReadAsync(Work, "AAMk");

        Assert.Contains("the actual complaint", m!.Body);
    }

    [Fact]
    public async Task A_reply_to_a_forward_still_strips_the_history()
    {
        // Only the OUTERMOST prefix decides. Here the newest content genuinely is the
        // point, so the thread below stays out — otherwise fixing OP2-303 would undo the
        // reason uniqueBody is requested at all.
        var mail = Service(_ => Message("RE: FW: Scott on Sunday"));

        var m = await mail.ReadAsync(Work, "AAMk");

        Assert.DoesNotContain("the actual complaint", m!.Body);
        Assert.True(m.QuotedHistoryStripped);
    }

    [Fact]
    public async Task A_stripped_message_says_how_much_it_left_out()
    {
        // The silence was half the defect. A body that simply stops reads exactly like a
        // message that had nothing more in it, so nothing told the caller to look further
        // — and the caller went back to the user for text sitting in their own mailbox.
        var mail = Service(_ => Message("RE: FW: Scott on Sunday"));

        var m = await mail.ReadAsync(Work, "AAMk");

        Assert.True(m!.StrippedHistoryChars > 0,
            "a message whose history was dropped must be able to say so");
    }

    [Fact]
    public async Task Full_returns_everything_even_on_a_reply()
    {
        var mail = Service(_ => Message("RE: FW: Scott on Sunday"));

        var m = await mail.ReadAsync(Work, "AAMk", full: true);

        Assert.Contains("the actual complaint", m!.Body);
        Assert.False(m.QuotedHistoryStripped);
    }

    // ── the history note only when there was history ─────────────────────────

    private static HttpResponseMessage Html(string subject, string unique, string body) => Ok($$"""
        {
          "id": "AAMk",
          "subject": {{JsonSerializer.Serialize(subject)}},
          "from": { "emailAddress": { "name": "Selena", "address": "s@example.com" } },
          "toRecipients": [],
          "ccRecipients": [],
          "receivedDateTime": "2026-10-30T22:27:48Z",
          "isRead": true,
          "hasAttachments": false,
          "uniqueBody": { "contentType": "html", "content": {{JsonSerializer.Serialize(unique)}} },
          "body":       { "contentType": "html", "content": {{JsonSerializer.Serialize(body)}} }
        }
        """);

    [Fact]
    public async Task A_message_with_no_history_does_not_claim_some_when_only_the_markup_differs()
    {
        // uniqueBody is a fragment and body the whole document, so the same words convert
        // with different breaks and spacing. A raw length difference called that "quoted
        // history left out" on a message that has none.
        const string unique = "<div>Hello Sam,</div><div>see you at 3 on Thursday.</div>";
        const string body =
            "<html><head><style>p { margin: 0 }</style></head><body>"
          + "<div dir=\"ltr\"><p>Hello   Sam,</p>\n\n<p>see you at 3\n on Thursday.</p></div>"
          + "<p>&nbsp;</p><div>\u200B</div></body></html>";
        var mail = Service(_ => Html("RE: Thursday", unique, body));

        var m = await mail.ReadAsync(Work, "AAMk");

        Assert.Contains("see you at 3", m!.Body);
        Assert.True(m.QuotedHistoryStripped);
        Assert.Equal(0, m.StrippedHistoryChars);
    }

    [Fact]
    public async Task Real_history_below_html_still_counts()
    {
        const string unique = "<div>Yes, 3pm works.</div>";
        const string body = "<html><body><div>Yes, 3pm works.</div><hr>"
                          + "<div>From: Sam<br>Can we move Thursday's call?</div></body></html>";
        var mail = Service(_ => Html("RE: Thursday", unique, body));

        var m = await mail.ReadAsync(Work, "AAMk");

        Assert.DoesNotContain("Can we move", m!.Body);
        Assert.True(m.StrippedHistoryChars > 0);
    }

    // ── OP2-301 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_error_with_an_empty_message_still_names_a_cause()
    {
        // What Graph actually answered during the outage. GetString() returns "" rather
        // than null for an empty JSON string, so the old `?? status` never fired and the
        // caller was handed a sentence that stopped at the dash.
        var mail = Service(_ => new HttpResponseMessage(HttpStatusCode.GatewayTimeout)
        {
            Content = new StringContent(
                """{"error":{"code":"UnknownError","message":""}}""",
                Encoding.UTF8, "application/json"),
        });

        var ex = await Assert.ThrowsAsync<MailException>(() => mail.ListFoldersAsync(Work));

        Assert.Contains("UnknownError", ex.Message);
        Assert.False(ex.Message.TrimEnd().EndsWith('—'),
            "an error naming no cause cannot be acted on, nor told apart from a defect of ours");
    }

    [Fact]
    public async Task An_error_with_no_json_at_all_still_names_a_cause()
    {
        var mail = Service(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html>502 Bad Gateway</html>", Encoding.UTF8, "text/html"),
        });

        var ex = await Assert.ThrowsAsync<MailException>(() => mail.ListFoldersAsync(Work));

        Assert.Contains("502", ex.Message);
        Assert.False(ex.Message.TrimEnd().EndsWith('—'));
    }
}
