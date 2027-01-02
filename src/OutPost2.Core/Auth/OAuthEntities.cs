namespace OutPost2.Core.Auth;

/// <summary>
/// An MCP client that registered itself (RFC 7591). Claude registers dynamically the
/// first time a user adds the connector, so we cannot pre-provision these.
/// </summary>
public sealed class OAuthClient
{
    public required string ClientId { get; init; }
    public required string ClientName { get; set; }

    /// <summary>Newline-separated. Redemption must match one EXACTLY — a prefix match here is an open redirect.</summary>
    public required string RedirectUris { get; set; }

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// When a person last consented to this client, or it last redeemed a code or refreshed
    /// (OP2-329). Null until the first of those. Housekeeping deletes a client nothing refers
    /// to any more once it has gone unused long enough — registration is anonymous, so without
    /// that the table only grows. A registration never used goes after
    /// <c>OAuthOptions.UnusedClientLifetime</c>; one that was used is kept for
    /// <c>OAuthOptions.UsedClientIdleLifetime</c> after its last use, because the app behind it
    /// has cached its client_id and will present it again when its person reconnects.
    /// </summary>
    public DateTimeOffset? LastUsedAt { get; set; }

    public IReadOnlyList<string> Redirects() =>
        RedirectUris.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>Short-lived authorization code, PKCE-bound.</summary>
public sealed class OAuthAuthCode
{
    public required string Code { get; init; }
    public required string ClientId { get; init; }
    public required Guid UserId { get; init; }
    public required string RedirectUri { get; init; }

    /// <summary>S256 challenge. Required — a public client without PKCE is interceptable.</summary>
    public required string CodeChallenge { get; init; }

    /// <summary>
    /// Connections this grant may reach, in <see cref="ConnectionLimit"/>'s stored form:
    /// empty for all of them, otherwise newline-separated connection ids, or
    /// <see cref="ConnectionLimit.StoredNothing"/>. Lets a phone connector be limited to
    /// "home" while leaving the employer's mailbox out of reach — the honest answer to "do
    /// I want work mail on my personal assistant".
    /// </summary>
    public string ConnectionScope { get; set; } = "";

    public ConnectionLimit Limit() => ConnectionLimit.FromStored(ConnectionScope);

    public required DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? ConsumedAt { get; set; }

    /// <summary>
    /// The token family this code started, stamped in the same statement that consumes it
    /// (OP2-325). Null until then. A code presented again after it was spent is the shape of
    /// a leaked code, and RFC 9700 §4.2.4 says to revoke what it minted: this is how we find
    /// that.
    /// </summary>
    public Guid? FamilyId { get; set; }

    public bool IsUsable(DateTimeOffset now) => ConsumedAt is null && now < ExpiresAt;
}

/// <summary>
/// The access token we issue to an MCP client — "type 3" in OP2-5, and the most powerful
/// object in the system: it transitively unlocks every connection the user owns, and it
/// lives on someone else's infrastructure.
/// <para>
/// Stored as a SHA-256 hash, never in the clear: a database leak must not hand an attacker
/// working credentials to every user's mail.
/// </para>
/// </summary>
public sealed class OAuthToken
{
    public required string TokenHash { get; init; }
    public required Guid UserId { get; init; }
    public required string ClientId { get; init; }

    /// <summary>Opaque refresh token hash, so a long-lived session never needs a long-lived access token.</summary>
    public string? RefreshTokenHash { get; set; }

    /// <summary>
    /// Which connections this token reaches, in <see cref="ConnectionLimit"/>'s stored form.
    /// Empty means every connection, including ones added later — a choice the user made
    /// explicitly on the consent page. Otherwise connection ids, never labels (OP2-323).
    /// </summary>
    public string ConnectionScope { get; set; } = "";

    public DateTimeOffset IssuedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>When the ACCESS token stops working. An hour, never past <see cref="FamilyExpiresAt"/>.</summary>
    public required DateTimeOffset ExpiresAt { get; set; }

    /// <summary>
    /// Every token descended from one consent shares this (OP2-324). A code redemption starts
    /// a family; each refresh adds the next generation to it. When a token that was already
    /// rotated is presented again, someone else has a copy of it — and since there is no
    /// telling which copy is the real client's, the whole family is revoked, the newest token
    /// included (RFC 9700 §4.14.2).
    /// <para>
    /// Tokens that existed before the migration each got a family of their own: the link to
    /// their predecessors was never stored, so it cannot be recovered.
    /// </para>
    /// </summary>
    public Guid FamilyId { get; set; }

    /// <summary>
    /// The absolute end of the grant, set at consent and inherited unchanged by every rotation,
    /// so use cannot keep a grant alive forever. See <c>OAuthOptions.RefreshAbsoluteLifetime</c>.
    /// </summary>
    public DateTimeOffset FamilyExpiresAt { get; set; }

    /// <summary>
    /// When THIS refresh token stops working if it is never used: the idle limit from its
    /// issue, capped at <see cref="FamilyExpiresAt"/>.
    /// </summary>
    public DateTimeOffset RefreshExpiresAt { get; set; }

    /// <summary>Set by "disconnect Claude". Checked on every call, so revocation is immediate.</summary>
    public DateTimeOffset? RevokedAt { get; set; }

    /// <summary>
    /// When this token's refresh half was spent on a rotation — as opposed to being revoked by
    /// the user. Always set together with <see cref="RevokedAt"/>. It is what tells a replay of
    /// a rotated token (theft, or a client racing itself) from a token that was simply turned
    /// off, and its timestamp is what separates those two.
    /// </summary>
    public DateTimeOffset? RotatedAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    /// <summary>Shown in the UI so a user can tell two connectors apart before revoking one.</summary>
    public string? Label { get; set; }

    public bool IsUsable(DateTimeOffset now) => RevokedAt is null && now < ExpiresAt;

    /// <summary>Whether the refresh half could still be exchanged, ignoring who presents it.</summary>
    public bool CanRefresh(DateTimeOffset now) =>
        RevokedAt is null && RefreshTokenHash is not null && now < RefreshExpiresAt && now < FamilyExpiresAt;

    /// <summary>What this token may reach. Enforced for every MCP call by the connection store.</summary>
    public ConnectionLimit Limit() => ConnectionLimit.FromStored(ConnectionScope);

    /// <summary>True when this token may act on the connection with this id.</summary>
    public bool Allows(Guid connectionId) => Limit().Allows(connectionId);
}
