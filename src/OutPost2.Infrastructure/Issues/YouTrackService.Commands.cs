using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using OutPost2.Core.Connections;

namespace OutPost2.Infrastructure.Issues;

/// <summary>
/// A refused command names its field's real values (OP2-366).
/// <para>
/// YouTrack refuses a command with a bad value in four words — "State expected: Foo" — and
/// nothing else. A model told only that cannot find a value that would work, and a workflow
/// whose terminal state is not called anything obvious cannot be closed by guessing. So when a
/// command is refused for its content, the issue's project's field definitions (the same ones
/// <c>create_issue</c> and <c>list_projects</c> read) are fetched and the field's values listed,
/// with a state field's resolving values apart.
/// </para>
/// <para>
/// Which field: the one YouTrack names ("&lt;field&gt; expected: …", the shape its command
/// parser uses), else the fields the command itself names, else — a bare value, or
/// "Unknown command" — every list field of the project, said to be a guess at what was meant.
/// The field is only ever chosen from the project's definitions; YouTrack's text decides which
/// of them, never what is said about it.
/// </para>
/// </summary>
public sealed partial class YouTrackService
{
    private static readonly string[] ListKinds = ["State", "Enum", "Owned", "Version", "Build"];

    /// <summary>
    /// What a refused command could have said instead, in words — or null when nothing useful
    /// can be added. Never throws for a failure of its own: the refusal it explains matters more.
    /// </summary>
    private async Task<string?> CommandHelpAsync(
        HttpClient http, string issueKey, string command, string? reason, CancellationToken ct)
    {
        try
        {
            // The issue's own project, asked of YouTrack: a key's prefix can be a project's
            // old short name, which YouTrack keeps answering to after a rename.
            using var resp = await http.GetAsync(
                $"api/issues/{Uri.EscapeDataString(issueKey)}?fields=project(id,shortName,name)", ct);
            if (!resp.IsSuccessStatusCode) return null;

            var p = (await resp.Content.ReadFromJsonAsync<YtIssueProject>(ct))?.Project;
            if (p is null || string.IsNullOrWhiteSpace(p.Id) || string.IsNullOrWhiteSpace(p.ShortName)) return null;

            var defs = await TryLoadFieldsAsync(http, new ProjectSummary(p.Id, p.ShortName, p.Name ?? ""), ct);
            return defs is null ? null : CommandHelp(p.ShortName, defs, command, reason);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException or NotSupportedException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    /// <summary>
    /// The help for a refused command, from the project's definitions. Pure, so every way of
    /// choosing the field can be tested without a YouTrack.
    /// </summary>
    internal static string? CommandHelp(
        string projectShortName, IReadOnlyList<ProjectField> defs, string command, string? reason)
    {
        if (defs.Count == 0) return null;

        var chosen = Named(defs, reason);
        if (chosen.Count == 0) chosen = InCommand(defs, command);

        // A kind this server cannot describe has nothing to add beyond YouTrack's reason, and
        // a field that was named is not then called unclear.
        if (chosen.Count > 0 && chosen.RemoveAll(f => f.Kind == "Unsupported") > 0 && chosen.Count == 0) return null;

        if (chosen.Count > 0)
            return string.Join(" ", chosen.Select(f => $"{f.Name} takes {f.Accepts()}."))
                   + Braces(chosen)
                   + (chosen.All(f => f.Values is { Count: > 0 })
                       ? " Call update_issue again with one of these values."
                       : " Call update_issue again with a value of that kind.");

        // Nothing named a field: a bare value ("Fixed"), or a word YouTrack did not know. Every
        // list field is offered, and said to be a guess, so it is not read as the answer.
        var lists = defs.Where(d => ListKinds.Contains(d.Kind) && d.Values is { Count: > 0 }).ToList();
        if (lists.Count == 0) return null;

        return $"It is not clear which field the command meant; the list fields of {projectShortName} take: "
               + string.Join("; ", lists.Take(MaxListedFields).Select(f => $"{f.Name}: {f.Accepts()}"))
               + (lists.Count > MaxListedFields ? $"; and {lists.Count - MaxListedFields} more fields" : "")
               + "." + Braces(lists) + " A command names the field and then the value, e.g. \""
               + lists[0].Name + " " + Quoted(lists[0].Values![0].Name) + "\".";
    }

    /// <summary>
    /// The field YouTrack's reason names as "&lt;field&gt; expected", in the project's own
    /// spelling. The longest name that fits wins, so "Fix versions expected" is not "versions".
    /// </summary>
    private static List<ProjectField> Named(IReadOnlyList<ProjectField> defs, string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return [];

        var hit = defs
            .Where(d => Regex.IsMatch(reason, $@"(?<!\w){Regex.Escape(d.Name)}\s+expected\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .MaxBy(d => d.Name.Length);
        return hit is null ? [] : [hit];
    }

    /// <summary>
    /// The fields whose names appear in the command as whole words, case ignored. A name
    /// inside a longer one that also appears ("Version" in "Fix versions") is the longer one.
    /// </summary>
    private static List<ProjectField> InCommand(IReadOnlyList<ProjectField> defs, string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return [];

        var found = defs
            .Where(d => Regex.IsMatch(command, $@"(?<!\w){Regex.Escape(d.Name)}(?!\w)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .ToList();

        return found
            .Where(f => !found.Any(o => o != f && o.Name.Length > f.Name.Length
                                        && o.Name.Contains(f.Name, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    /// <summary>The command syntax for a value with spaces, said once, when any listed value has one.</summary>
    private static string Braces(IEnumerable<ProjectField> fields)
    {
        foreach (var f in fields)
            if (f.Kind != "User" && f.Values?.FirstOrDefault(v => v.Name.Contains(' ')) is { } spaced)
                return $" A value with spaces goes in braces, e.g. \"{f.Name} {{{spaced.Name}}}\".";
        return "";
    }

    private static string Quoted(string value) => value.Contains(' ') ? "{" + value + "}" : value;

    private sealed record YtIssueProject([property: JsonPropertyName("project")] YtProject? Project);
}
