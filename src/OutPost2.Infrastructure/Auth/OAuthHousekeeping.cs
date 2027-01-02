using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OutPost2.Infrastructure.Data;

namespace OutPost2.Infrastructure.Auth;

/// <summary>What one OAuth purge removed.</summary>
public sealed record OAuthPurge(int Codes, int Tokens, int Clients)
{
    public int Total => Codes + Tokens + Clients;
}

public interface IOAuthHousekeeping
{
    /// <summary>Deletes dead tokens, spent codes and abandoned clients, as of <paramref name="now"/>.</summary>
    Task<OAuthPurge> PurgeAsync(DateTimeOffset now, CancellationToken ct = default);
}

/// <summary>
/// Clears out the OAuth tables, which nothing cleaned before (OP2-329): measured on the live
/// deployment, 845 token rows of which 841 were revoked, and every registered client ever.
/// <para>
/// The constraint is reuse detection (OP2-324, OP2-325). A rotated refresh token is kept so
/// that, presented again, it can be recognised and its whole family revoked. So:
/// </para>
/// <list type="bullet">
///   <item><b>Tokens</b> go a family at a time, and only when no member of the family is still
///   usable — access or refresh — or was revoked within <see cref="OAuthOptions.SpentTokenRetention"/>.
///   A family with a live member keeps every rotated ancestor, because those are exactly what
///   a thief would replay.</item>
///   <item><b>Authorization codes</b> go an hour after expiry, as before — except a spent code
///   whose family is still kept, which stays with it: replaying a code revokes its family too.</item>
///   <item><b>Clients</b> go when nothing refers to them — no token row, no code row — and either
///   they were never used and were registered more than <see cref="OAuthOptions.UnusedClientLifetime"/>
///   ago, or they were used but not for <see cref="OAuthOptions.UsedClientIdleLifetime"/>. The
///   second is long on purpose: an app that used a client has cached its id and will bring it
///   back. There are no foreign keys between these tables, so it is this rule, not a
///   constraint, that prevents orphans; codes and tokens are purged first so a client freed by
///   this pass goes in the same pass.</item>
/// </list>
/// </summary>
public sealed class OAuthHousekeeping(OutPostDbContext db, IOptions<OAuthOptions>? options = null) : IOAuthHousekeeping
{
    /// <summary>How long after expiry an authorization code that started no live family is kept.</summary>
    private static readonly TimeSpan CodeRetention = TimeSpan.FromHours(1);

    private readonly OAuthOptions _o = options?.Value ?? new OAuthOptions();

    public async Task<OAuthPurge> PurgeAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var cutoff = now - _o.SpentTokenRetention;

        // Every family that must be kept whole. Usable or only just dead: a token not revoked
        // whose access or refresh half outlives the cutoff (neither can outlive the family's
        // absolute deadline, so that needs no test of its own), or one revoked after it. The
        // second half is also what makes a rotation in flight safe — its spent token was
        // revoked a moment ago, and before that it was usable, so whichever the purge's
        // snapshot sees, the family is kept.
        var kept = db.OAuthTokens
            .Where(t => (t.RevokedAt == null && (t.RefreshExpiresAt > cutoff || t.ExpiresAt > cutoff))
                        || t.RevokedAt > cutoff)
            .Select(t => t.FamilyId);

        var codeCutoff = now - CodeRetention;
        var codes = await db.OAuthAuthCodes
            .Where(c => c.ExpiresAt < codeCutoff
                        && (c.FamilyId == null || !kept.Contains(c.FamilyId.Value)))
            .ExecuteDeleteAsync(ct);

        var tokens = await db.OAuthTokens
            .Where(t => !kept.Contains(t.FamilyId))
            .ExecuteDeleteAsync(ct);

        var unusedBefore = now - _o.UnusedClientLifetime;
        var usedBefore = now - _o.UsedClientIdleLifetime;
        var clients = await db.OAuthClients
            .Where(c => (c.LastUsedAt == null ? c.CreatedAt < unusedBefore : c.LastUsedAt < usedBefore)
                        && !db.OAuthTokens.Any(t => t.ClientId == c.ClientId)
                        && !db.OAuthAuthCodes.Any(a => a.ClientId == c.ClientId))
            .ExecuteDeleteAsync(ct);

        return new OAuthPurge(codes, tokens, clients);
    }
}
