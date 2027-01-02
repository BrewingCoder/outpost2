namespace OutPost2.Infrastructure.Auth;

/// <summary>
/// How long the grants we issue to MCP clients live (OP2-324).
/// <para>
/// A refresh token is the long-lived half of a grant, and it sits on someone else's
/// infrastructure. Before these existed it never expired at all: a row two years old still
/// refreshed. Three limits now apply, and the first to arrive ends the token:
/// </para>
/// <list type="bullet">
///   <item><see cref="RefreshAbsoluteLifetime"/> — counted from the consent, and NOT renewed
///   by rotation. After it the user consents again, however busy the client has been.</item>
///   <item><see cref="RefreshIdleLifetime"/> — counted from the last rotation. A connector
///   nobody has used for this long is abandoned, and its token is only a liability.</item>
///   <item>Revocation, by the user or by reuse detection.</item>
/// </list>
/// </summary>
public sealed class OAuthOptions
{
    public const string SectionName = "OutPost2:OAuth";

    /// <summary>
    /// The hard end of a grant, from the moment the user approved it. Every token rotated out
    /// of that grant inherits the same deadline, so an attacker holding a refresh token cannot
    /// keep it alive forever just by using it.
    /// <para>
    /// The <c>RefreshTokenFamilies</c> migration gives every token that existed before it 30
    /// days from the migration. Changing this value does not move those.
    /// </para>
    /// </summary>
    public TimeSpan RefreshAbsoluteLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// How long a refresh token may sit unused. Each rotation issues a new one with a fresh
    /// idle deadline, capped at the grant's absolute one.
    /// </summary>
    public TimeSpan RefreshIdleLifetime { get; set; } = TimeSpan.FromDays(14);

    /// <summary>
    /// How soon after a refresh token was spent it may be presented again WITHOUT that counting
    /// as theft (OP2-325).
    /// <para>
    /// A spent token presented again is refused either way — exactly one request ever wins.
    /// The question is only whether the whole grant dies with it. Inside this window it does
    /// not: two refreshes fired together by one client, or a retry sent before the first
    /// answer arrived, are a race with itself, and logging the user out for it punishes the
    /// client the protection exists for. After the window, a replay is treated as RFC 9700
    /// §4.14.2 says — the token leaked, and every token descended from the same consent is
    /// revoked.
    /// </para>
    /// <para>
    /// Why 30 seconds and not 5: the clock starts when the request reaches the token service,
    /// not when it left the client, and a server can sit on a request for seconds first —
    /// worst right after a deploy, which is exactly when clients retry. Measured in
    /// <c>OAuthFlowTests</c>: eight simultaneous requests on a cold host reached the service
    /// spread over 7 s, and with a 5 s grace the late ones revoked the grant the first one had
    /// just been given. Thirty is also the default rotation grace of at least one large
    /// identity provider, where the old token even keeps WORKING during it; here it only
    /// stops the revocation.
    /// </para>
    /// <para>
    /// The cost of the window: if an attacker refreshes with a stolen token first, and the
    /// real client happens to refresh within these seconds after, the real client is refused
    /// and the attacker's chain is not cut by that replay (it still ends at the absolute
    /// deadline, at the next replay outside the window, or at a revocation). Zero means every
    /// replay revokes the grant, except one that arrived before the winning rotation had even
    /// been stamped — that request cannot have been a replay of a token it saw spent.
    /// </para>
    /// </summary>
    public TimeSpan RotationGrace { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a dead grant's tokens are kept before housekeeping deletes them (OP2-329).
    /// <para>
    /// A rotated token is what reuse detection recognises: presented again, it revokes its
    /// family. Delete it while that family still has a usable member and a replay would find
    /// nothing, be refused as merely unknown, and the stolen copy's successor would live on.
    /// So tokens are deleted a whole family at a time, and only once no member of it has been
    /// usable for this long — by then a replay has nothing left to revoke, and refusing it as
    /// unknown is the same answer. The margin also covers a rotation still in flight while
    /// the purge runs: the token it just spent was revoked moments ago, which keeps the family.
    /// </para>
    /// </summary>
    public TimeSpan SpentTokenRetention { get; set; } = TimeSpan.FromDays(1);

    /// <summary>
    /// How long a client that was registered and then NEVER used — no consent, no redemption,
    /// no refresh — is kept, counted from registration (OP2-329). Abandoned and abusive
    /// registrations both look like this, and nothing anywhere holds a grant through them.
    /// <para>
    /// Both client rules also require that no token or authorization code row still refers to
    /// the client, so a grant that is alive always keeps its client, however long ago it was used.
    /// </para>
    /// </summary>
    public TimeSpan UnusedClientLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// How long a client that WAS used is kept after its last use, once nothing refers to it
    /// any more (OP2-329). Long, because the app behind it — claude.ai, Claude Desktop,
    /// Claude Code — cached its client_id, and when its person comes back and reconnects it
    /// sends that id to /oauth/authorize. Deleted, that is an "Unknown client" page in their
    /// browser, and not every client is known to re-register on seeing one.
    /// </summary>
    public TimeSpan UsedClientIdleLifetime { get; set; } = TimeSpan.FromDays(365);

    /// <summary>Why these options cannot be used, or null when they can.</summary>
    public string? Problem() =>
        RefreshAbsoluteLifetime <= TimeSpan.Zero ? "OutPost2:OAuth:RefreshAbsoluteLifetime must be positive."
        : RefreshIdleLifetime <= TimeSpan.Zero ? "OutPost2:OAuth:RefreshIdleLifetime must be positive."
        : RotationGrace < TimeSpan.Zero ? "OutPost2:OAuth:RotationGrace cannot be negative."
        : RotationGrace > TimeSpan.FromMinutes(1) ? "OutPost2:OAuth:RotationGrace above a minute stops reuse detection meaning much."
        : SpentTokenRetention < TimeSpan.Zero ? "OutPost2:OAuth:SpentTokenRetention cannot be negative."
        : UnusedClientLifetime <= TimeSpan.Zero ? "OutPost2:OAuth:UnusedClientLifetime must be positive."
        : UsedClientIdleLifetime <= TimeSpan.Zero ? "OutPost2:OAuth:UsedClientIdleLifetime must be positive."
        : UsedClientIdleLifetime < UnusedClientLifetime
            ? "OutPost2:OAuth:UsedClientIdleLifetime cannot be shorter than UnusedClientLifetime: a client someone used would go before one nobody did."
        : null;
}
