using System.Globalization;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace OutPost2.Web.Mcp;

/// <summary>
/// Arguments that arrive in the wrong JSON shape are repaired when the intent is
/// unambiguous, and otherwise refused with a message that says which argument and what it
/// should look like (OP2-357).
/// <para>
/// Before this, a model that sent <c>fields</c> as the string
/// <c>"{\"Story Points\": \"2\"}"</c> instead of an object, typically because its copy of
/// the schema was stale, got the SDK's generic "An error occurred invoking 'create_issue'"
/// and could not recover. The binding failure happens inside the SDK, before the tool runs,
/// so the tool itself never sees it. Hence a request filter that checks against the tool's
/// own published input schema first.
/// </para>
/// <para>
/// Repairs are limited to encodings that cannot mean anything else: JSON text where an
/// object or array is wanted, a number or boolean written as text, and a scalar where text
/// is wanted. Nothing is guessed: a value that still does not fit is refused, naming the
/// argument.
/// </para>
/// <para>
/// Argument NAMES are checked too (OP2-376). The SDK binds arguments to parameters by exact,
/// case-sensitive name and silently drops the rest, so <c>list_mail(folder=..., limit=3)</c>
/// against a tool that declared neither returned the Inbox's newest ten as if that had been
/// asked (OP2-300). Now a name the schema declares passes; one that differs only by case or
/// <c>_</c>/<c>-</c> separators is renamed to the declared one; anything else is refused,
/// naming it and listing what the tool takes. A suggestion may be offered, but a different
/// word is never mapped.
/// </para>
/// </summary>
public static class ToolArgumentRepair
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (ctx, ct) =>
        {
            var p = ctx.Params;
            if (p?.Arguments is { Count: > 0 } args)
            {
                var tool = ctx.MatchedPrimitive as McpServerTool;
                if (tool is null
                    && ctx.Server.ServerOptions.ToolCollection is { } tools
                    && tools.TryGetPrimitive(p.Name, out var found))
                    tool = found;

                if (tool is not null && Repair(tool.ProtocolTool.Name, tool.ProtocolTool.InputSchema, args) is { } problem)
                    return new CallToolResult
                    {
                        IsError = true,
                        Content = [new TextContentBlock { Text = problem }],
                    };
            }

            return await next(ctx, ct);
        };

    /// <summary>
    /// Repairs <paramref name="args"/> in place against <paramref name="inputSchema"/>.
    /// Returns null when every argument now fits, or a message saying what does not.
    /// </summary>
    public static string? Repair(string toolName, JsonElement inputSchema, IDictionary<string, JsonElement> args)
    {
        if (inputSchema.ValueKind != JsonValueKind.Object
            || !inputSchema.TryGetProperty("properties", out var props)
            || props.ValueKind != JsonValueKind.Object)
            return null;

        if (CheckNames(toolName, inputSchema, props, args) is { } nameProblem)
            return nameProblem;

        foreach (var name in args.Keys.ToList())
        {
            if (!props.TryGetProperty(name, out var schema)) continue;   // _meta, or an open schema's extras

            var (fixedValue, problem) = Fit(args[name], schema);
            if (problem is not null)
                return $"{toolName}: the argument '{name}' {problem}{Hint(schema)} Nothing was done; call again with it corrected.";
            if (fixedValue is { } v) args[name] = v;
        }
        return null;
    }

    /// <summary>The repaired value (null if unchanged), or why it cannot be used.</summary>
    private static (JsonElement? Value, string? Problem) Fit(JsonElement value, JsonElement schema)
    {
        var types = Types(schema);
        if (types.Count == 0) return (null, null);                       // unconstrained

        if (value.ValueKind == JsonValueKind.Null)
            return types.Contains("null") ? (null, null) : (null, $"cannot be null: it must be {Describe(types, schema)}.");

        if (types.Contains("object"))
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                if (!TryParse(value.GetString(), JsonValueKind.Object, out var parsed))
                    return types.Contains("string") ? (null, null)
                        : (null, $"was given as text, but it must be {Describe(types, schema)}.");
                value = parsed;
                var (inner, why) = FitMap(value, schema);
                return why is not null ? (null, why) : (inner ?? value, null);
            }
            if (value.ValueKind == JsonValueKind.Object) return FitMap(value, schema);
        }

        if (types.Contains("array"))
        {
            if (value.ValueKind == JsonValueKind.Array) return (null, null);
            if (value.ValueKind == JsonValueKind.String && TryParse(value.GetString(), JsonValueKind.Array, out var parsed))
                return (parsed, null);
        }

        if (types.Contains("integer") || types.Contains("number"))
        {
            if (value.ValueKind == JsonValueKind.Number) return (null, null);
            // No thousands separators: .NET does not check where they go, so "1,5" would
            // become 15, a guess that changes the meaning.
            if (value.ValueKind == JsonValueKind.String
                && decimal.TryParse(value.GetString()?.Trim(), NumberStyles.Integer | NumberStyles.AllowDecimalPoint,
                                    CultureInfo.InvariantCulture, out var d))
            {
                if (types.Contains("number")) return (Element(d), null);
                // "3.0" is 3, but serialising the decimal keeps its scale and the int binder
                // refuses 3.0; written as a long it binds.
                if (decimal.Truncate(d) == d && d is >= long.MinValue and <= long.MaxValue)
                    return (Element((long)d), null);
            }
        }

        if (types.Contains("boolean"))
        {
            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return (null, null);
            if (value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString()?.Trim(), out var b))
                return (Element(b), null);
        }

        if (types.Contains("string"))
        {
            if (value.ValueKind == JsonValueKind.String) return (null, null);
            if (value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                return (Element(value.GetRawText()), null);
        }

        return (null, $"was given as {Kind(value)}, but it must be {Describe(types, schema)}.");
    }

    /// <summary>
    /// A map whose values must be text: numbers and booleans are written as text, since
    /// <c>{"Story Points": 2}</c> plainly means "2". Nested objects and lists are refused.
    /// </summary>
    private static (JsonElement? Value, string? Problem) FitMap(JsonElement map, JsonElement schema)
    {
        if (!schema.TryGetProperty("additionalProperties", out var valueSchema)
            || valueSchema.ValueKind != JsonValueKind.Object)
            return (null, null);

        var valueTypes = Types(valueSchema);
        if (!valueTypes.Contains("string")) return (null, null);

        var changed = false;
        var result = new Dictionary<string, string?>();
        foreach (var e in map.EnumerateObject())
        {
            switch (e.Value.ValueKind)
            {
                case JsonValueKind.String:
                    result[e.Name] = e.Value.GetString();
                    break;
                case JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                    result[e.Name] = e.Value.GetRawText();
                    changed = true;
                    break;
                case JsonValueKind.Null:
                    // Passed through as it always was: the binder accepts it, and the tool's
                    // own answer ("No value was given for Type; it takes ...") is the better one.
                    result[e.Name] = null;
                    break;
                default:
                    return (null, $"has a value for \"{e.Name}\" that is {Kind(e.Value)}; every value must be text.");
            }
        }
        return changed ? (Element(result), null) : (null, null);
    }

    private static bool TryParse(string? text, JsonValueKind want, out JsonElement parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;

            // Encoded twice: the JSON text was itself sent as a quoted JSON string, quotes
            // and escapes included. Seen live from a client passing a value through
            // literally. One more level is unambiguous; beyond that, refuse.
            if (root.ValueKind == JsonValueKind.String)
            {
                var inner = root.GetString();
                if (string.IsNullOrWhiteSpace(inner)) return false;
                using var innerDoc = JsonDocument.Parse(inner);
                if (innerDoc.RootElement.ValueKind != want) return false;
                parsed = innerDoc.RootElement.Clone();
                return true;
            }

            if (root.ValueKind != want) return false;
            parsed = root.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static HashSet<string> Types(JsonElement schema)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!schema.TryGetProperty("type", out var t)) return set;
        if (t.ValueKind == JsonValueKind.String) set.Add(t.GetString()!);
        else if (t.ValueKind == JsonValueKind.Array)
            foreach (var x in t.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String) set.Add(x.GetString()!);
        return set;
    }

    private static string Describe(HashSet<string> types, JsonElement schema)
    {
        var parts = new List<string>();
        if (types.Contains("object"))
            parts.Add(schema.TryGetProperty("additionalProperties", out var ap) && Types(ap).Contains("string")
                ? "an object of name to text value, e.g. {\"Name\": \"value\"}"
                : "an object");
        if (types.Contains("array")) parts.Add("a list");
        if (types.Contains("integer")) parts.Add("a whole number");
        else if (types.Contains("number")) parts.Add("a number");
        if (types.Contains("boolean")) parts.Add("true or false");
        if (types.Contains("string")) parts.Add("text");
        return parts.Count == 0 ? "something else" : string.Join(" or ", parts);
    }

    private static string Kind(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => "text",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "true/false",
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "a list",
        JsonValueKind.Null => "null",
        _ => "an unreadable value",
    };

    /// <summary>The argument's own description, which carries the example.</summary>
    private static string Hint(JsonElement schema) =>
        schema.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
            ? " (" + d.GetString()!.TrimEnd('.') + ".)"
            : "";

    // ── names (OP2-376) ─────────────────────────────────────────────────────

    /// <summary>
    /// MCP's own reserved key. The protocol carries <c>_meta</c> in the request params, not in
    /// <c>arguments</c>, and the SDK reads it from there; a client that nests it in the
    /// arguments anyway is not asking the tool anything, so it is left alone, and never
    /// folded onto a tool argument called <c>meta</c>.
    /// </summary>
    private const string ReservedMeta = "_meta";

    /// <summary>
    /// Renames separator and case variants of declared names in place, and refuses any
    /// name the schema does not declare. Returns null when every name is now a declared one.
    /// <para>
    /// Not checked at all when the schema declares no properties (a tool that takes nothing
    /// can only give the one answer, and some clients send a placeholder argument to such
    /// tools) or when it explicitly allows extras (<c>additionalProperties</c> true or a
    /// schema, <c>patternProperties</c>, or a non-false <c>unevaluatedProperties</c>). An
    /// ABSENT <c>additionalProperties</c> is read as closed, not as JSON Schema's default of
    /// open: the SDK never emits the keyword, and the handler behind the schema is a method
    /// with fixed parameters, so an undeclared argument has nowhere to go but the floor.
    /// </para>
    /// </summary>
    private static string? CheckNames(
        string toolName, JsonElement inputSchema, JsonElement props, IDictionary<string, JsonElement> args)
    {
        var declared = props.EnumerateObject().Select(p => p.Name).ToList();
        if (declared.Count == 0 || AllowsExtras(inputSchema)) return null;

        var exact = new HashSet<string>(declared, StringComparer.Ordinal);
        var byFolded = declared.GroupBy(Fold, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var unknown = new List<string>();
        var ambiguous = new List<(string Given, List<string> Could)>();
        var renames = new Dictionary<string, List<string>>(StringComparer.Ordinal);   // declared -> variants given

        foreach (var given in args.Keys)
        {
            if (exact.Contains(given) || given == ReservedMeta) continue;

            if (!byFolded.TryGetValue(Fold(given), out var matches)) unknown.Add(given);
            else if (matches.Count > 1) ambiguous.Add((given, matches));
            else
            {
                if (!renames.TryGetValue(matches[0], out var variants)) renames[matches[0]] = variants = [];
                variants.Add(given);
            }
        }

        var said = new List<string>();

        if (unknown.Count > 0)
            said.Add((unknown.Count == 1 ? "there is no argument " : "there are no arguments ")
                     + string.Join(", ", unknown.Select(u => Quote(u) + SuggestionFor(u, declared))) + ".");

        foreach (var (given, could) in ambiguous)
            said.Add($"'{given}' could be {string.Join(" or ", could.Select(Quote))}; it is not clear which was meant.");

        foreach (var (name, variants) in renames)
        {
            var given = args.ContainsKey(name) ? variants.Prepend(name).ToList() : variants;
            if (given.Count > 1)
                said.Add($"{JoinAnd(given.Select(Quote))} are the same argument, given {given.Count} times; send it once, as '{name}'.");
        }

        if (said.Count > 0)
            return $"{toolName}: {string.Join(" ", said)} It takes: {string.Join(", ", declared)}."
                   + " Nothing was done; call again with it corrected.";

        foreach (var (name, variants) in renames)
        {
            var value = args[variants[0]];
            args.Remove(variants[0]);
            args[name] = value;
        }
        return null;
    }

    private static bool AllowsExtras(JsonElement schema)
    {
        static bool Open(JsonElement s, string keyword) =>
            s.TryGetProperty(keyword, out var v) && v.ValueKind is not JsonValueKind.False;

        return Open(schema, "additionalProperties")
               || Open(schema, "unevaluatedProperties")
               || schema.TryGetProperty("patternProperties", out var pp) && pp.ValueKind == JsonValueKind.Object
                  && pp.EnumerateObject().Any();
    }

    /// <summary>Case and <c>_</c>/<c>-</c> separators removed: <c>issue_key</c>, <c>IssueKey</c>, <c>issue-key</c> → <c>issuekey</c>.</summary>
    private static string Fold(string name) =>
        new(name.Where(c => c is not ('_' or '-')).Select(char.ToLowerInvariant).ToArray());

    private static string Quote(string s) => $"'{s}'";

    private static string JoinAnd(IEnumerable<string> items)
    {
        var list = items.ToList();
        return list.Count <= 1 ? string.Concat(list) : string.Join(", ", list[..^1]) + " and " + list[^1];
    }

    // ── suggestions: offered in the refusal, never applied ──────────────────

    /// <summary>
    /// Words that callers use for the same thing. Only ever used to SUGGEST a declared name in
    /// a refusal; a synonym is a different word, and is never mapped.
    /// </summary>
    private static readonly string[][] SynonymGroups =
    [
        ["id", "key", "handle"],
        ["count", "limit", "max", "top"],
        ["connection", "account", "mailbox", "tenant"],
        ["text", "body", "content"],
        ["subject", "title", "summary"],
        ["query", "q", "search"],
        ["message", "mail", "email", "msg"],
        ["ev", "event"],
        ["to", "recipient", "recipients"],
        ["repo", "repository"],
        ["who", "invite", "attendees", "participants"],
        ["minutes", "duration"],
        ["start", "begin"],
        ["end", "until"],
    ];

    private static readonly Dictionary<string, string[]> Synonyms = SynonymGroups
        .SelectMany(g => g.Select(w => (w, g)))
        .GroupBy(x => x.w, StringComparer.Ordinal)
        .ToDictionary(x => x.Key, x => x.SelectMany(y => y.g).Distinct().ToArray(), StringComparer.Ordinal);

    /// <summary>Trailing words that add nothing to which argument is meant: <c>folderName</c>, <c>messageId</c>, <c>maxResults</c>.</summary>
    private static readonly HashSet<string> Droppable = new(StringComparer.Ordinal) { "id", "name", "handle", "results" };

    /// <summary>" (did you mean 'x'?)", or "" when nothing is close enough to be worth saying.</summary>
    private static string SuggestionFor(string given, IReadOnlyList<string> declared)
    {
        var picks = Suggest(given, declared);
        return picks.Count == 0 ? "" : $" (did you mean {string.Join(" or ", picks.Select(Quote))}?)";
    }

    /// <summary>
    /// The declared names closest to <paramref name="given"/>, best tier first: the same words
    /// or their synonyms; then a small edit distance; then one name containing the other.
    /// Empty when no tier finds anything, and at most two names, so it stays a hint.
    /// </summary>
    private static IReadOnlyList<string> Suggest(string given, IReadOnlyList<string> declared)
    {
        var folded = declared.Select(d => (Name: d, Folded: Fold(d))).ToList();
        var g = Fold(given);
        if (g.Length == 0) return [];

        var forms = WordForms(Words(given));
        var tier = folded.Where(d => forms.Contains(d.Folded)).Select(d => d.Name).ToList();

        if (tier.Count == 0)
        {
            var best = folded.Select(d => (d.Name, Distance: Distance(g, d.Folded)))
                .Where(x => x.Distance <= (Math.Min(g.Length, Fold(x.Name).Length) <= 4 ? 1 : 2))
                .ToList();
            if (best.Count > 0)
            {
                var min = best.Min(x => x.Distance);
                tier = best.Where(x => x.Distance == min).Select(x => x.Name).ToList();
            }
        }

        if (tier.Count == 0)
            tier = folded.Where(d =>
            {
                var (shorter, longer) = d.Folded.Length <= g.Length ? (d.Folded, g) : (g, d.Folded);
                return shorter.Length >= 4 && (longer.StartsWith(shorter, StringComparison.Ordinal)
                                               || longer.EndsWith(shorter, StringComparison.Ordinal));
            }).Select(d => d.Name).ToList();

        return tier.Take(2).ToList();
    }

    /// <summary><c>maxResults</c>, <c>max_results</c>, <c>MAX-RESULTS</c> → max, results.</summary>
    private static List<string> Words(string name)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            var boundary = c is '_' or '-' or ' '
                           || char.IsUpper(c) && i > 0 && (char.IsLower(name[i - 1])
                                                          || i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1]));
            if (boundary && current.Length > 0) { words.Add(current.ToString()); current.Clear(); }
            if (c is not ('_' or '-' or ' ')) current.Append(char.ToLowerInvariant(c));
        }
        if (current.Length > 0) words.Add(current.ToString());
        return words;
    }

    /// <summary>Every folded spelling reachable by swapping words for synonyms, with or without a droppable last word.</summary>
    private static HashSet<string> WordForms(List<string> words)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var variants = new List<List<string>> { words };
        if (words.Count > 1 && Droppable.Contains(words[^1])) variants.Add(words[..^1]);

        foreach (var v in variants)
        {
            IEnumerable<string> acc = [""];
            foreach (var w in v)
            {
                var options = Synonyms.TryGetValue(w, out var syn) ? syn : [w];
                acc = acc.SelectMany(a => options.Select(o => a + o)).Take(256).ToList();
            }
            result.UnionWith(acc);
        }
        return result;
    }

    /// <summary>Edit distance counting an adjacent swap as one edit (optimal string alignment).</summary>
    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
        for (var j = 1; j <= b.Length; j++)
        {
            var cost = a[i - 1] == b[j - 1] ? 0 : 1;
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
            if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
        }
        return d[a.Length, b.Length];
    }

    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value);
}
