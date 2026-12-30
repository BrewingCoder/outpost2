namespace OutPost2.Core.Auth;

/// <summary>
/// Which of a user's connections a caller may reach (OP2-323).
/// <para>
/// Held as connection <b>ids</b>, never labels. A label is the user's name for a connection
/// and they change it: storing "home" meant renaming home dropped it from the grant, and
/// renaming some other connection <i>to</i> "home" quietly added that one. A label could
/// also contain the comma the old claim was joined with. An id means the same connection
/// for as long as it exists, and nothing else ever.
/// </para>
/// <para>
/// Three shapes, and the difference between the last two is the point of the type:
/// </para>
/// <list type="bullet">
/// <item><see cref="All"/> — every connection, including ones added later. Only ever an
/// explicit consent choice, or a request with no MCP token behind it at all.</item>
/// <item><see cref="Only"/> with ids — exactly those.</item>
/// <item><see cref="Nothing"/> — limited, to nothing. What a limit becomes when every
/// connection it named has gone. It must never collapse into "all": an empty list meaning
/// "no restriction" is precisely how a limit fails open.</item>
/// </list>
/// </summary>
public sealed class ConnectionLimit
{
    /// <summary>
    /// The stored form of <see cref="Nothing"/>. Any non-empty stored value that holds no
    /// valid id reads as Nothing, so this is only the canonical spelling — a label left
    /// behind by an older build fails closed the same way.
    /// </summary>
    public const string StoredNothing = "none";

    /// <summary>The claim value for <see cref="All"/>. An absent claim is NOT all.</summary>
    public const string ClaimAll = "all";

    private readonly HashSet<Guid> _ids;

    private ConnectionLimit(bool limited, IEnumerable<Guid> ids)
    {
        IsLimited = limited;
        _ids = [.. ids];
    }

    public static ConnectionLimit All { get; } = new(false, []);
    public static ConnectionLimit Nothing { get; } = new(true, []);

    public static ConnectionLimit Only(IEnumerable<Guid> ids) => new(true, ids);

    /// <summary>False only for <see cref="All"/>.</summary>
    public bool IsLimited { get; }

    /// <summary>The allowed ids. Empty for both All and Nothing — check <see cref="IsLimited"/>.</summary>
    public IReadOnlyCollection<Guid> Ids => _ids;

    public bool Allows(Guid connectionId) => !IsLimited || _ids.Contains(connectionId);

    // ── stored on oauth_auth_codes / oauth_tokens ────────────────────────────

    /// <summary>
    /// Empty for All, which keeps every row written before this type existed meaning what
    /// it meant (and is what the column defaults to). Otherwise newline-separated ids, or
    /// <see cref="StoredNothing"/>.
    /// </summary>
    public string ToStored() =>
        !IsLimited ? ""
        : _ids.Count == 0 ? StoredNothing
        : string.Join('\n', _ids.Order().Select(i => i.ToString("D")));

    /// <summary>
    /// Reads a stored value. Blank is All. Anything else is a limit, and only the entries
    /// that parse as ids count — so a value with none left in it is Nothing, never All.
    /// </summary>
    public static ConnectionLimit FromStored(string? stored) =>
        string.IsNullOrWhiteSpace(stored) ? All : Only(Parse(stored, '\n'));

    // ── carried on the MCP principal ─────────────────────────────────────────

    public string ToClaim() =>
        !IsLimited ? ClaimAll
        : _ids.Count == 0 ? StoredNothing
        : string.Join(',', _ids.Order().Select(i => i.ToString("D")));

    /// <summary>
    /// Reads the claim. Missing or blank is Nothing: the claim is always written for an
    /// MCP principal, so one without it is a bug, and a bug here must not grant everything.
    /// </summary>
    public static ConnectionLimit FromClaim(string? claim) =>
        string.IsNullOrWhiteSpace(claim) ? Nothing
        : claim.Trim() == ClaimAll ? All
        : Only(Parse(claim, ','));

    private static IEnumerable<Guid> Parse(string value, char separator) =>
        value.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => Guid.TryParse(s, out var g) ? g : (Guid?)null)
            .Where(g => g is not null)
            .Select(g => g!.Value);

    public override string ToString() => !IsLimited ? "all" : $"{_ids.Count} connection(s)";
}

/// <summary>
/// The limit that applies to whatever is running right now. Implemented in the web layer,
/// because only the request knows which token it came with.
/// </summary>
public interface IConnectionLimitSource
{
    ConnectionLimit Current { get; }
}
