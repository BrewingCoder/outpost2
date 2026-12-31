using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OutPost2.Core.Connections;

namespace OutPost2.Infrastructure.Issues;

/// <summary>One allowed value of a project field. <see cref="Alias"/> is a user's full name.</summary>
/// <param name="Resolved">
/// For a State value: whether setting it resolves the issue — what a caller needs in order to
/// close one (OP2-366). Null when it is not a state, or YouTrack did not say.
/// </param>
public sealed record ProjectFieldValue(string Name, string? Alias = null, bool? Resolved = null);

/// <summary>
/// One custom field as a project defines it (OP2-344): what kind it is, whether it can be
/// left empty, what it falls back to, and — for list fields — the values it takes.
/// </summary>
/// <param name="Kind">
/// What it holds: Enum, State, Owned, Version, Build, User, Group, Integer, Float, String,
/// Date, DateTime, Period, Text — or Unsupported, for a field type this server cannot write.
/// </param>
/// <param name="Values">The values it takes, archived ones left out; null when it is not a list or the list could not be read.</param>
public sealed record ProjectField(
    string Name, string Kind, bool Multi, bool CanBeEmpty,
    IReadOnlyList<string> Defaults, IReadOnlyList<ProjectFieldValue>? Values)
{
    /// <summary>Must have a value and gets none unless one is given.</summary>
    public bool NeedsValue => !CanBeEmpty && Defaults.Count == 0;

    /// <summary>What it takes, in words, with the list of values capped.</summary>
    public string Accepts()
    {
        var many = Multi ? " (several allowed, comma separated)" : "";
        return Kind switch
        {
            "User" when Values is { Count: > 0 } => $"a user's login{many}, e.g. {YouTrackService.Cap(Values.Select(v => v.Name), 10)}",
            "User" => $"a user's login{many}",
            "Group" => $"a group name{many}",
            "Integer" => "a whole number",
            "Float" => "a number",
            "String" => "text",
            "Text" => "text",
            "Date" => "a date, e.g. 2027-01-15",
            "DateTime" => "a date and time, e.g. 2027-01-15T14:30Z",
            "Period" => "a duration, e.g. 2h 30m or 3d",
            "Unsupported" => "a value this server cannot set; set it with update_issue after creating the issue",
            "State" when Values is { Count: > 0 } && Values.All(v => v.Resolved is not null) => States(Values),
            _ when Values is { Count: > 0 } => $"one of{many}: {YouTrackService.Cap(Values.Select(v => v.Name), YouTrackService.MaxListedValues)}",
            _ => $"a value from its list{many}",
        };
    }

    /// <summary>
    /// A state field's values with the resolving ones apart (OP2-366): "close this" is the
    /// usual reason to set a state, and a workflow's names alone do not say which ones close.
    /// Each half is capped on its own, so a long list cannot push the resolving values out.
    /// </summary>
    private static string States(IReadOnlyList<ProjectFieldValue> values)
    {
        var open = values.Where(v => v.Resolved == false).Select(v => v.Name).ToList();
        var resolved = values.Where(v => v.Resolved == true).Select(v => v.Name).ToList();

        if (resolved.Count == 0)
            return $"one of: {YouTrackService.Cap(open, YouTrackService.MaxListedValues)} "
                   + "(none of these resolves the issue)";
        if (open.Count == 0)
            return $"one of: {YouTrackService.Cap(resolved, YouTrackService.MaxListedValues)} (all of these resolve the issue)";
        return $"one of: {YouTrackService.Cap(open, YouTrackService.MaxListedValues)}; or, to resolve (close) the issue: "
               + YouTrackService.Cap(resolved, YouTrackService.MaxListedValues);
    }
}

/// <summary>
/// Setting custom fields when an issue is created (OP2-344).
/// <para>
/// YouTrack will not take a field by name and a bare string: each entry of
/// <c>customFields</c> needs the issue-side <c>$type</c> matching how the PROJECT defines the
/// field, and a value in that type's shape — <c>{name}</c> for list values, <c>{login}</c> for
/// a user, a number, a timestamp, <c>{text}</c>. So the project's definitions are read first
/// and the payload built from them; a name or value that does not match is refused here, with
/// the real choices, rather than sent for YouTrack to refuse in its own words.
/// </para>
/// <para>
/// When creation is refused anyway, the same definitions say which fields must be set and
/// have no default — named with their values, so the conversation can ask and try again. That
/// comes from the definitions, never from parsing YouTrack's English.
/// </para>
/// </summary>
public sealed partial class YouTrackService
{
    internal const int MaxListedValues = 20;
    private const int MaxListedFields = 25;

    /// <summary>
    /// The definitions asked for. Attributes that only some field types have (<c>bundle</c>,
    /// <c>defaultValues</c>) are asked for on all of them; YouTrack fills in what applies.
    /// </summary>
    private const string ProjectFieldQuery =
        "fields=$type,canBeEmpty,emptyFieldText,field(name,fieldType(id,isMultiValue))," +
        "defaultValues(name,login)," +
        "bundle(values(name,archived,isResolved),aggregatedUsers(login,fullName,banned))&$top=200";

    public async Task<(ProjectSummary Project, IReadOnlyList<ProjectField> Fields)> GetProjectFieldsAsync(
        Connection c, string projectShortName, CancellationToken ct = default)
    {
        var project = await FindProjectAsync(c, projectShortName, ct);
        using var http = await ClientAsync(c, ct);
        return (project, await LoadFieldsAsync(http, project, ct));
    }

    private async Task<ProjectSummary> FindProjectAsync(Connection c, string projectShortName, CancellationToken ct)
    {
        // YouTrack wants the internal project id, not the short name a human says out loud.
        var projects = await ListProjectsAsync(c, ct);
        return projects.FirstOrDefault(p =>
                   string.Equals(p.ShortName, projectShortName?.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException(
                   $"No project '{projectShortName}'. Available: {string.Join(", ", projects.Select(p => p.ShortName))}");
    }

    private static async Task<IReadOnlyList<ProjectField>> LoadFieldsAsync(
        HttpClient http, ProjectSummary project, CancellationToken ct)
    {
        using var resp = await http.GetAsync(
            $"api/admin/projects/{Uri.EscapeDataString(project.Id)}/customFields?{ProjectFieldQuery}", ct);
        await EnsureOkAsync(http, resp, $"the request for {project.ShortName}'s field definitions", ct);

        // Parsed by hand: "$type" is a metadata name to System.Text.Json, and the shapes vary
        // by field type anyway. Anything but a JSON array is not a field list — an HTML page
        // served with 200, most likely — and is refused in words rather than thrown as a
        // JsonException no tool catches, or read as "this project has no fields".
        var what = $"the request for {project.ShortName}'s field definitions";
        JsonDocument doc;
        try { doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct)); }
        catch (JsonException) { throw Unreadable(what); }

        using var _ = doc;
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw Unreadable(what);

        var fields = new List<ProjectField>();
        foreach (var e in doc.RootElement.EnumerateArray())
            if (ParseField(e) is { } f) fields.Add(f);
        return fields;
    }

    /// <summary>The same, but null rather than an exception: used only to explain a refusal.</summary>
    private static async Task<IReadOnlyList<ProjectField>?> TryLoadFieldsAsync(
        HttpClient http, ProjectSummary project, CancellationToken ct)
    {
        try { return await LoadFieldsAsync(http, project, ct); }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException) { return null; }

        // HttpClient's own timeout arrives as a TaskCanceledException. Letting it escape here
        // would lose YouTrack's reason for the refusal being explained, which is the thing the
        // caller actually needs; only the caller's own cancellation is passed on.
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    private static ProjectField? ParseField(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        if (!e.TryGetProperty("field", out var field) || field.ValueKind != JsonValueKind.Object) return null;
        var name = Str(field, "name");
        if (string.IsNullOrWhiteSpace(name)) return null;

        string? typeId = null;
        bool? multiFlag = null;
        if (field.TryGetProperty("fieldType", out var ft) && ft.ValueKind == JsonValueKind.Object)
        {
            typeId = Str(ft, "id");
            if (ft.TryGetProperty("isMultiValue", out var m) && m.ValueKind is JsonValueKind.True or JsonValueKind.False)
                multiFlag = m.GetBoolean();
        }
        var multi = multiFlag ?? (typeId?.EndsWith("[*]", StringComparison.Ordinal) ?? false);

        var projectType = Str(e, "$type") ?? "";
        var kind = projectType switch
        {
            "EnumProjectCustomField" => "Enum",
            "StateProjectCustomField" => "State",
            "OwnedProjectCustomField" => "Owned",
            "VersionProjectCustomField" => "Version",
            "BuildProjectCustomField" => "Build",
            "UserProjectCustomField" => "User",
            "GroupProjectCustomField" => "Group",
            "PeriodProjectCustomField" => "Period",
            "TextProjectCustomField" => "Text",
            "SimpleProjectCustomField" => (typeId ?? "").ToLowerInvariant() switch
            {
                "integer" => "Integer",
                "float" => "Float",
                "string" => "String",
                "date" => "Date",
                "date and time" => "DateTime",
                _ => "Unsupported",
            },
            _ => "Unsupported",
        };

        var canBeEmpty = !e.TryGetProperty("canBeEmpty", out var cbe) || cbe.ValueKind != JsonValueKind.False;

        var defaults = new List<string>();
        if (e.TryGetProperty("defaultValues", out var dv))
        {
            IEnumerable<JsonElement> items = dv.ValueKind switch
            {
                JsonValueKind.Array => dv.EnumerateArray(),
                JsonValueKind.Object => [dv],
                _ => [],
            };
            foreach (var d in items)
                if (d.ValueKind == JsonValueKind.Object && (Str(d, "name") ?? Str(d, "login")) is { Length: > 0 } v)
                    defaults.Add(v);
        }

        List<ProjectFieldValue>? values = null;
        if (e.TryGetProperty("bundle", out var bundle) && bundle.ValueKind == JsonValueKind.Object)
        {
            if (kind == "User" && bundle.TryGetProperty("aggregatedUsers", out var users) && users.ValueKind == JsonValueKind.Array)
            {
                values = users.EnumerateArray()
                    .Where(u => u.ValueKind == JsonValueKind.Object
                                && !(u.TryGetProperty("banned", out var b) && b.ValueKind == JsonValueKind.True))
                    .Select(u => (Login: Str(u, "login"), Full: Str(u, "fullName")))
                    .Where(u => !string.IsNullOrWhiteSpace(u.Login))
                    .Select(u => new ProjectFieldValue(u.Login!, u.Full))
                    .ToList();
            }
            else if (kind != "User" && bundle.TryGetProperty("values", out var vals) && vals.ValueKind == JsonValueKind.Array)
            {
                values = vals.EnumerateArray()
                    .Where(v => v.ValueKind == JsonValueKind.Object
                                && !(v.TryGetProperty("archived", out var a) && a.ValueKind == JsonValueKind.True))
                    .Select(v => (Name: Str(v, "name"), Resolved: kind == "State" ? Flag(v, "isResolved") : null))
                    .Where(v => !string.IsNullOrWhiteSpace(v.Name))
                    .Select(v => new ProjectFieldValue(v.Name!, Resolved: v.Resolved))
                    .ToList();
            }
        }

        return new ProjectField(name, kind, multi, canBeEmpty, defaults, values);
    }

    private static string? Str(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Flag(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    /// <summary>
    /// The <c>customFields</c> array for the requested values, or an
    /// <see cref="InvalidOperationException"/> naming what did not match and what would have.
    /// Every problem is collected before refusing, so one retry can fix them all.
    /// </summary>
    internal static JsonArray BuildCustomFields(
        string projectShortName, IReadOnlyList<ProjectField> defs, IReadOnlyDictionary<string, string> wanted)
    {
        var problems = new List<string>();
        var result = new JsonArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (rawName, rawValue) in wanted)
        {
            var name = (rawName ?? "").Trim();
            var value = (rawValue ?? "").Trim();

            var def = defs.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
            if (def is null)
            {
                problems.Add($"{projectShortName} has no field called \"{name}\". Its fields are: "
                             + Cap(defs.Select(d => d.Name), MaxListedFields) + ".");
                continue;
            }

            if (!seen.Add(def.Name))
            {
                problems.Add($"\"{def.Name}\" was given more than once.");
                continue;
            }

            if (value.Length == 0)
            {
                problems.Add($"No value was given for {def.Name}; it takes {def.Accepts()}.");
                continue;
            }

            var (node, problem) = Value(def, value);
            if (problem is not null) { problems.Add(problem); continue; }

            // Property order as YouTrack's own examples have it: name, $type, value.
            result.Add(new JsonObject
            {
                ["name"] = def.Name,
                ["$type"] = IssueType(def),
                ["value"] = node,
            });
        }

        if (problems.Count > 0)
            throw new InvalidOperationException(
                "The issue was not created: " + string.Join(" ", problems)
                + " Fix the fields and call create_issue again.");

        return result;
    }

    /// <summary>The issue-side <c>$type</c> YouTrack needs for a value of this project field.</summary>
    internal static string IssueType(ProjectField f) => f.Kind switch
    {
        "State" => "StateIssueCustomField",
        "Enum" or "Owned" or "Version" or "Build" or "User" or "Group" =>
            $"{(f.Multi ? "Multi" : "Single")}{f.Kind}IssueCustomField",
        "Date" => "DateIssueCustomField",
        "Period" => "PeriodIssueCustomField",
        "Text" => "TextIssueCustomField",
        _ => "SimpleIssueCustomField",
    };

    private static (JsonNode? Node, string? Problem) Value(ProjectField def, string value)
    {
        switch (def.Kind)
        {
            case "Unsupported":
                return (null, $"{def.Name} is a kind of field this server cannot set at creation; leave it out and "
                              + "set it afterwards with update_issue.");

            case "Integer":
                return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                    ? (JsonValue.Create(n), null)
                    : (null, $"{def.Name} takes a whole number, not \"{value}\".");

            case "Float":
                return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
                    ? (JsonValue.Create(d), null)
                    : (null, $"{def.Name} takes a number, not \"{value}\".");

            case "String":
                return (JsonValue.Create(value), null);

            case "Text":
                return (new JsonObject { ["text"] = value }, null);

            case "Period":
                // YouTrack parses its own notation ("2h 30m", "3d"), and what a day or week is
                // depends on the instance's time-tracking settings — so it is passed through.
                return (new JsonObject { ["presentation"] = value }, null);

            case "Date":
                // A date field holds a moment; noon UTC keeps the same calendar day for anyone
                // between UTC-11 and UTC+11, where midnight would show the day before in the
                // Americas.
                return DateTime.TryParseExact(value, ["yyyy-MM-dd", "yyyy-M-d"], CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day)
                    ? (JsonValue.Create(new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, TimeSpan.Zero)
                        .ToUnixTimeMilliseconds()), null)
                    : (null, $"{def.Name} takes a date as YYYY-MM-DD, not \"{value}\".");

            case "DateTime":
                return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
                    ? (JsonValue.Create(at.ToUnixTimeMilliseconds()), null)
                    : (null, $"{def.Name} takes a date and time, e.g. 2027-01-15T14:30Z, not \"{value}\".");
        }

        // List fields: one value, or several when the field takes several.
        var parts = def.Multi && !MatchesWhole(def, value)
            ? value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [value];

        var nodes = new List<JsonNode>();
        foreach (var part in parts)
        {
            var (chosen, problem) = Pick(def, part);
            if (problem is not null) return (null, problem);
            nodes.Add(def.Kind == "User" ? new JsonObject { ["login"] = chosen } : new JsonObject { ["name"] = chosen });
        }

        if (!def.Multi) return (nodes[0], null);
        var array = new JsonArray();
        foreach (var node in nodes) array.Add(node);
        return (array, null);
    }

    private static bool MatchesWhole(ProjectField def, string value) =>
        def.Values?.Any(v => string.Equals(v.Name, value, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>
    /// The value as the project spells it. Case is ignored; a user matches by login or full
    /// name. When the list could not be read the value is passed as given and YouTrack decides.
    /// </summary>
    private static (string? Value, string? Problem) Pick(ProjectField def, string want)
    {
        if (def.Values is not { Count: > 0 } values) return (want, null);

        var hit = values.FirstOrDefault(v => string.Equals(v.Name, want, StringComparison.OrdinalIgnoreCase))
                  ?? (def.Kind == "User"
                      ? values.FirstOrDefault(v => string.Equals(v.Alias, want, StringComparison.OrdinalIgnoreCase))
                      : null);
        if (hit is not null) return (hit.Name, null);

        return (null, def.Kind == "User"
            ? $"{def.Name} has no user \"{want}\". Give a login, e.g. {Cap(values.Select(v => v.Name), 10)}."
            : $"{def.Name} has no value \"{want}\". It takes one of: {Cap(values.Select(v => v.Name), MaxListedValues)}.");
    }

    /// <summary>
    /// The required fields a refused creation did not set, in words — or null when there are
    /// none, or the definitions could not be read.
    /// </summary>
    internal static string? MissingRequired(IReadOnlyList<ProjectField>? defs, IEnumerable<string>? given)
    {
        if (defs is null) return null;
        var have = new HashSet<string>((given ?? []).Select(g => g.Trim()), StringComparer.OrdinalIgnoreCase);
        var missing = defs.Where(d => d.NeedsValue && !have.Contains(d.Name)).ToList();
        if (missing.Count == 0) return null;

        var example = string.Join(", ", missing.Take(3).Select(m =>
            $"\"{m.Name}\": \"{(m.Values is { Count: > 0 } v ? v[0].Name : "…")}\""));

        return "This project requires fields that were not given and have no default: "
               + string.Join("; ", missing.Take(MaxListedFields).Select(m => $"{m.Name} ({m.Accepts()})"))
               + (missing.Count > MaxListedFields ? $"; and {missing.Count - MaxListedFields} more" : "")
               + ". Ask the user which values to use, then call create_issue again with fields, e.g. {"
               + example + "}.";
    }

    /// <summary>Up to <paramref name="max"/> items, comma separated, saying how many more there are.</summary>
    internal static string Cap(IEnumerable<string> items, int max)
    {
        var all = items.ToList();
        return all.Count <= max
            ? string.Join(", ", all)
            : string.Join(", ", all.Take(max)) + $", and {all.Count - max} more";
    }
}
