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
    /// Returns null when every argument now fits, or a message naming the first that does
    /// not.
    /// </summary>
    public static string? Repair(string toolName, JsonElement inputSchema, IDictionary<string, JsonElement> args)
    {
        if (inputSchema.ValueKind != JsonValueKind.Object
            || !inputSchema.TryGetProperty("properties", out var props)
            || props.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var name in args.Keys.ToList())
        {
            if (!props.TryGetProperty(name, out var schema)) continue;   // unknown names are the SDK's call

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

    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value);
}
