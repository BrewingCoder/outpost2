using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OutPost2.Core.Connections;

namespace OutPost2.Infrastructure.Issues;

/// <summary>
/// Attaching files to an issue or a comment (OP2-307).
/// <para>
/// Kept in its own part of the class so the read side of the same ticket, which changes the
/// issue fetch, and this, which adds only new requests, do not edit the same lines.
/// </para>
/// <para>
/// The rules it exists to keep: refuse rather than half succeed, report every file on its
/// own, never call a file attached that YouTrack did not accept, and never attach one twice.
/// YouTrack has no idempotency key, so "twice" is prevented by looking before sending, in
/// case an earlier call already got it there — and by never sending again once an answer
/// is lost. A timeout or a gateway's 502–504/520–524 does not mean YouTrack dropped the
/// request: it may still be storing the file. So a lost answer is followed by a few looks
/// with a short backoff (<see cref="LostAnswerChecks"/>), and if the file has not appeared
/// by then it is reported as MAY OR MAY NOT be attached, never re-sent.
/// </para>
/// </summary>
public sealed partial class YouTrackService
{
    /// <summary>
    /// One upload's deadline. Far longer than the client's ordinary thirty seconds, which a
    /// ten-megabyte screenshot on a slow uplink can genuinely need — and every timeout here
    /// costs a check and a resend, so one that fires early is worse than one that waits.
    /// </summary>
    internal static TimeSpan UploadTimeout { get; set; } = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How far YouTrack's clock may sit behind ours before an attachment it dates before the
    /// staging upload is still taken as possibly ours. Generous, because the cost of too
    /// little is a duplicate and the cost of too much is only a slightly wider window.
    /// </summary>
    private static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(10);

    private const string UploadAttachmentFields = "id,name,size,created,removed";

    /// <summary>
    /// The production wait before each look for a file or comment whose answer was lost:
    /// three looks over about twenty seconds. Long enough for an upload a gateway gave up on
    /// to finish landing; short enough that the call still answers while someone waits.
    /// </summary>
    public static readonly IReadOnlyList<TimeSpan> DefaultLostAnswerChecks =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(12)];

    /// <summary>The waits before each look after a lost answer. Settable so tests do not sleep.</summary>
    public IReadOnlyList<TimeSpan> LostAnswerChecks { get; init; } = DefaultLostAnswerChecks;

    /// <summary>How a wait is waited. Settable so tests can record the waits instead of sleeping them.</summary>
    public Func<TimeSpan, CancellationToken, Task> Wait { get; init; } = static (d, ct) => Task.Delay(d, ct);

    /// <summary>
    /// Looks for something whose answer was lost, after each of the waits in
    /// <see cref="LostAnswerChecks"/>, until <paramref name="look"/> finds it. Returns what was
    /// found, and whether YouTrack answered any of the looks at all.
    /// </summary>
    private async Task<(T? Found, bool Answered)> LookAgainAsync<T>(
        Func<CancellationToken, Task<(bool Answered, T? Found)>> look, CancellationToken ct) where T : class
    {
        IReadOnlyList<TimeSpan> waits = LostAnswerChecks.Count > 0 ? LostAnswerChecks : [TimeSpan.Zero];
        var answered = false;
        foreach (var wait in waits)
        {
            if (wait > TimeSpan.Zero) await Wait(wait, ct);
            var (ok, found) = await look(ct);
            answered |= ok;
            if (found is not null) return (found, true);
        }
        return (null, answered);
    }

    private string LookedFor()
    {
        var n = Math.Max(1, LostAnswerChecks.Count);
        var total = LostAnswerChecks.Aggregate(TimeSpan.Zero, (a, b) => a + b);
        return $"after looking {n} time{(n == 1 ? "" : "s")} over {Math.Round(total.TotalSeconds):0} seconds";
    }

    public async Task<AttachmentReport> AttachAsync(
        Connection c, string issueKey, IReadOnlyList<AttachmentToSend> files, string? comment,
        CancellationToken ct = default)
    {
        using var http = await ClientAsync(c, ct);

        // Every request below carries its own deadline, so the uploads can be given minutes
        // while the lookups around them still fail fast.
        http.Timeout = Timeout.InfiniteTimeSpan;

        var key = Uri.EscapeDataString(issueKey);
        AttachmentReport Refuse(string why, long? limit = null) =>
            new(issueKey, why, null, false, null, limit,
                files.Select(f => new AttachmentResult(f.FileName, f.SizeBytes, AttachmentOutcome.NotSent, null, null)).ToList());

        // ── the issue, and the comments a repeated call may already have made ──
        var lookup = await SendAsync(http,
            () => new HttpRequestMessage(HttpMethod.Get,
                $"api/issues/{key}?fields=id,idReadable,{CommentFields}"),
            LookupTimeout, ct);

        if (lookup.Response is not { } issueResp)
            return Refuse($"YouTrack did not answer when looking up {issueKey} ({lookup.Failure}). Nothing was attached.");

        YtAttachIssue? issue;
        using (issueResp)
        {
            if (issueResp.StatusCode == HttpStatusCode.NotFound)
                return Refuse($"There is no issue {issueKey} on {c.Label}, or this connection is not allowed to see it.");
            if (issueResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return Refuse($"This connection is not allowed to read {issueKey} on {c.Label}.");
            if (!issueResp.IsSuccessStatusCode)
                return Refuse($"YouTrack answered HTTP {(int)issueResp.StatusCode} when looking up {issueKey}"
                              + $"{Said(await ErrorTextAsync(issueResp, ct))}. Nothing was attached.");

            issue = await ReadJsonAsync<YtAttachIssue>(issueResp, ct);
        }

        if (issue is null) return Refuse($"YouTrack sent back nothing readable for {issueKey}. Nothing was attached.");
        var readable = issue.IdReadable ?? issueKey;

        // ── YouTrack's own size limit, checked before anything is sent ──
        // Best effort: reading it is an admin call, and a connection that may not make it
        // still gets YouTrack's refusal per file, in the same plain words.
        var limit = await SizeLimitAsync(http, ct);
        if (limit is { } max)
        {
            var over = files.Where(f => f.SizeBytes > max).ToList();
            if (over.Count > 0)
                return Refuse(
                    $"YouTrack on {c.Label} takes files up to {Human(max)}, and "
                    + string.Join(", ", over.Select(f => $"\"{f.FileName}\" is {Human(f.SizeBytes)}"))
                    + ". Nothing was attached.", max);
        }

        var notBefore = files.Count == 0 ? DateTimeOffset.MinValue : files.Min(f => f.StagedAt) - ClockSlack;

        // ── the comment that carries them, found from an earlier call or made now ──
        string? commentId = null;
        var reused = false;
        if (comment is not null)
        {
            // Who this token is, so that only a comment this connection wrote can be reused.
            // Unknown means nothing is reused: a second comment is a nuisance, files put on
            // somebody else's comment are a mistake in their name.
            var me = await MeAsync(http, ct);
            var mine = new OwnComment(comment, notBefore, me, files);

            var found = FindComment(issue.Comments, mine);
            if (found is not null)
            {
                (commentId, reused) = (found, true);
            }
            else
            {
                var made = await CreateCommentAsync(http, key, mine, ct);
                if (made.Refusal is { } why) return Refuse(why, limit);
                commentId = made.Id;
            }
        }

        var target = commentId is null
            ? $"api/issues/{key}/attachments"
            : $"api/issues/{key}/comments/{Uri.EscapeDataString(commentId)}/attachments";

        var link = $"{c.Instance.TrimEnd('/')}/issue/{readable}"
                   + (commentId is null ? "" : $"#focus=Comments-{commentId}.0-0");

        // ── what is there already ──
        // A comment made a moment ago has nothing on it, so only a reused one is asked.
        List<YtUploadedAttachment> existing = [];
        if (commentId is null || reused)
        {
            var listed = await ListAttachmentsAsync(http, target, commentId is null, ct);
            if (listed is null)
                return Refuse($"YouTrack would not list what is already on {issueKey}, so there is no way to "
                              + "be sure nothing goes on twice. Nothing was attached.", limit);
            existing = listed;
        }

        // ── each file, in order ──
        var claimed = new HashSet<string>();
        var results = new List<AttachmentResult>();
        string? stop = null;

        foreach (var f in files)
        {
            if (stop is not null)
            {
                results.Add(new AttachmentResult(f.FileName, f.SizeBytes, AttachmentOutcome.NotSent, null, stop));
                continue;
            }

            if (Match(existing, f, notBefore, claimed) is { } there)
            {
                claimed.Add(there.Id);
                results.Add(new AttachmentResult(f.FileName, f.SizeBytes, AttachmentOutcome.AlreadyThere, Stored(there),
                    "already there from an earlier call, so not sent again"));
                continue;
            }

            var r = await UploadAsync(http, target, commentId is null, f, notBefore, claimed, limit, ct);
            if (r.Stored is { } s) claimed.Add(s.Id);
            results.Add(r.Result);
            stop ??= r.StopRest;
        }

        return new AttachmentReport(readable, null, commentId, reused, link, limit, results);
    }

    // ── one file ─────────────────────────────────────────────────────────────

    private sealed record UploadResult(AttachmentResult Result, StoredAttachment? Stored, string? StopRest);

    private async Task<UploadResult> UploadAsync(
        HttpClient http, string target, bool issueLevel, AttachmentToSend f, DateTimeOffset notBefore,
        HashSet<string> claimed, long? limit, CancellationToken ct)
    {
        UploadResult Done(AttachmentOutcome o, StoredAttachment? s, string? why, string? stop = null) =>
            new(new AttachmentResult(f.FileName, f.SizeBytes, o, s, why), s, stop);

        // One try, ever. A second send after a lost answer is exactly how a file ends up on
        // the issue twice: the first may still be landing when the listing is read.
        Stream body;
        try { body = await f.Open(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return Done(AttachmentOutcome.Refused, null,
                "the staged copy could not be read — it may have expired; stage it again");
        }

        var sent = await SendAsync(http, () => Multipart(target, f, body), UploadTimeout, ct);
        await body.DisposeAsync();

        string lost;
        if (sent.Response is { } resp)
        {
            using (resp)
            {
                if (resp.IsSuccessStatusCode)
                {
                    var stored = (await ReadJsonAsync<List<YtUploadedAttachment>>(resp, ct))?.FirstOrDefault(a => a.Id is not null);
                    if (stored is not null)
                        return Done(AttachmentOutcome.Attached, Stored(stored), null);

                    // Accepted, apparently, with nothing readable said about it: the
                    // same position as a lost answer, so it is settled the same way.
                    lost = "YouTrack accepted the upload but did not say what it stored";
                }
                else if (IsGateway(resp.StatusCode))
                {
                    // A proxy giving up is not YouTrack refusing: Cloudflare's 524 in
                    // particular means the origin was still working when it stopped waiting.
                    lost = $"the gateway in front of YouTrack answered HTTP {(int)resp.StatusCode}";
                }
                else
                {
                    var text = await ErrorTextAsync(resp, ct);
                    var (why, stop) = Refusal(resp.StatusCode, text, f, limit);
                    return Done(AttachmentOutcome.Refused, null, why, stop);
                }
            }
        }
        else
        {
            lost = sent.Failure!;
        }

        // The answer was lost. Look, a few times, and never send again.
        var (arrived, answered) = await LookAgainAsync<YtUploadedAttachment>(async t =>
        {
            var now = await ListAttachmentsAsync(http, target, issueLevel, t);
            return (now is not null, now is null ? null : Match(now, f, notBefore, claimed));
        }, ct);

        if (arrived is not null)
            return Done(AttachmentOutcome.Attached, Stored(arrived), $"confirmed by looking, after {lost}");

        return Done(AttachmentOutcome.Unknown, null, answered
            ? $"{lost}, and it was not on the issue {LookedFor()}. YouTrack may still be processing it, "
              + "so it was not sent again. Check get_issue before trying again"
            : $"{lost}, and YouTrack would not show what is on the issue afterwards, so it was not sent "
              + "again. Check get_issue before trying again");
    }

    /// <summary>Plain words for a refusal, and whether the files after it are worth trying.</summary>
    private static (string Why, string? StopRest) Refusal(
        HttpStatusCode status, string? text, AttachmentToSend f, long? limit)
    {
        var tooBig = status == HttpStatusCode.RequestEntityTooLarge
                     || (status is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity
                         && text is not null
                         && (text.Contains("size", StringComparison.OrdinalIgnoreCase)
                             || text.Contains("large", StringComparison.OrdinalIgnoreCase)
                             || text.Contains("exceed", StringComparison.OrdinalIgnoreCase)));

        if (tooBig)
            return ($"YouTrack refused it as too large at {Human(f.SizeBytes)}"
                    + (limit is { } max
                        ? $": it takes files up to {Human(max)}"
                        : ": its limit is set by the YouTrack administrator"), null);

        return status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                ("YouTrack says this connection is not allowed to attach files here",
                 "not sent, because YouTrack refused permission for the file before it"),
            HttpStatusCode.NotFound =>
                ("YouTrack no longer finds the issue or comment to attach it to",
                 "not sent, because the issue or comment could not be found"),
            _ => ($"YouTrack refused it with HTTP {(int)status}{Said(text)}", null),
        };
    }

    private static bool IsGateway(HttpStatusCode s) =>
        (int)s is 502 or 503 or 504 or (>= 520 and <= 524);

    /// <summary>
    /// The upload itself: one multipart part per request, which is what both
    /// <c>/api/issues/{id}/attachments</c> and the comment form of it take. The fields asked
    /// for are the stored name, size and id — never <c>url</c>, which comes back signed and
    /// is not something to hold, let alone pass on.
    /// </summary>
    private static HttpRequestMessage Multipart(string target, AttachmentToSend f, Stream body)
    {
        var part = new KnownLengthContent(body, f.SizeBytes);
        part.Headers.ContentType = MediaTypeHeaderValue.TryParse(f.ContentType, out var type)
            ? type
            : new MediaTypeHeaderValue("application/octet-stream");

        var form = new MultipartFormDataContent { { part, "upload", f.FileName } };

        return new HttpRequestMessage(HttpMethod.Post, $"{target}?fields={UploadAttachmentFields}") { Content = form };
    }

    /// <summary>
    /// A stream whose length is known without seeking. The object store hands back one that
    /// cannot seek, and without this the whole request goes out chunked — which works until
    /// the proxy in front of some tracker decides it does not.
    /// </summary>
    private sealed class KnownLengthContent(Stream inner, long length) : StreamContent(inner)
    {
        protected override bool TryComputeLength(out long l)
        {
            l = length;
            return true;
        }
    }

    // ── looking ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The attachments on the target, or null when YouTrack would not say. At issue level
    /// only the issue's own count: one on a comment is a different place.
    /// </summary>
    private static async Task<List<YtUploadedAttachment>?> ListAttachmentsAsync(
        HttpClient http, string target, bool issueLevel, CancellationToken ct)
    {
        var fields = issueLevel ? UploadAttachmentFields + ",comment(id)" : UploadAttachmentFields;
        var sent = await SendAsync(http,
            () => new HttpRequestMessage(HttpMethod.Get, $"{target}?fields={fields}&$top=1000"),
            LookupTimeout, ct);

        if (sent.Response is not { } resp) return null;
        using (resp)
        {
            if (!resp.IsSuccessStatusCode) return null;
            var all = await ReadJsonAsync<List<YtUploadedAttachment>>(resp, ct);
            return all?
                .Where(a => a.Id is not null && a.Removed != true && (!issueLevel || a.Comment is null))
                .ToList();
        }
    }

    /// <summary>
    /// The attachment that is this file, if one is there: same size, the same name or one
    /// YouTrack made from it, added after the file was staged, and not already matched to
    /// another file in this call. Name and size is all there is to go on, which the ticket
    /// accepts; "after it was staged" is what stops an older file of the same name and size
    /// being taken for this one.
    /// </summary>
    private static YtUploadedAttachment? Match(
        IEnumerable<YtUploadedAttachment> attachments, AttachmentToSend f, DateTimeOffset notBefore, HashSet<string> claimed) =>
        attachments.FirstOrDefault(a =>
            a.Id is not null && !claimed.Contains(a.Id)
            && a.Size == f.SizeBytes
            && SameName(a.Name, f.FileName)
            && (Moment(a.Created) is not { } at || at >= notBefore));

    /// <summary>
    /// The same name, or one YouTrack could have made from it to avoid a clash: the original
    /// stem followed by a counter — " (1)" or "_1" — and then the same extension
    /// ("shot (1).png" or "shot_1.png" for "shot.png"). Case is ignored.
    /// <para>
    /// Nothing looser. A stem that merely starts the stored name is a different file:
    /// "shot-final.png" is not a rename of "shot.png", and taking it for one would report a
    /// real file as already there and never send it.
    /// </para>
    /// </summary>
    public static bool SameName(string? stored, string sent)
    {
        if (stored is null) return false;
        if (stored.Equals(sent, StringComparison.OrdinalIgnoreCase)) return true;

        var ext = Path.GetExtension(sent);
        var stem = Path.GetFileNameWithoutExtension(sent);
        if (stem.Length == 0 || !Path.GetExtension(stored).Equals(ext, StringComparison.OrdinalIgnoreCase))
            return false;

        var storedStem = Path.GetFileNameWithoutExtension(stored);
        if (!storedStem.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) return false;

        return DedupSuffix.IsMatch(storedStem[stem.Length..]);
    }

    /// <summary>The counter a tracker adds to keep two names apart: " (2)" or "_2", and nothing else.</summary>
    private static readonly System.Text.RegularExpressions.Regex DedupSuffix =
        new(@"^(?: \([0-9]{1,6}\)|_[0-9]{1,6})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>What makes an existing comment the one an earlier call made for these files.</summary>
    private sealed record OwnComment(
        string Text, DateTimeOffset NotBefore, string? Me, IReadOnlyList<AttachmentToSend> Files);

    /// <summary>The comment fields <see cref="FindComment"/> needs.</summary>
    private const string CommentFields =
        "comments(id,text,created,deleted,author(id),attachments(id,name,size,removed))";

    /// <summary>
    /// The comment an earlier call made for these files and whose answer was lost, if there
    /// is one. Reusing it is what stops a repeated call leaving two copies of the same
    /// comment, one of them empty. Everything has to hold:
    /// <list type="bullet">
    /// <item>the same text;</item>
    /// <item>written by this token's own user — never somebody else's comment that happens
    /// to say the same thing;</item>
    /// <item>dated since the files were staged (less <see cref="ClockSlack"/>), so not an
    /// older comment;</item>
    /// <item>carrying nothing except files from this call. Empty is the plain case (the
    /// comment went up and no file followed). A comment that already holds some of THESE
    /// files is the earlier attempt part-way through: reusing it is what lets those be
    /// recognised as already there rather than attached a second time on a new comment. A
    /// comment holding any other file is somebody's finished comment, and nothing new is
    /// put on it.</item>
    /// </list>
    /// </summary>
    private static string? FindComment(IEnumerable<YtAttachComment>? comments, OwnComment want)
    {
        if (want.Me is null) return null;

        var text = Normal(want.Text);
        return (comments ?? [])
            .Where(x => x.Id is not null && x.Deleted != true && Normal(x.Text) == text
                        && x.Author?.Id == want.Me
                        && Moment(x.Created) is { } at && at >= want.NotBefore
                        && (x.Attachments ?? []).Where(a => a.Removed != true).All(a =>
                            want.Files.Any(f => a.Size == f.SizeBytes && SameName(a.Name, f.FileName))))
            .Select(x => x.Id)
            .LastOrDefault();
    }

    /// <summary>The token's own user id, or null when YouTrack will not say.</summary>
    private static async Task<string?> MeAsync(HttpClient http, CancellationToken ct)
    {
        var sent = await SendAsync(http,
            () => new HttpRequestMessage(HttpMethod.Get, "api/users/me?fields=id,login"),
            LookupTimeout, ct);

        if (sent.Response is not { } resp) return null;
        using (resp)
        {
            if (!resp.IsSuccessStatusCode) return null;
            return (await ReadJsonAsync<YtCommentRef>(resp, ct))?.Id is { Length: > 0 } id ? id : null;
        }
    }

    private static string Normal(string? s) => (s ?? "").Replace("\r\n", "\n").Trim();

    private sealed record CommentResult(string? Id, string? Refusal);

    private async Task<CommentResult> CreateCommentAsync(
        HttpClient http, string key, OwnComment mine, CancellationToken ct)
    {
        var text = mine.Text;
        // One try, as for a file: a second POST after a lost answer is a second comment.
        var sent = await SendAsync(http,
            () => new HttpRequestMessage(HttpMethod.Post, $"api/issues/{key}/comments?fields=id")
            {
                Content = JsonContent.Create(new { text }),
            },
            LookupTimeout, ct);

        string lost;
        if (sent.Response is { } resp)
        {
            using (resp)
            {
                if (resp.IsSuccessStatusCode
                    && await ReadJsonAsync<YtAttachComment>(resp, ct) is { Id: { } id })
                    return new CommentResult(id, null);

                if (!resp.IsSuccessStatusCode && !IsGateway(resp.StatusCode))
                {
                    var why = resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        ? "YouTrack says this connection is not allowed to comment on the issue"
                        : $"YouTrack would not add the comment: HTTP {(int)resp.StatusCode}"
                          + Said(await ErrorTextAsync(resp, ct));
                    return new CommentResult(null, why + ". Nothing was attached.");
                }

                lost = resp.IsSuccessStatusCode
                    ? "YouTrack accepted the comment but did not say which it was"
                    : $"the gateway in front of YouTrack answered HTTP {(int)resp.StatusCode}";
            }
        }
        else lost = sent.Failure!;

        // Lost answer: look for it, a few times, and never post it again.
        var (there, answered) = await LookAgainAsync<string>(async t =>
        {
            var again = await SendAsync(http,
                () => new HttpRequestMessage(HttpMethod.Get,
                    $"api/issues/{key}?fields={CommentFields}"),
                LookupTimeout, t);

            YtAttachIssue? reread = null;
            if (again.Response is { } r2)
                using (r2)
                    if (r2.IsSuccessStatusCode) reread = await ReadJsonAsync<YtAttachIssue>(r2, t);

            return (reread is not null, reread is null ? null : FindComment(reread.Comments, mine));
        }, ct);

        if (there is not null) return new CommentResult(there, null);

        return new CommentResult(null,
            $"Adding the comment got no answer ({lost}), and "
            + (answered
                ? $"it was not on the issue {LookedFor()}. YouTrack may still be processing it, so it was not sent again. "
                : "YouTrack would not show the comments afterwards. ")
            + "The comment MAY OR MAY NOT have been added — check get_issue before trying again. "
            + "No files were sent.");
    }

    private static async Task<long?> SizeLimitAsync(HttpClient http, CancellationToken ct)
    {
        var sent = await SendAsync(http,
            () => new HttpRequestMessage(HttpMethod.Get,
                "api/admin/globalSettings?fields=systemSettings(maxUploadFileSize)"),
            LookupTimeout, ct);

        if (sent.Response is not { } resp) return null;
        using (resp)
        {
            if (!resp.IsSuccessStatusCode) return null;
            var s = await ReadJsonAsync<YtGlobalSettings>(resp, ct);
            return s?.SystemSettings?.MaxUploadFileSize is > 0 and var max ? max : null;
        }
    }

    // ── plumbing ─────────────────────────────────────────────────────────────

    /// <summary>
    /// A response, or why there is none. "None" covers a timeout and a connection that broke:
    /// in both the request may have been acted on, and the caller has to treat it that way.
    /// A cancellation the caller asked for is not swallowed.
    /// </summary>
    private readonly record struct Sent(HttpResponseMessage? Response, string? Failure);

    private static async Task<Sent> SendAsync(
        HttpClient http, Func<HttpRequestMessage> build, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var req = build();
        try
        {
            return new Sent(await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Sent(null, "YouTrack did not answer in time");
        }
        catch (HttpRequestException)
        {
            // The message is not passed on: it can carry the address, and the address is ours
            // to say, not the transport's.
            return new Sent(null, "the connection to YouTrack failed");
        }
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage resp, CancellationToken ct) where T : class
    {
        try { return await resp.Content.ReadFromJsonAsync<T>(ct); }
        catch (JsonException) { return null; }
        catch (NotSupportedException) { return null; }   // not JSON at all
    }

    /// <summary>YouTrack's own words for an error, shortened; the tool fences or scrubs them.</summary>
    private static async Task<string?> ErrorTextAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        string body;
        try { body = await resp.Content.ReadAsStringAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        if (string.IsNullOrWhiteSpace(body)) return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            foreach (var name in (string[])["error_description", "error", "message"])
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(v.GetString()))
                    return Short(v.GetString()!);
        }
        catch (JsonException) { /* an HTML error page from a proxy, most likely */ }

        // Not JSON: a proxy's HTML page says nothing useful, and quoting it is noise.
        return body.TrimStart().StartsWith('<') ? null : Short(body);
    }

    private static string Short(string s) => s.Length <= 200 ? s.Trim() : s[..200].Trim() + "…";
    private static string Said(string? text) => string.IsNullOrWhiteSpace(text) ? "" : $" (\"{text}\")";

    private static StoredAttachment Stored(YtUploadedAttachment a) => new(a.Id!, a.Name ?? "", a.Size ?? 0);

    internal static string Human(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    // ── wire types ───────────────────────────────────────────────────────────

    private sealed record YtAttachIssue(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("idReadable")] string? IdReadable,
        [property: JsonPropertyName("comments")] List<YtAttachComment>? Comments);

    private sealed record YtAttachComment(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("created")] long? Created,
        [property: JsonPropertyName("deleted")] bool? Deleted,
        [property: JsonPropertyName("author")] YtCommentRef? Author = null,
        [property: JsonPropertyName("attachments")] List<YtUploadedAttachment>? Attachments = null);

    private sealed record YtUploadedAttachment(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("size")] long? Size,
        [property: JsonPropertyName("created")] long? Created,
        [property: JsonPropertyName("removed")] bool? Removed,
        [property: JsonPropertyName("comment")] YtCommentRef? Comment);

    private sealed record YtCommentRef([property: JsonPropertyName("id")] string? Id);

    private sealed record YtGlobalSettings(
        [property: JsonPropertyName("systemSettings")] YtSystemSettings? SystemSettings);

    private sealed record YtSystemSettings(
        [property: JsonPropertyName("maxUploadFileSize")] long? MaxUploadFileSize);
}
