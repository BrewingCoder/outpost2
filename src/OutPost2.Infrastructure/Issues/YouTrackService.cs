using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using OutPost2.Core.Connections;
using OutPost2.Infrastructure.Connections;

namespace OutPost2.Infrastructure.Issues;

public sealed record IssueSummary(string Id, string Key, string Summary, string? State, string? Assignee, string Project);

public sealed record IssueComment(string Author, string Text, DateTimeOffset? At);

/// <summary>
/// Everything the tracker holds about one issue, not a chosen subset.
/// <para>
/// State and Assignee stay named because they are what gets asked for out loud, but they
/// are two custom fields among however many a project defines — Priority, Type, Due date,
/// Fix version, Subsystem, whatever an admin added last week. Picking a fixed list here
/// means every project-specific field is invisible to the conversation, and nothing about
/// it being missing is visible either: the answer just quietly lacks it.
/// </para>
/// </summary>
public sealed record IssueDetail(
    string Id, string Key, string Summary, string? Description, string? State,
    string? Assignee, string Project, string? Reporter,
    DateTimeOffset? Created, DateTimeOffset? Updated, DateTimeOffset? Resolved,
    IReadOnlyList<string> Tags,
    IReadOnlyList<KeyValuePair<string, string>> Fields,
    IReadOnlyList<KeyValuePair<string, string>> Links,
    int CommentCount,
    IReadOnlyList<IssueComment> Comments,
    string? Url)
{
    /// <summary>
    /// Every file on the issue and on its comments, numbered as
    /// <see cref="YouTrackService.NumberAttachments"/> numbers them (OP2-307). A property
    /// rather than another positional parameter so that nothing constructing an issue has to
    /// change to carry it.
    /// </summary>
    public IReadOnlyList<IssueAttachment> Attachments { get; init; } = [];
}

/// <summary>
/// One file on an issue or on one of its comments (OP2-307).
/// <para>
/// <see cref="Number"/> is the selector <c>read_issue_attachment</c> takes, so it has to mean
/// the same thing from one call to the next: attachments are numbered in id order across the
/// issue AND its comments, removed ones included, so a file added later is appended and a
/// file removed keeps its number rather than shifting every number after it. See
/// <see cref="YouTrackService.NumberAttachments"/>.
/// </para>
/// <para>
/// Deliberately carries no link. YouTrack's <c>url</c> is signed — a bearer credential for
/// the file — and a record that holds it is a record somebody will eventually print. The
/// signature is fetched again at the moment the bytes are, and never leaves the service.
/// </para>
/// </summary>
/// <param name="CommentNumber">Position of the comment it is on, #1 being the oldest; null when it is on the issue itself.</param>
/// <param name="OnUnlistedComment">On a comment that is not in the issue's comment list, so it has no number to give.</param>
/// <param name="Removed">
/// YouTrack still reports it with <c>removed: true</c>. It keeps its number so the others do
/// not move, but it is not listed and cannot be opened.
/// </param>
public sealed record IssueAttachment(
    int Number, string Id, string Name, string? MimeType, long SizeBytes,
    string? Author, DateTimeOffset? Created,
    int? CommentNumber,
    bool OnUnlistedComment = false,
    bool Removed = false)
{
    public string HumanSize => SizeBytes switch
    {
        < 1024 => $"{SizeBytes} B",
        < 1024 * 1024 => $"{SizeBytes / 1024.0:0.#} KB",
        _ => $"{SizeBytes / (1024.0 * 1024):0.#} MB",
    };
}

/// <summary>An attachment's bytes, as YouTrack served them and checked against what it said it was.</summary>
public sealed record IssueAttachmentFile(string Name, string? MimeType, byte[] Bytes);

/// <summary>
/// Fetching an attachment was refused or went wrong in a way worth saying in words — a link
/// to another host, a file larger than we will hold, a response that was not the file. The
/// message is ours and carries no token or signed link, so a tool may print it.
/// </summary>
public sealed class YouTrackAttachmentException(string message) : InvalidOperationException(message);

public sealed record ProjectSummary(string Id, string ShortName, string Name);

public interface IYouTrackService
{
    Task<IReadOnlyList<ProjectSummary>> ListProjectsAsync(Connection c, CancellationToken ct = default);
    Task<IReadOnlyList<IssueSummary>> SearchAsync(Connection c, string query, int top = 20, CancellationToken ct = default);
    Task<IssueDetail?> GetIssueAsync(Connection c, string issueKey, CancellationToken ct = default);
    /// <summary>
    /// Creates an issue and returns its key. <paramref name="fields"/> sets custom fields by
    /// name (OP2-344); names and values are matched against the project's own definitions and
    /// refused, with the valid choices, when they do not match. Throws
    /// <see cref="YouTrackRefusedException"/> with YouTrack's reason when YouTrack says no — and,
    /// when the project has required fields that were not given, names them (OP2-342).
    /// </summary>
    Task<string> CreateIssueAsync(
        Connection c, string projectShortName, string summary, string? description,
        IReadOnlyDictionary<string, string>? fields = null, CancellationToken ct = default);

    /// <summary>The custom fields a project defines, with what each takes (OP2-344).</summary>
    Task<(ProjectSummary Project, IReadOnlyList<ProjectField> Fields)> GetProjectFieldsAsync(
        Connection c, string projectShortName, CancellationToken ct = default);
    Task CommentAsync(Connection c, string issueKey, string text, CancellationToken ct = default);
    Task ApplyCommandAsync(Connection c, string issueKey, string command, CancellationToken ct = default);
    Task<ProjectSummary> CreateProjectAsync(Connection c, string name, string shortName, CancellationToken ct = default);

    /// <summary>
    /// The files on an issue and its comments, numbered (OP2-307). Null when there is no
    /// such issue.
    /// </summary>
    Task<IReadOnlyList<IssueAttachment>?> ListIssueAttachmentsAsync(
        Connection c, string issueKey, CancellationToken ct = default);

    /// <summary>
    /// One attachment's original bytes, fetched from the connection's own host (OP2-307).
    /// Null when the issue or the attachment no longer exists. Throws
    /// <see cref="YouTrackAttachmentException"/> when YouTrack points anywhere else, the file
    /// is larger than <paramref name="maxBytes"/>, or what comes back is not the file.
    /// </summary>
    Task<IssueAttachmentFile?> OpenIssueAttachmentAsync(
        Connection c, string issueKey, string attachmentId, long maxBytes, CancellationToken ct = default);

    /// <summary>
    /// Puts files on an issue, or on a new comment carrying them when <paramref name="comment"/>
    /// is given (OP2-307). Reports each file separately and never throws for a refusal.
    /// </summary>
    Task<AttachmentReport> AttachAsync(
        Connection c, string issueKey, IReadOnlyList<AttachmentToSend> files, string? comment,
        CancellationToken ct = default);
}

public sealed partial class YouTrackService(
    IHttpClientFactory httpFactory,
    IConnectionStore connections,
    ILogger<YouTrackService> log) : IYouTrackService
{
    private async Task<HttpClient> ClientAsync(Connection c, CancellationToken ct, string clientName = "youtrack")
    {
        var token = await connections.GetCredentialAsync(c, ct)
            ?? throw new InvalidOperationException($"{c.Label} has no stored token.");

        var http = httpFactory.CreateClient(clientName);
        http.BaseAddress = new Uri(c.Instance.TrimEnd('/') + "/");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        // Cloudflare 1010-blocks unfamiliar agents; the default .NET one is refused.
        http.DefaultRequestHeaders.UserAgent.ParseAdd("OutPost2/1.0");

        // Recorded here rather than per-operation: everything that talks to the service
        // goes through this method, so one call covers them all and none can be missed.
        // Without it "Last used" stays blank forever and the UI cannot tell a live
        // connection from one nobody has touched since the day it was added.
        await connections.TouchAsync(c.Id, ct);

        return http;
    }

    public async Task<IReadOnlyList<ProjectSummary>> ListProjectsAsync(Connection c, CancellationToken ct = default)
    {
        using var http = await ClientAsync(c, ct);
        var r = await GetJsonAsync<List<YtProject>>(http,
            "api/admin/projects?fields=id,name,shortName&$top=200", "the request for the project list", ct);

        return (r ?? []).Select(p => new ProjectSummary(p.Id, p.ShortName ?? "", p.Name ?? "")).ToList();
    }

    public async Task<IReadOnlyList<IssueSummary>> SearchAsync(
        Connection c, string query, int top = 20, CancellationToken ct = default)
    {
        using var http = await ClientAsync(c, ct);

        var url = $"api/issues?query={Uri.EscapeDataString(query)}&$top={Math.Clamp(top, 1, 100)}" +
                  "&fields=id,idReadable,summary,project(shortName),customFields(name,value(name,login,fullName))";

        var r = await GetJsonAsync<List<YtIssue>>(http, url, "the search", ct);
        return (r ?? []).Select(Map).ToList();
    }

    public async Task<IssueDetail?> GetIssueAsync(Connection c, string issueKey, CancellationToken ct = default)
    {
        using var http = await ClientAsync(c, ct);

        // Asking for the fields by name is not optional — YouTrack returns only id and
        // $type otherwise. Anything absent from this list cannot be reported, and that
        // absence is indistinguishable downstream from the issue not having the value.
        var url = $"api/issues/{Uri.EscapeDataString(issueKey)}" +
                  "?fields=id,idReadable,summary,description,project(shortName),reporter(login,fullName)," +
                  "created,updated,resolved,tags(name)," +
                  "customFields(name,value(name,login,fullName,presentation,text,minutes))," +
                  "links(direction,linkType(name,sourceToTarget,targetToSource),issues(idReadable))," +
                  $"attachments({AttachmentFields},comment(id))," +
                  $"comments(id,text,created,author(login,fullName),attachments({AttachmentFields}))";

        using var resp = await http.GetAsync(url, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        await EnsureOkAsync(http, resp, $"the request for {issueKey}", ct);

        var i = await ReadOkJsonAsync<YtIssue>(resp, $"the request for {issueKey}", ct);
        if (i is null) return null;

        var s = Map(i);

        // Every field with a value, State and Assignee included — they are named separately
        // above for the common question, not removed from the record.
        var fields = (i.CustomFields ?? [])
            .Select(f => new { f.Name, Value = f.Describe() })
            .Where(f => !string.IsNullOrWhiteSpace(f.Name) && !string.IsNullOrWhiteSpace(f.Value))
            .Select(f => new KeyValuePair<string, string>(f.Name!, f.Value!))
            .ToList();

        var comments = (i.Comments ?? [])
            .Select(x => new IssueComment(x.Author?.Describe() ?? "?", x.Text ?? "", Moment(x.Created)))
            .ToList();

        return new IssueDetail(
            s.Id, s.Key, s.Summary, i.Description, s.State, s.Assignee, s.Project,
            i.Reporter?.Describe(),
            Moment(i.Created), Moment(i.Updated), Moment(i.Resolved),
            (i.Tags ?? []).Select(t => t.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToList(),
            fields,
            (i.Links ?? []).SelectMany(l => l.Describe()).ToList(),
            comments.Count,
            comments,
            $"{c.Instance.TrimEnd('/')}/issue/{s.Key}")
        {
            Attachments = NumberAttachments(i.Attachments, i.Comments),
        };
    }

    // ── attachments (OP2-307) ────────────────────────────────────────────────

    /// <summary>
    /// What is asked for about each attachment. Never <c>url</c> here: it carries a signature
    /// that works as a credential for the file, and nothing that only lists needs one.
    /// </summary>
    private const string AttachmentFields = "id,name,size,mimeType,created,removed,author(login,fullName)";

    /// <summary>
    /// The largest file this server will hold in memory for one request. A file is fetched
    /// whole so that its length can be checked against what YouTrack said it was — see
    /// <see cref="OpenIssueAttachmentAsync"/> — and that is only sensible up to a point.
    /// </summary>
    public const long MaxAttachmentBytes = 50L * 1024 * 1024;

    public async Task<IReadOnlyList<IssueAttachment>?> ListIssueAttachmentsAsync(
        Connection c, string issueKey, CancellationToken ct = default)
    {
        using var http = await ClientAsync(c, ct);

        var url = $"api/issues/{Uri.EscapeDataString(issueKey)}" +
                  $"?fields=idReadable,attachments({AttachmentFields},comment(id))," +
                  $"comments(id,attachments({AttachmentFields}))";

        using var resp = await http.GetAsync(url, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        await EnsureOkAsync(http, resp, $"the request for {issueKey}'s attachments", ct);

        var i = await ReadOkJsonAsync<YtIssue>(resp, $"the request for {issueKey}'s attachments", ct);
        return i is null ? null : NumberAttachments(i.Attachments, i.Comments);
    }

    /// <summary>
    /// One list, numbered, from the two places YouTrack reports attachments.
    /// <para>
    /// An issue's <c>attachments</c> may or may not include the files on its comments
    /// (it carries a <c>comment</c> reference for those it does), and each comment has its
    /// own list. Both are read and merged by id, so a file is listed once whichever way the
    /// installed version reports it, and one on a comment says which comment.
    /// </para>
    /// <para>
    /// Numbered in id order, compared as numbers part by part (<c>12-3</c> before
    /// <c>12-21</c>), over EVERY entry YouTrack reports — removed ones included. That is what
    /// keeps a <c>#3</c> copied from <c>get_issue</c> pointing at the same file later:
    /// </para>
    /// <list type="bullet">
    /// <item>Removing a file does not renumber the ones after it. Removed entries keep their
    /// number and are marked <see cref="IssueAttachment.Removed"/>; callers hide them and
    /// refuse to open them.</item>
    /// <item>Adding a file appends it. YouTrack gives attachments ids from one increasing
    /// sequence, so a new file always sorts last. Checked read-only against the lab instance
    /// (2026.1) on 2026-12-29: 50 attachments over 8 issues, all of type 12, and id order
    /// matched <c>created</c> order with no inversions — 25 neighbours shared a timestamp
    /// to the millisecond (files uploaded together), which a created-first order could
    /// only have split by id anyway.</item>
    /// <item>A missing <c>created</c> changes nothing. Ordering by date with undated files
    /// last, as before, moved every undated file down a place each time a dated one
    /// arrived.</item>
    /// </list>
    /// <para>
    /// What would still shift numbers is YouTrack dropping an entry from the list entirely
    /// rather than marking it removed; the lab had no removed attachment to check that
    /// against. The id is also accepted as a selector, and that never moves.
    /// </para>
    /// </summary>
    private static IReadOnlyList<IssueAttachment> NumberAttachments(
        List<YtAttachment>? onIssue, List<YtComment>? comments)
    {
        var commentNumber = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var k = 0; k < (comments?.Count ?? 0); k++)
            if (comments![k].Id is { Length: > 0 } cid) commentNumber.TryAdd(cid, k + 1);

        var seen = new Dictionary<string, (YtAttachment A, string? CommentId)>(StringComparer.Ordinal);
        void Add(YtAttachment a, string? commentId)
        {
            if (string.IsNullOrWhiteSpace(a.Id)) return;

            // The comment's own list is the better source of which comment it is on.
            if (seen.TryGetValue(a.Id, out var had) && (had.CommentId is not null || commentId is null)) return;
            seen[a.Id] = (a, commentId);
        }

        foreach (var a in onIssue ?? []) Add(a, a.Comment?.Id is { Length: > 0 } id ? id : null);
        foreach (var cm in comments ?? [])
            foreach (var a in cm.Attachments ?? [])
                Add(a, cm.Id is { Length: > 0 } id ? id : "?");

        return seen.Values
            .OrderBy(x => x.A.Id, IdOrder.Instance)
            .ThenBy(x => x.A.Id, StringComparer.Ordinal)   // "12-03" and "12-3": still one order
            .Select((x, n) =>
            {
                int? onComment = x.CommentId is not null && commentNumber.TryGetValue(x.CommentId, out var cn)
                    ? cn : null;
                return new IssueAttachment(
                    n + 1, x.A.Id, x.A.Name is { Length: > 0 } name ? name : "(unnamed)",
                    x.A.MimeType, x.A.Size ?? 0, x.A.Author?.Describe(), Moment(x.A.Created),
                    onComment, OnUnlistedComment: x.CommentId is not null && onComment is null,
                    Removed: x.A.Removed == true);
            })
            .ToList();
    }

    /// <summary>
    /// YouTrack ids are "type-sequence", e.g. "12-21". Compared as numbers, so "12-3" comes
    /// before "12-21" rather than after it as it would as text.
    /// </summary>
    private sealed class IdOrder : IComparer<string>
    {
        public static readonly IdOrder Instance = new();

        public int Compare(string? x, string? y)
        {
            var a = (x ?? "").Split('-');
            var b = (y ?? "").Split('-');
            for (var k = 0; k < Math.Min(a.Length, b.Length); k++)
            {
                var c = long.TryParse(a[k], out var na) && long.TryParse(b[k], out var nb)
                    ? na.CompareTo(nb)
                    : string.CompareOrdinal(a[k], b[k]);
                if (c != 0) return c;
            }
            return a.Length.CompareTo(b.Length);
        }
    }

    public async Task<IssueAttachmentFile?> OpenIssueAttachmentAsync(
        Connection c, string issueKey, string attachmentId, long maxBytes, CancellationToken ct = default)
    {
        // A client that does not follow redirects: a 30x to another host would otherwise be
        // followed without anything here seeing it, which is the whole thing being refused.
        using var http = await ClientAsync(c, ct, FilesClient);

        // Looked up again rather than trusted from the listing: the signature YouTrack needs
        // is short-lived, and is never held anywhere a tool could print it. The issue's list
        // and each comment's are both asked, as for the listing.
        const string signed = "id,name,size,mimeType,url,removed";
        using var meta = await http.GetAsync(
            $"api/issues/{Uri.EscapeDataString(issueKey)}" +
            $"?fields=attachments({signed}),comments(attachments({signed}))", ct);
        if (meta.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        await EnsureOkAsync(http, meta, $"the request for {issueKey}'s attachments", ct);

        var issue = await ReadOkJsonAsync<YtIssue>(meta, $"the request for {issueKey}'s attachments", ct);
        var a = (issue?.Attachments ?? [])
            .Concat((issue?.Comments ?? []).SelectMany(x => x.Attachments ?? []))
            .FirstOrDefault(x => string.Equals(x.Id, attachmentId, StringComparison.Ordinal) && x.Removed != true);
        if (a is null) return null;

        var name = a.Name is { Length: > 0 } n ? n : "(unnamed)";
        if (a.Size is { } declared && declared > maxBytes)
            throw new YouTrackAttachmentException(
                $"That file is {declared:N0} bytes, larger than the {maxBytes:N0} I can fetch in one go.");

        var path = FileAddress(c.Instance, a.Id, a.Url);

        using var resp = await http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);

        // Belt and braces with the redirect-less client: whatever handler a deployment
        // configures, bytes are only accepted from the host the connection names.
        if (resp.RequestMessage?.RequestUri is { } asked && !SameOrigin(asked, http.BaseAddress!))
            throw new YouTrackAttachmentException(
                "YouTrack sent that download to another host, so I did not fetch it.");

        if ((int)resp.StatusCode is >= 300 and < 400)
            throw new YouTrackAttachmentException(
                "YouTrack answered that download with a redirect, which I do not follow — the file was not fetched.");
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode)
            throw new YouTrackAttachmentException(
                $"YouTrack would not hand that file over (HTTP {(int)resp.StatusCode}).");

        if (resp.Content.Headers.ContentLength is { } length && length > maxBytes)
            throw new YouTrackAttachmentException(
                $"That file is {length:N0} bytes, larger than the {maxBytes:N0} I can fetch in one go.");

        var bytes = await ReadCappedAsync(resp.Content, maxBytes, ct)
            ?? throw new YouTrackAttachmentException(
                $"That file is larger than the {maxBytes:N0} bytes I can fetch in one go.");

        // YouTrack answers a bad or stale signature with 200 and its own HTML page, not an
        // error (seen on 2026.1). So a success status proves nothing; the length it declared
        // for the file does. An HTML attachment that happens to be its own error page's
        // exact size is not a case worth designing for.
        if (a.Size is { } size && size > 0 && bytes.LongLength != size)
            throw new YouTrackAttachmentException(
                $"YouTrack answered with {bytes.LongLength:N0} bytes where the file is {size:N0}, "
                + "so what came back is not the file. Try again in a moment.");

        log.LogInformation("Fetched attachment {Id} of {Key} ({Bytes} bytes) via {Label}.",
            a.Id, issueKey, bytes.LongLength, c.Label);

        return new IssueAttachmentFile(name, a.MimeType, bytes);
    }

    /// <summary>The named client for file downloads: no automatic redirects. See Program.cs.</summary>
    public const string FilesClient = "youtrack-files";

    /// <summary>
    /// Where an attachment's bytes are fetched from, relative to the connection's base URL
    /// (OP2-307, OP2-289).
    /// <para>
    /// The path is built here from the attachment id, never taken from YouTrack. The only
    /// thing used from YouTrack's <c>url</c> is its <c>sign</c> parameter, which 2026.1
    /// requires — <c>/api/files/{id}</c> without one is refused even with a valid token. A
    /// <c>url</c> that is absolute and names any other origin is refused outright: a crafted
    /// or compromised instance must not be able to point this server somewhere else.
    /// </para>
    /// </summary>
    public static string FileAddress(string instance, string attachmentId, string? url)
    {
        // Ids are "type-sequence". Anything else is not one, and has no business in a path.
        if (!System.Text.RegularExpressions.Regex.IsMatch(attachmentId, @"^[0-9]{1,9}-[0-9]{1,18}$"))
            throw new YouTrackAttachmentException("YouTrack gave that attachment an id I do not recognise, so I did not fetch it.");

        if (string.IsNullOrWhiteSpace(url))
            throw new YouTrackAttachmentException("YouTrack gave no download for that attachment.");

        var root = new Uri(instance.TrimEnd('/') + "/");
        var trimmed = url.Trim();

        // "/api/files/…" is relative to the host. "//host/…" is not, and nor is anything with
        // a scheme. Decided by hand because Uri treats a leading "/" as an absolute file path
        // on Unix, which would make every ordinary YouTrack link look foreign there. Whatever
        // the shape, the result must have the connection's own origin, or it is refused.
        var hasScheme = System.Text.RegularExpressions.Regex.IsMatch(trimmed, "^[A-Za-z][A-Za-z0-9+.-]*:");
        var networkPath = trimmed.Length > 1 && (trimmed[0] is '/' or '\\') && (trimmed[1] is '/' or '\\');

        Uri? parsed;
        if (!hasScheme && !networkPath) Uri.TryCreate(root, trimmed, out parsed);
        else Uri.TryCreate(networkPath ? root.Scheme + ":" + trimmed : trimmed, UriKind.Absolute, out parsed);

        if (parsed is null || !SameOrigin(parsed, root))
            throw new YouTrackAttachmentException(
                "YouTrack pointed that attachment at another host, so I did not fetch it.");

        var sign = Query(parsed.Query, "sign");
        if (string.IsNullOrEmpty(sign))
            throw new YouTrackAttachmentException("YouTrack's download for that attachment carries no signature, so it cannot be fetched.");

        return $"api/files/{Uri.EscapeDataString(attachmentId)}?sign={Uri.EscapeDataString(sign)}";
    }

    private static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;

    private static string? Query(string query, string key)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var k = Uri.UnescapeDataString((eq < 0 ? part : part[..eq]).Replace('+', ' '));
            if (k == key) return eq < 0 ? "" : Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
        }
        return null;
    }

    /// <summary>The whole body, or null if it runs past <paramref name="max"/> — counted as it is read, not taken from a header.</summary>
    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, long max, CancellationToken ct)
    {
        await using var s = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await s.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// YouTrack timestamps are epoch milliseconds, and 0 means unset rather than 1970 —
    /// an unresolved issue reporting a resolution date is worse than reporting none.
    /// </summary>
    private static DateTimeOffset? Moment(long? ms) =>
        ms is null or <= 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(ms.Value);

    public async Task<string> CreateIssueAsync(
        Connection c, string projectShortName, string summary, string? description,
        IReadOnlyDictionary<string, string>? fields = null, CancellationToken ct = default)
    {
        using var http = await ClientAsync(c, ct);
        var project = await FindProjectAsync(c, projectShortName, ct);

        // Without fields the request is exactly what it always was: nothing extra is read,
        // and nothing extra is sent.
        IReadOnlyList<ProjectField>? defs = null;
        object body = new
        {
            project = new { id = project.Id },
            summary,
            description,
        };

        if (fields is { Count: > 0 })
        {
            defs = await LoadFieldsAsync(http, project, ct);
            body = new System.Text.Json.Nodes.JsonObject
            {
                ["project"] = new System.Text.Json.Nodes.JsonObject { ["id"] = project.Id },
                ["summary"] = summary,
                ["description"] = description,
                ["customFields"] = BuildCustomFields(project.ShortName, defs, fields),
            };
        }

        using var resp = await http.PostAsJsonAsync("api/issues?fields=idReadable", body, ct);

        if (!resp.IsSuccessStatusCode)
        {
            // Which required fields went unset, from the project's definitions rather than
            // from YouTrack's wording — read now if they were not read already. Only for a
            // refusal of the content: a 403 is about the connection, not the fields.
            string? detail = null;
            if (IsContentRefusal(resp.StatusCode))
                detail = MissingRequired(defs ?? await TryLoadFieldsAsync(http, project, ct), fields?.Keys);

            log.LogWarning("YouTrack refused a new issue in {Project} via {Label}: HTTP {Status}.",
                project.ShortName, c.Label, (int)resp.StatusCode);
            throw await RefusedAsync(http, resp, "the new issue", ct, detail);
        }

        // Accepted, so the issue almost certainly exists: an unreadable answer must not read as
        // a failure, or the obvious next step — trying again — makes a second one.
        YtIssue? created;
        try { created = await resp.Content.ReadFromJsonAsync<YtIssue>(ct); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            log.LogWarning("YouTrack accepted a new issue in {Project} via {Label} with an unreadable answer.",
                project.ShortName, c.Label);
            throw new InvalidOperationException(
                $"YouTrack accepted the new issue in {project.ShortName} (HTTP {(int)resp.StatusCode}) but its answer "
                + "could not be read, so the issue's key is not known. It was probably created: check search_issues "
                + "before trying again.");
        }

        log.LogInformation("Created {Key} in {Project} via {Label}.", created?.IdReadable, project.ShortName, c.Label);
        return created?.IdReadable ?? "(unknown)";
    }

    public async Task CommentAsync(Connection c, string issueKey, string text, CancellationToken ct = default)
    {
        using var http = await ClientAsync(c, ct);
        using var resp = await http.PostAsJsonAsync(
            $"api/issues/{Uri.EscapeDataString(issueKey)}/comments", new { text }, ct);
        await EnsureOkAsync(http, resp, $"the comment on {issueKey}", ct);
    }

    /// <summary>
    /// Applies a YouTrack command ("State Fixed", "for me", "Priority Critical").
    /// Commands rather than field writes because YouTrack's custom-field schemes vary per
    /// project; the command parser resolves names against whatever that project actually has.
    /// A refusal of the command's content also names the field's allowed values (OP2-366).
    /// </summary>
    public async Task ApplyCommandAsync(Connection c, string issueKey, string command, CancellationToken ct = default)
    {
        using var http = await ClientAsync(c, ct);
        using var resp = await http.PostAsJsonAsync("api/commands", new
        {
            query = command,
            issues = new[] { new { idReadable = issueKey } },
        }, ct);
        if (resp.IsSuccessStatusCode) return;

        // Read once: the reason both goes into the message and decides which field to explain.
        var what = $"the command on {issueKey}";
        var reason = await ErrorTextAsync(resp, ct, http);
        var help = IsContentRefusal(resp.StatusCode)
            ? await CommandHelpAsync(http, issueKey, command, reason, ct)
            : null;

        log.LogWarning("YouTrack refused a command on {Key} via {Label}: HTTP {Status}.",
            issueKey, c.Label, (int)resp.StatusCode);
        throw new YouTrackRefusedException(what, (int)resp.StatusCode, reason, help);
    }

    public async Task<ProjectSummary> CreateProjectAsync(
        Connection c, string name, string shortName, CancellationToken ct = default)
    {
        using var http = await ClientAsync(c, ct);

        // A project needs a leader, and the only identity we can be sure of is the token's own.
        var me = await GetJsonAsync<YtUser>(http, "api/users/me?fields=id,login,fullName", "the request for this connection's own user", ct)
                 ?? throw new InvalidOperationException("Could not identify the token's user.");

        using var resp = await http.PostAsJsonAsync("api/admin/projects?fields=id,name,shortName", new
        {
            name,
            shortName,
            leader = new { id = me.Id },
        }, ct);

        await EnsureOkAsync(http, resp, "the new project", ct);

        YtProject? p;
        try { p = await resp.Content.ReadFromJsonAsync<YtProject>(ct); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { p = null; }

        // Accepted either way; an unreadable answer only costs the details, not the project.
        if (p is null)
            throw new InvalidOperationException(
                $"YouTrack accepted the new project {shortName} but its answer could not be read. It was probably "
                + "created: check list_projects before trying again.");

        log.LogInformation("Created project {Short} ({Name}) via {Label}.", p.ShortName, p.Name, c.Label);
        return new ProjectSummary(p.Id, p.ShortName ?? shortName, p.Name ?? name);
    }

    private static IssueSummary Map(YtIssue i)
    {
        string? Field(string name) => i.CustomFields?
            .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))?
            .Describe();

        return new IssueSummary(
            i.Id, i.IdReadable ?? i.Id, i.Summary ?? "(no summary)",
            Field("State"), Field("Assignee"), i.Project?.ShortName ?? "");
    }

    // ── wire types ───────────────────────────────────────────────────────────

    private sealed record YtProject(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("shortName")] string? ShortName);

    private sealed record YtIssue(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("idReadable")] string? IdReadable,
        [property: JsonPropertyName("summary")] string? Summary,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("project")] YtProject? Project,
        [property: JsonPropertyName("reporter")] YtUser? Reporter,
        [property: JsonPropertyName("created")] long? Created,
        [property: JsonPropertyName("updated")] long? Updated,
        [property: JsonPropertyName("resolved")] long? Resolved,
        [property: JsonPropertyName("tags")] List<YtTag>? Tags,
        [property: JsonPropertyName("customFields")] List<YtField>? CustomFields,
        [property: JsonPropertyName("links")] List<YtLink>? Links,
        [property: JsonPropertyName("comments")] List<YtComment>? Comments)
    {
        [JsonPropertyName("attachments")] public List<YtAttachment>? Attachments { get; init; }
    }

    /// <summary>
    /// An IssueAttachment as 2026.1 reports it. <c>url</c> is relative and signed
    /// (<c>/api/files/12-21?sign=…&amp;updated=…</c>), and is only ever asked for at the
    /// moment a file is fetched.
    /// </summary>
    private sealed record YtAttachment(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("size")] long? Size,
        [property: JsonPropertyName("mimeType")] string? MimeType,
        [property: JsonPropertyName("created")] long? Created,
        [property: JsonPropertyName("removed")] bool? Removed,
        [property: JsonPropertyName("author")] YtUser? Author,
        [property: JsonPropertyName("comment")] YtRef? Comment,
        [property: JsonPropertyName("url")] string? Url);

    private sealed record YtRef([property: JsonPropertyName("id")] string? Id);

    private sealed record YtTag([property: JsonPropertyName("name")] string? Name);

    /// <summary>
    /// A link's wording depends on which end you are standing at: the same relationship is
    /// "parent for" from one side and "subtask of" from the other. YouTrack gives both
    /// phrasings plus a direction, so the right one can be chosen rather than guessed.
    /// </summary>
    private sealed record YtLink(
        [property: JsonPropertyName("direction")] string? Direction,
        [property: JsonPropertyName("linkType")] YtLinkType? LinkType,
        [property: JsonPropertyName("issues")] List<YtIssueRef>? Issues)
    {
        public IEnumerable<KeyValuePair<string, string>> Describe()
        {
            var keys = (Issues ?? []).Select(x => x.IdReadable).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (keys.Count == 0) yield break;

            // BOTH means the relation is symmetric (duplicates, relates), so either
            // phrasing is correct; OUTWARD reads source-to-target, INWARD the reverse.
            var label = Direction?.ToUpperInvariant() switch
            {
                "INWARD" => LinkType?.TargetToSource,
                _ => LinkType?.SourceToTarget,
            } ?? LinkType?.Name;

            if (string.IsNullOrWhiteSpace(label)) yield break;
            yield return new KeyValuePair<string, string>(label!, string.Join(", ", keys!));
        }
    }

    private sealed record YtLinkType(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("sourceToTarget")] string? SourceToTarget,
        [property: JsonPropertyName("targetToSource")] string? TargetToSource);

    private sealed record YtIssueRef([property: JsonPropertyName("idReadable")] string? IdReadable);

    /// <summary>
    /// A custom field's value is NOT consistently an object. YouTrack returns an object for
    /// enum/state/user fields, an ARRAY for multi-value fields (Fix versions, Sprints), and
    /// a bare string or number for simple text/integer fields — plus null when unset.
    /// Deserialising into a fixed shape throws on the first issue that uses any of them, so
    /// the value is kept raw and interpreted defensively.
    /// </summary>
    private sealed record YtField(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("value")] JsonElement Value)
    {
        public string? Describe() => Describe(Value);

        private static string? Describe(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Object => Pick(e),
            JsonValueKind.Array => Join(e),
            JsonValueKind.String => e.GetString(),
            JsonValueKind.Number => e.ToString(),
            JsonValueKind.True or JsonValueKind.False => e.GetBoolean().ToString(),
            _ => null,
        };

        private static string? Pick(JsonElement o)
        {
            foreach (var key in (string[])["fullName", "name", "login", "presentation", "text"])
                if (o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                    return v.GetString();

            // A period field (Estimation, Spent time) carries no string at all, only a
            // minute count. Without this it describes as null and reads as unset.
            if (o.TryGetProperty("minutes", out var m) && m.ValueKind == JsonValueKind.Number)
            {
                var mins = m.GetInt32();
                return mins >= 60 ? $"{mins / 60}h {mins % 60}m" : $"{mins}m";
            }

            return null;
        }

        private static string? Join(JsonElement arr)
        {
            var parts = arr.EnumerateArray().Select(Describe).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            return parts.Count == 0 ? null : string.Join(", ", parts);
        }
    }

    private sealed record YtUser(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("login")] string? Login,
        [property: JsonPropertyName("fullName")] string? FullName)
    {
        public string Describe() => FullName ?? Login ?? Id;
    }

    private sealed record YtComment(
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("created")] long? Created,
        [property: JsonPropertyName("author")] YtUser? Author)
    {
        [JsonPropertyName("id")] public string? Id { get; init; }
        [JsonPropertyName("attachments")] public List<YtAttachment>? Attachments { get; init; }
    }
}
