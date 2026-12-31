using System.Net;
using OutPost2.Core.Mail;

namespace OutPost2.Infrastructure.Mail;

/// <summary>
/// A body the caller wrote, in the shape each provider sends (OP2-306). One place, so that
/// Graph, Gmail, the attachment senders and replies cannot drift apart on what "text" or
/// "html" means.
/// <para>
/// On HTML the caller passes: it goes out as given. Outpost does not sanitise it, for three
/// reasons. The caller is the user's own agent, sending as the user, which could already
/// write anything it liked into a Markdown body and is trusted with the send itself. Every
/// mail client strips script and active content from HTML mail, because every inbox already
/// receives hostile HTML from strangers. And the alternative is a hand-rolled sanitiser over
/// markup — the kind of filter that gets bypassed — guarding against the caller rather than
/// against a sender. What it must never do is escape or render the HTML a second time, which
/// is what would turn a caller's table into visible tags.
/// </para>
/// </summary>
public static class MailBody
{
    /// <summary>Graph's <c>body</c>: a content type and the content in it.</summary>
    public static (string ContentType, string Content) ForGraph(string body, MailBodyFormat format) => format switch
    {
        MailBodyFormat.Text => ("Text", body),
        MailBodyFormat.Html => ("HTML", body),
        _ => ("HTML", MarkdownToHtml.Render(body)),
    };

    /// <summary>
    /// The body as HTML, for where it has to sit inside an HTML document — above the quoted
    /// original in a reply or forward. Text is escaped and keeps its line breaks and spacing,
    /// so it still reads exactly as written; it is never interpreted as Markdown.
    /// </summary>
    public static string AsHtml(string body, MailBodyFormat format) => format switch
    {
        MailBodyFormat.Text => PreservedText(body),
        MailBodyFormat.Html => body,
        _ => MarkdownToHtml.Render(body),
    };

    /// <summary>Plain text in HTML, escaped, with its whitespace kept as written.</summary>
    public static string PreservedText(string text) =>
        "<div style=\"white-space:pre-wrap\">" + WebUtility.HtmlEncode(text) + "</div>";
}
