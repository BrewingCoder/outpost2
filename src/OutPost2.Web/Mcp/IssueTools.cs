using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using OutPost2.Core.Connections;
using OutPost2.Infrastructure.Connections;
using OutPost2.Infrastructure.Files;
using OutPost2.Infrastructure.Issues;
using OutPost2.Web.Connections;

namespace OutPost2.Web.Mcp;

/// <summary>
/// YouTrack tools. Same resolver, same capability model as mail — which is the point:
/// a second provider plugs in without re-solving tenancy, naming or consent (D4).
/// </summary>
[McpServerToolType]
public sealed class IssueTools(
    IHttpContextAccessor http,
    IConnectionStore connections,
    IYouTrackService youtrack,
    IStagingService staging)
{
    private Guid UserId => http.HttpContext?.User.UserId()
        ?? throw new InvalidOperationException("No authenticated user on this MCP request.");

    private async Task<(Connection? Conn, string? Message)> ResolveAsync(
        string? connection, string capability, bool isWrite, CancellationToken ct)
    {
        // Filtered to this provider before resolving. Capability names are meant to be
        // provider-agnostic, so without this a connection for a different provider could
        // win a label match and then be called with an API it does not speak.
        var candidates = (await connections.ListAsync(UserId, ct))
            .Where(c => c.Provider == ProviderKind.YouTrack)
            .ToList();

        var r = ConnectionResolver.Resolve(candidates, capability, connection, isWrite);

        // FanOut is meaningful for mail but not for a write to one tracker, so anything
        // other than a single resolved connection is reported rather than guessed at.
        if (r.Kind == ResolutionKind.Single) return (r.Connection, null);

        // SpokenSummary is written to be said out loud, so it asks the question and stops.
        // The caller here is a model, which also needs telling what to do about it —
        // otherwise "Which one?" reads as a dead end rather than a retriable call.
        var message = r.Kind == ResolutionKind.Ambiguous
            ? r.SpokenSummary + " (Ask the user, then call again with the connection name.)"
            : r.SpokenSummary;

        return (null, message);
    }

    [McpServerTool(Name = "list_projects", ReadOnly = true, OpenWorld = true)]
    [Description("List projects on a YouTrack connection.")]
    public async Task<string> ListProjects(
        [Description("Connection name, e.g. 'lab'. Required unless a default tracker has been set.")] string? connection = null,
        CancellationToken ct = default)
    {
        var (c, msg) = await ResolveAsync(connection, Capabilities.IssuesRead, false, ct);
        if (c is null) return msg!;

        var projects = await youtrack.ListProjectsAsync(c, ct);
        if (projects.Count == 0) return $"No projects on {c.Label}.";

        return $"Projects on {c.Label}:\n" +
               string.Join("\n", projects.Select(p => $"- {Untrusted.Scrub(p.ShortName)} — {Untrusted.Scrub(p.Name)}"));
    }

    [McpServerTool(Name = "search_issues", ReadOnly = true, OpenWorld = true)]
    [Description("Search issues using YouTrack query syntax, e.g. 'project: OP2 State: Open' or 'for: me'.")]
    public async Task<string> SearchIssues(
        [Description("YouTrack query, e.g. 'project: OP2 #Unresolved'.")] string query,
        [Description("Connection name, e.g. 'lab'. Required unless a default tracker has been set.")] string? connection = null,
        [Description("How many to return.")] int count = 20,
        CancellationToken ct = default)
    {
        var (c, msg) = await ResolveAsync(connection, Capabilities.IssuesRead, false, ct);
        if (c is null) return msg!;

        var issues = await youtrack.SearchAsync(c, query, count, ct);
        if (issues.Count == 0) return $"No issues match \"{query}\" on {c.Label}.";

        var sb = new StringBuilder($"{issues.Count} issue{(issues.Count == 1 ? "" : "s")} on {c.Label}:\n");
        foreach (var i in issues)
        {
            sb.Append($"- {Untrusted.Scrub(i.Key)}: {Untrusted.Scrub(i.Summary)}");
            if (!string.IsNullOrWhiteSpace(i.State)) sb.Append($" [{Untrusted.Scrub(i.State)}]");
            if (!string.IsNullOrWhiteSpace(i.Assignee)) sb.Append($" — {Untrusted.Scrub(i.Assignee)}");
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "get_issue", ReadOnly = true, OpenWorld = true)]
    [Description("Read one issue in full: reporter, dates, every field, links, comments and the full description. Issue keys like OP2-14 are speakable, so they are used directly. A very long description is returned in parts; if the reply says it continues, call again with descriptionFrom before answering any question about its later sections. Comments are numbered; a long one is shortened in the overview, and passing its number as 'comment' returns that comment in full (in parts, with commentFrom, if it is very long).")]
    public async Task<string> GetIssue(
        [Description("Issue key, e.g. OP2-14.")] string issueKey,
        [Description("Connection name, e.g. 'lab'. Required unless a default tracker has been set.")] string? connection = null,
        [Description("Character offset to resume the description from. Only needed when a previous call said the description continues; pass the offset it gave you.")] int descriptionFrom = 0,
        [Description("Read just this comment, in full, by the number shown beside it (#1 is the oldest). Omit for the whole issue.")] int? comment = null,
        [Description("Character offset to resume that comment from. Only needed when a previous call said the comment continues; pass the offset it gave you.")] int commentFrom = 0,
        CancellationToken ct = default)
    {
        var (c, msg) = await ResolveAsync(connection, Capabilities.IssuesRead, false, ct);
        if (c is null) return msg!;

        var i = await youtrack.GetIssueAsync(c, issueKey, ct);
        if (i is null) return $"No issue {issueKey} on {c.Label}.";

        // 0 is "not asked", not "comment zero": a client that fills in defaults sends it,
        // and answering "there is no comment 0" would hide the issue it asked for.
        return comment is { } n and not 0
            ? DescribeComment(i, n, commentFrom)
            : Describe(i, descriptionFrom);
    }

    /// <summary>
    /// One comment, all of it (OP2-263). The overview shortens long comments so that ten of
    /// them fit, and until this there was no way to read past the cut: descriptionFrom pages
    /// only the description, so the end of a long comment — often the conclusion of the
    /// discussion — could not be reached at all.
    /// </summary>
    public static string DescribeComment(IssueDetail i, int number, int from = 0)
    {
        if (i.Comments.Count == 0) return $"{Untrusted.Scrub(i.Key)} has no comments.";

        if (number < 1 || number > i.Comments.Count)
            return $"{Untrusted.Scrub(i.Key)} has {i.Comments.Count} comment{(i.Comments.Count == 1 ? "" : "s")}, "
                 + $"numbered 1 to {i.Comments.Count} from the oldest. There is no comment {number}.";

        var cm = i.Comments[number - 1];
        if (from > 0 && from >= cm.Text.Length)
            return $"Comment {number} on {Untrusted.Scrub(i.Key)} is only {cm.Text.Length:N0} characters long; nothing is left from {from:N0}.";

        var (text, remaining) = Window(cm.Text, from, DescriptionWindow);

        var sb = new StringBuilder();
        sb.AppendLine($"{Untrusted.Scrub(i.Key)}, comment {number} of {i.Comments.Count}, by {Untrusted.Scrub(cm.Author)}"
                      + (cm.At is { } at ? $" ({When(at)})" : "")
                      + (from > 0 ? $", from character {from:N0}" : "") + ":");
        sb.AppendLine(Untrusted.Fence("issue comment", text));

        if (remaining > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"[{remaining:N0} more characters of this comment. Call get_issue again with "
                          + $"comment: {number}, commentFrom: {cm.Text.Length - remaining} to read on.]");
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Renders an issue for the conversation. Static and separate from the tool because
    /// this is where the bug was: the service fetched the reporter and this step dropped
    /// it, which is not reachable by any test that stops at the service.
    /// </summary>
    // Large enough that almost nothing is cut at all. The old 4,000 was small enough to
    // land inside an ordinary acceptance-criteria list, which is exactly the content
    // someone asks about out loud and exactly the content that must not arrive partial.
    private const int DescriptionWindow = 12_000;
    private const int CommentWindow = 2_000;

    /// <summary>
    /// Takes at most <paramref name="max"/> characters from <paramref name="from"/>, ending
    /// on a boundary, and reports how many characters are left after it.
    /// <para>
    /// Cutting at a fixed offset lands mid-word and mid-sentence, and a half-sentence reads
    /// as a whole one. Backing up to a paragraph, line or sentence end costs a few hundred
    /// characters and makes the break visible as a break.
    /// </para>
    /// </summary>
    private static (string Text, int Remaining) Window(string s, int from, int max)
    {
        from = Math.Clamp(from, 0, s.Length);
        var rest = s[from..];
        if (rest.Length <= max) return (rest, 0);

        var slice = rest[..max];

        // Only accept a boundary in the last quarter of the window; further back than that
        // and honouring it would throw away more text than the tidier break is worth.
        var floor = max * 3 / 4;
        var cut = -1;
        foreach (var sep in (string[])["\n\n", "\n", ". ", "? ", "! ", " "])
        {
            var at = slice.LastIndexOf(sep, StringComparison.Ordinal);
            if (at <= floor) continue;
            cut = at + (sep == " " ? 0 : sep.Length);
            break;
        }

        var text = (cut > 0 ? slice[..cut] : slice).TrimEnd();
        return (text, rest.Length - (cut > 0 ? cut : max));
    }

    public static string Describe(IssueDetail i, int descriptionFrom = 0)
    {
        // Everything the tracker holds, not a chosen subset. The service was already
        // fetching the reporter while this method printed only state and assignee, so
        // "who filed this?" came back as a limitation of the tracker rather than as the
        // answer sitting in the response. Anything omitted here is unanswerable out loud
        // and gives no sign that it was omitted.
        var sb = new StringBuilder();
        sb.AppendLine($"{Untrusted.Scrub(i.Key)}: {Untrusted.Scrub(i.Summary)}");

        sb.AppendLine($"Project {Untrusted.Scrub(i.Project)}" +
                      (i.State is null ? "" : $", state {Untrusted.Scrub(i.State)}") +
                      (i.Assignee is null ? "" : $", assigned to {Untrusted.Scrub(i.Assignee)}"));

        if (i.Reporter is not null)
        {
            sb.AppendLine($"Reported by {Untrusted.Scrub(i.Reporter)}" +
                          (i.Created is { } cr ? $" on {When(cr)}" : ""));
        }
        else if (i.Created is { } created)
        {
            sb.AppendLine($"Created {When(created)}");
        }

        if (i.Updated is { } up) sb.AppendLine($"Last updated {When(up)}");
        if (i.Resolved is { } res) sb.AppendLine($"Resolved {When(res)}");

        // State and Assignee are already on the line above; repeating them wastes the
        // listener's attention on a re-read of what was just said.
        var rest = i.Fields
            .Where(f => !f.Key.Equals("State", StringComparison.OrdinalIgnoreCase)
                     && !f.Key.Equals("Assignee", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (rest.Count > 0)
        {
            sb.AppendLine();
            foreach (var f in rest) sb.AppendLine($"{Untrusted.Scrub(f.Key)}: {Untrusted.Scrub(f.Value)}");
        }

        if (i.Tags.Count > 0) sb.AppendLine($"Tags: {string.Join(", ", i.Tags.Select(Untrusted.Scrub))}");

        if (i.Links.Count > 0)
        {
            sb.AppendLine();
            foreach (var l in i.Links) sb.AppendLine($"{Untrusted.Scrub(l.Key)}: {Untrusted.Scrub(l.Value)}");
        }

        if (!string.IsNullOrWhiteSpace(i.Description))
        {
            sb.AppendLine();

            var (text, remaining) = Window(i.Description, descriptionFrom, DescriptionWindow);
            // Third-party prose, same risk class as a mail body (OP2-125).
            sb.AppendLine(Untrusted.Fence("issue description", text));

            if (remaining > 0)
            {
                // A bare ellipsis says something was cut and nothing about what, how much,
                // or how to get it. An acceptance-criteria list ending in "…" reads as the
                // end of the list, and the criterion that was dropped is invisible.
                sb.AppendLine();
                sb.AppendLine($"[{remaining:N0} more characters of this description. " +
                              $"Call get_issue again with descriptionFrom: {descriptionFrom + text.Length} " +
                              "to read on — do that before summarising acceptance criteria.]");
            }
        }

        if (i.CommentCount > 0)
        {
            sb.AppendLine();

            // Say how many there are before showing a subset, so a truncated view is never
            // mistaken for the whole conversation — and how to reach the rest (OP2-263).
            var skip = Math.Max(0, i.Comments.Count - 10);
            var shown = i.Comments.Skip(skip).ToList();
            sb.AppendLine(shown.Count < i.CommentCount
                ? $"{i.CommentCount} comments, most recent {shown.Count}"
                  + (skip > 0 ? $" (#{skip + 1}–#{i.Comments.Count}; read an earlier one with comment: 1 to {skip})" : "")
                  + ":"
                : $"{i.CommentCount} comment{(i.CommentCount == 1 ? "" : "s")}:");

            // Fenced once around the whole block rather than per comment: the boundary is
            // what matters, and ten fences would cost more in noise than they buy.
            //
            // Numbered by position from the oldest, so the number is stable across calls and
            // is what get_issue takes to return a comment whole.
            var block = new StringBuilder();
            for (var k = 0; k < shown.Count; k++)
            {
                var cm = shown[k];
                var number = skip + k + 1;
                var (text, remaining) = Window(cm.Text, 0, CommentWindow);
                var more = remaining > 0
                    ? $" [+{remaining:N0} more characters — get_issue with comment: {number} reads all of it]"
                    : "";
                block.AppendLine($"- #{number} {Untrusted.Scrub(cm.Author)}{(cm.At is { } at ? $" ({When(at)})" : "")}: {text}{more}");
            }
            sb.AppendLine(Untrusted.Fence("issue comments", block.ToString()));
        }

        if (i.Url is not null)
        {
            sb.AppendLine();
            sb.AppendLine(Untrusted.Scrub(i.Url));
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Absolute, and in the reader's own zone. "3 days ago" is friendlier to say and
    /// useless to act on — a date that has to be converted before it can be quoted in a
    /// standup or compared against a release is worse than one that reads a little stiffly.
    /// </summary>
    private static string When(DateTimeOffset t) => t.ToLocalTime().ToString("d MMM yyyy, HH:mm");

    [McpServerTool(Name = "create_issue", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Create an issue. Always name the connection and project.")]
    public async Task<string> CreateIssue(
        [Description("Project short name, e.g. OP2.")] string project,
        [Description("Issue summary.")] string summary,
        [Description("Longer description. Optional.")] string? description = null,
        [Description("Connection name, e.g. 'lab'. Required unless a default tracker has been set.")] string? connection = null,
        CancellationToken ct = default)
    {
        // isWrite: creating in the wrong tracker is visible to a whole team.
        var (c, msg) = await ResolveAsync(connection, Capabilities.IssuesWrite, true, ct);
        if (c is null) return msg!;

        try
        {
            var key = await youtrack.CreateIssueAsync(c, project, summary, description, ct);
            return $"Created {Untrusted.Scrub(key)} on {c.Label}.";
        }
        catch (InvalidOperationException ex) { return Untrusted.Scrub(ex.Message); }
    }

    [McpServerTool(Name = "comment_on_issue", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Add a comment to an issue.")]
    public async Task<string> CommentOnIssue(
        [Description("Issue key, e.g. OP2-14.")] string issueKey,
        [Description("Comment text.")] string text,
        [Description("Connection name, e.g. 'lab'. Required unless a default tracker has been set.")] string? connection = null,
        CancellationToken ct = default)
    {
        var (c, msg) = await ResolveAsync(connection, Capabilities.IssuesWrite, true, ct);
        if (c is null) return msg!;

        await youtrack.CommentAsync(c, issueKey, text, ct);
        return $"Commented on {issueKey}.";
    }

    [McpServerTool(Name = "attach_to_issue", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Attach staged files to a YouTrack issue: on the issue itself, or on a new comment that carries them when comment is given. Stage each file first with stage_file and pass the names it gave. Each file is reported separately with the name YouTrack stored it under, its size and where it is — use that stored name to show an image in a comment, as ![](name). Only a file reported as attached is on the issue. Calling again after a timeout is safe: a file already there from the earlier call is recognised and not sent twice.")]
    public async Task<string> AttachToIssue(
        [Description("Issue key, e.g. OP2-14.")] string issueKey,
        [Description("Names of staged files to attach, comma separated, as stage_file or list_files gave them, e.g. 'login screen, error dialog'.")] string files,
        [Description("Text for a new comment that carries the files. Leave it out to attach them to the issue itself.")] string? comment = null,
        [Description("Connection name, e.g. 'lab'. Required unless a default tracker has been set.")] string? connection = null,
        CancellationToken ct = default)
    {
        var (c, msg) = await ResolveAsync(connection, Capabilities.IssuesWrite, true, ct);
        if (c is null) return msg!;

        if (string.IsNullOrWhiteSpace(issueKey)) return "Which issue? Give its key, e.g. OP2-14.";

        var names = (files ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0)
            return "Name at least one staged file to attach. list_files shows what is staged; stage_file puts a new one there.";

        // Every name resolved before anything is sent, as for mail: an issue that ends up
        // with two of three screenshots is worse than a refusal, because the comment around
        // them reads as if all three are there.
        var found = new List<(string Asked, Core.Files.StagedFile File)>();
        var missing = new List<string>();
        foreach (var name in names)
        {
            var f = await staging.FindByNameAsync(UserId, name, ct);
            if (f is null) missing.Add(name); else found.Add((name, f));
        }

        if (missing.Count > 0)
        {
            var available = await staging.ListAsync(UserId, ct);
            return $"I couldn't find {string.Join(" or ", missing.Select(m => $"\"{Untrusted.Scrub(m)}\""))} among the staged files, "
                   + "so nothing was attached. "
                   + (available.Count == 0
                       ? "There are no files staged; stage_file puts one there."
                       : $"Staged: {string.Join(", ", available.Select(f => Untrusted.Scrub(f.Name)))}.");
        }

        // Matching is loose on purpose (a spoken name rarely matches exactly), which means
        // two names can land on the same file. Attaching it once would quietly drop the file
        // the second name was meant to be.
        var clash = found.GroupBy(x => x.File.Id).FirstOrDefault(g => g.Count() > 1);
        if (clash is not null)
            return $"{string.Join(" and ", clash.Select(x => $"\"{Untrusted.Scrub(x.Asked)}\""))} all match the staged file "
                   + $"{Untrusted.Scrub(clash.First().File.Name)}, so nothing was attached. Use each file's name exactly as list_files shows it.";

        // Not consumed, the same as mail: the staged copy stays until it expires, so the same
        // screenshot can go on a second ticket or into an email without staging it again.
        var send = found.Select(x => new AttachmentToSend(
            x.File.FileName, x.File.ContentType, x.File.SizeBytes, x.File.UploadedAt,
            token => staging.OpenAsync(x.File, token))).ToList();

        try
        {
            var report = await youtrack.AttachAsync(
                c, issueKey.Trim(), send, string.IsNullOrWhiteSpace(comment) ? null : comment, ct);
            return DescribeAttachments(report, c.Label);
        }
        catch (InvalidOperationException ex) { return Untrusted.Scrub(ex.Message) + " Nothing was attached."; }
        catch (HttpRequestException) { return $"YouTrack on {c.Label} could not be reached. Nothing was attached."; }
    }

    /// <summary>
    /// What happened to each file, in words that cannot be mistaken for success when it was
    /// not one. Static so the wording can be tested without a tracker.
    /// <para>
    /// Everything YouTrack wrote — stored names, ids, its error text — is scrubbed: a stored
    /// name is a filename somebody else may have chosen.
    /// </para>
    /// </summary>
    public static string DescribeAttachments(AttachmentReport r, string label)
    {
        var key = Untrusted.Scrub(r.IssueKey);
        if (r.Refusal is not null) return Untrusted.Scrub(r.Refusal);

        var attached = r.Files.Count(f => f.Outcome == AttachmentOutcome.Attached);
        var already = r.Files.Count(f => f.Outcome == AttachmentOutcome.AlreadyThere);
        var failed = r.Files.Count - attached - already;
        var where = r.CommentId is null
            ? ""
            : r.CommentReused ? ", on the comment an earlier call added" : ", on a new comment";

        var sb = new StringBuilder();
        if (failed == 0 && already == 0)
            sb.AppendLine($"Attached {Files(attached)} to {key} on {label}{where}:");
        else if (failed == 0)
            sb.AppendLine($"All {Files(r.Files.Count)} are on {key} on {label}{where} — {attached} attached now, "
                          + $"{already} already there:");
        else
            sb.AppendLine($"NOT everything was attached to {key} on {label}{where}. "
                          + $"{attached} attached, {already} already there, {failed} not attached:");

        foreach (var f in r.Files)
        {
            var asked = $"\"{Untrusted.Scrub(f.FileName)}\" ({Size(f.SizeBytes)})";
            var why = f.Reason is null ? "" : $" — {Untrusted.Scrub(f.Reason)}";
            sb.AppendLine(f.Outcome switch
            {
                AttachmentOutcome.Attached or AttachmentOutcome.AlreadyThere when f.Stored is { } s =>
                    $"- {asked}: {(f.Outcome == AttachmentOutcome.Attached ? "attached" : "already there")} as "
                    + $"\"{Untrusted.Scrub(s.Name)}\", {Size(s.SizeBytes)}, attachment {Untrusted.Scrub(s.Id)}"
                    + (s.Name.Equals(f.FileName, StringComparison.Ordinal) ? "" : " (YouTrack stored it under that name)")
                    + (f.Outcome == AttachmentOutcome.AlreadyThere ? ", not sent again" : why)
                    + (r.Link is null ? "" : $". {Untrusted.Scrub(r.Link)}"),
                AttachmentOutcome.Unknown => $"- {asked}: MAY OR MAY NOT be attached{why}",
                AttachmentOutcome.NotSent => $"- {asked}: not attached, not sent{why}",
                _ => $"- {asked}: NOT attached{why}",
            });
        }

        if (attached + already > 0)
            sb.AppendLine("To show an image in a comment, write ![](name) with the stored name above.");
        else if (r.CommentId is not null)
            // Said, not left to be discovered: the comment went up first, so it is there
            // even though nothing it was meant to carry is.
            sb.AppendLine("The comment is on the issue without any of the files"
                          + (r.Link is null ? "." : $": {Untrusted.Scrub(r.Link)}"));

        return sb.ToString().TrimEnd();

        static string Files(int n) => $"{n} file{(n == 1 ? "" : "s")}";
        static string Size(long b) => b switch
        {
            < 1024 => $"{b} B",
            < 1024 * 1024 => $"{b / 1024.0:0.#} KB",
            _ => $"{b / (1024.0 * 1024):0.#} MB",
        };
    }

    [McpServerTool(Name = "update_issue", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Apply a YouTrack command to an issue, e.g. 'State Fixed', 'Priority Critical', 'for me'.")]
    public async Task<string> UpdateIssue(
        [Description("Issue key, e.g. OP2-14.")] string issueKey,
        [Description("YouTrack command, e.g. 'State Fixed'.")] string command,
        [Description("Connection name, e.g. 'lab'. Required unless a default tracker has been set.")] string? connection = null,
        CancellationToken ct = default)
    {
        var (c, msg) = await ResolveAsync(connection, Capabilities.IssuesWrite, true, ct);
        if (c is null) return msg!;

        await youtrack.ApplyCommandAsync(c, issueKey, command, ct);
        return $"Applied \"{command}\" to {issueKey}.";
    }

    [McpServerTool(Name = "create_project", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Create a new YouTrack project. Requires the admin capability, which is switched off by default.")]
    public async Task<string> CreateProject(
        [Description("Project name, e.g. 'OutPost2'.")] string name,
        [Description("Short key, e.g. 'OP2'.")] string shortName,
        [Description("Connection name, e.g. 'lab'. Required unless a default tracker has been set.")] string? connection = null,
        CancellationToken ct = default)
    {
        // A separate capability from write, and off unless deliberately enabled — creating
        // a project is visible to everyone on the server and awkward to undo, so it must
        // not ride on the same switch as "read my tickets" when a voice turn can trigger
        // either by accident.
        var (c, msg) = await ResolveAsync(connection, Capabilities.IssuesAdmin, true, ct);
        if (c is null) return msg!;

        try
        {
            var p = await youtrack.CreateProjectAsync(c, name, shortName, ct);
            return $"Created project {Untrusted.Scrub(p.ShortName)} ({Untrusted.Scrub(p.Name)}) on {c.Label}.";
        }
        catch (InvalidOperationException ex) { return Untrusted.Scrub(ex.Message); }
    }
}
