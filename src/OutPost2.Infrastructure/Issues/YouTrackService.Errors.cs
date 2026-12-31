using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace OutPost2.Infrastructure.Issues;

/// <summary>
/// YouTrack said no, and said why (OP2-342).
/// <para>
/// Before this, every call that could be refused ended in <c>EnsureSuccessStatusCode()</c>,
/// which throws an <see cref="HttpRequestException"/> the tools did not catch — so the MCP
/// SDK answered "An error occurred invoking 'create_issue'" and YouTrack's own explanation
/// ("Subsystem is required") was thrown away. Six attempts in a row could not find out why.
/// </para>
/// <para>
/// An <see cref="InvalidOperationException"/> because that is what every issue tool already
/// catches and returns as text, scrubbed. The message is composed here so it reads the same
/// from every tool; <see cref="Reason"/> is YouTrack's own words — provider text, already
/// shortened, stripped of control characters and of the instance address and token — and
/// <see cref="Detail"/> is ours, built from the project's field definitions.
/// </para>
/// </summary>
public sealed class YouTrackRefusedException(string what, int status, string? reason, string? detail = null)
    : InvalidOperationException(Compose(what, status, reason, detail))
{
    /// <summary>What was being done, in words: "the new issue", "the comment".</summary>
    public string What { get; } = what;

    public int Status { get; } = status;

    /// <summary>YouTrack's own explanation, untrusted, or null when it gave none worth quoting.</summary>
    public string? Reason { get; } = reason;

    /// <summary>Anything this server adds: the required fields not given, for instance.</summary>
    public string? Detail { get; } = detail;

    private static string Compose(string what, int status, string? reason, string? detail)
    {
        var head = status switch
        {
            401 or 403 => $"YouTrack refused {what} (HTTP {status}): this connection is not allowed to do that",
            404 => $"YouTrack could not find what {what} refers to (HTTP 404)",
            >= 500 => $"YouTrack failed on {what} (HTTP {status})",
            _ => $"YouTrack refused {what} (HTTP {status})",
        };

        var said = reason is null
            ? status >= 500 ? " and gave no reason. The problem is on YouTrack's side; it may work if tried again shortly." : " and gave no reason."
            : $". YouTrack said: \"{reason}\".";

        return head + said + (detail is null ? "" : " " + detail);
    }
}

public sealed partial class YouTrackService
{
    /// <summary>How much of YouTrack's explanation is quoted. Enough for a list of field names.</summary>
    public const int MaxReasonLength = 300;

    /// <summary>
    /// Returns when <paramref name="resp"/> succeeded; otherwise throws
    /// <see cref="YouTrackRefusedException"/> carrying YouTrack's reason. The single place a
    /// non-success status becomes words — every call that can be refused goes through it.
    /// </summary>
    private static async Task EnsureOkAsync(
        HttpClient http, HttpResponseMessage resp, string what, CancellationToken ct, string? detail = null)
    {
        if (resp.IsSuccessStatusCode) return;
        throw await RefusedAsync(http, resp, what, ct, detail);
    }

    private static async Task<YouTrackRefusedException> RefusedAsync(
        HttpClient http, HttpResponseMessage resp, string what, CancellationToken ct, string? detail = null) =>
        new(what, (int)resp.StatusCode, await ErrorTextAsync(resp, ct, http), detail);

    /// <summary>A GET whose failure is reported in YouTrack's words rather than as a bare status.</summary>
    private static async Task<T?> GetJsonAsync<T>(HttpClient http, string url, string what, CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, ct);
        await EnsureOkAsync(http, resp, what, ct);
        return await ReadOkJsonAsync<T>(resp, what, ct);
    }

    /// <summary>
    /// The body of a successful answer as <typeparamref name="T"/>, or
    /// <see cref="Unreadable"/> when it is not JSON of that shape.
    /// <para>
    /// A 200 is not proof of a YouTrack answer: a connection whose address points at the web
    /// app rather than the API, a sign-in page, or a proxy's challenge all answer 200 with
    /// HTML. Unguarded, that surfaced as a <see cref="JsonException"/> no tool catches, and the
    /// model was back to "An error occurred invoking …" (PR #25 review).
    /// </para>
    /// </summary>
    private static async Task<T?> ReadOkJsonAsync<T>(HttpResponseMessage resp, string what, CancellationToken ct)
    {
        try { return await resp.Content.ReadFromJsonAsync<T>(ct); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { throw Unreadable(what); }
    }

    /// <summary>
    /// A successful status with a body that is not the data asked for. Nothing of the body is
    /// repeated: it is most likely an HTML page, and nobody's words worth quoting.
    /// </summary>
    internal static InvalidOperationException Unreadable(string what) => new(
        $"YouTrack answered {what} with HTTP 200 but not with the data asked for (the reply was not YouTrack's JSON). "
        + "The connection's address may point somewhere other than YouTrack's API, or a sign-in or proxy page "
        + "answered in its place; the connection may need to be checked or added again.");

    /// <summary>
    /// YouTrack's own words for an error, or null when there are none worth quoting.
    /// <para>
    /// YouTrack answers errors as <c>{"error": "...", "error_description": "..."}</c>; the
    /// description is the sentence a person can act on, so it is preferred. A body that is not
    /// JSON is quoted only on a 4xx and only when it is not an HTML page — a proxy's error page
    /// or a server's stack trace says nothing the caller can use.
    /// </para>
    /// <para>
    /// What comes back is shortened to <see cref="MaxReasonLength"/>, flattened (no control
    /// characters), and has the connection's address and token taken out when
    /// <paramref name="http"/> is given: the text is the provider's, and it is about to be
    /// shown to a model and very possibly repeated to a user.
    /// </para>
    /// </summary>
    private static async Task<string?> ErrorTextAsync(HttpResponseMessage resp, CancellationToken ct, HttpClient? http = null)
    {
        string body;
        try { body = await resp.Content.ReadAsStringAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        if (string.IsNullOrWhiteSpace(body)) return null;

        string? text = null;
        var json = false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            json = true;
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var name in (string[])["error_description", "error", "message"])
                    if (doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(v.GetString()))
                    {
                        text = v.GetString();
                        break;
                    }
        }
        catch (JsonException) { /* not JSON: an HTML page from a proxy, most likely */ }

        if (!json && (int)resp.StatusCode is >= 400 and < 500 && !body.TrimStart().StartsWith('<'))
            text = body;

        if (string.IsNullOrWhiteSpace(text)) return null;
        var clean = Short(Redact(Flat(text), http));
        return clean.Length == 0 ? null : clean;
    }

    /// <summary>Control characters, newlines included, become spaces; runs of space collapse.</summary>
    private static string Flat(string s)
    {
        var sb = new StringBuilder(s.Length);
        var space = false;
        foreach (var ch in s)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) space = true;
                continue;
            }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>
    /// The connection's token and address, taken out of provider text. YouTrack has no reason
    /// to echo either, but an error that quotes the request it refused would, and the token
    /// in particular must never reach a conversation.
    /// </summary>
    private static string Redact(string s, HttpClient? http)
    {
        if (http is null) return s;

        var swaps = new List<(string Find, string Put)>();
        if (http.DefaultRequestHeaders.Authorization?.Parameter is { Length: >= 8 } token)
            swaps.Add((token, "[credential]"));
        if (http.BaseAddress is { } b)
        {
            swaps.Add((b.GetLeftPart(UriPartial.Authority), "[YouTrack]"));
            swaps.Add((b.Authority, "[YouTrack]"));
            if (b.Host.Length >= 4) swaps.Add((b.Host, "[YouTrack]"));
        }

        foreach (var (find, put) in swaps.OrderByDescending(x => x.Find.Length))
            s = s.Replace(find, put, StringComparison.OrdinalIgnoreCase);
        return s;
    }

    private static string Short(string s) =>
        s.Length <= MaxReasonLength ? s.Trim() : s[..MaxReasonLength].Trim() + "…";

    private static string Said(string? text) => string.IsNullOrWhiteSpace(text) ? "" : $" (\"{text}\")";

    /// <summary>True for a refusal about the request's content, as opposed to access or YouTrack itself.</summary>
    private static bool IsContentRefusal(HttpStatusCode s) =>
        (int)s is >= 400 and < 500 && s is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
}
