using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OutPost2.Core.Auth;
using OutPost2.Infrastructure.Data;

namespace OutPost2.Infrastructure.Auth;

public interface IOAuthService
{
    Task<OAuthClient> RegisterClientAsync(string clientName, IEnumerable<string> redirectUris, CancellationToken ct = default);
    Task<OAuthClient?> FindClientAsync(string clientId, CancellationToken ct = default);

    /// <param name="limit">
    /// Which connections the grant reaches. Always explicit: the consent page has to have
    /// asked, and <see cref="ConnectionLimit.All"/> is an answer, not a default.
    /// </param>
    Task<string> IssueAuthCodeAsync(
        string clientId, Guid userId, string redirectUri, string codeChallenge,
        ConnectionLimit limit, CancellationToken ct = default);

    Task<TokenGrant?> RedeemCodeAsync(
        string code, string clientId, string redirectUri, string codeVerifier, CancellationToken ct = default);

    Task<TokenGrant?> RefreshAsync(string refreshToken, string clientId, CancellationToken ct = default);

    /// <summary>Validates a bearer token. Returns null if unknown, expired or revoked.</summary>
    Task<OAuthToken?> ValidateAsync(string accessToken, CancellationToken ct = default);

    Task<IReadOnlyList<OAuthToken>> ListTokensAsync(Guid userId, CancellationToken ct = default);
    Task RevokeAsync(Guid userId, string tokenHash, CancellationToken ct = default);
}

public sealed record TokenGrant(string AccessToken, string RefreshToken, int ExpiresInSeconds);

/// <summary>
/// Issues, rotates and consumes the grants MCP clients hold.
/// <para>
/// Spending anything single-use — an authorization code, a refresh token — is one
/// conditional UPDATE whose affected-row count decides who won (OP2-325). Reading the row,
/// checking it, and then writing it back let twelve concurrent refreshes of one token all
/// pass the check before any of them wrote, and each walked away with a live pair. The
/// claim and the token it pays for are written in one transaction, so a failure between
/// the two cannot spend a token without issuing its successor.
/// </para>
/// </summary>
public sealed class OAuthService(
    OutPostDbContext db, IOptions<OAuthOptions>? options = null, ILogger<OAuthService>? log = null) : IOAuthService
{
    /// <summary>
    /// Short. The refresh token carries longevity, so a leaked access token is useful for
    /// an hour rather than indefinitely.
    /// </summary>
    private static readonly TimeSpan AccessLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);

    private readonly OAuthOptions _lifetimes = options?.Value ?? new OAuthOptions();
    private readonly ILogger _log = (ILogger?)log ?? NullLogger.Instance;

    public async Task<OAuthClient> RegisterClientAsync(
        string clientName, IEnumerable<string> redirectUris, CancellationToken ct = default)
    {
        var client = new OAuthClient
        {
            ClientId = "op2_" + Base64Url(RandomNumberGenerator.GetBytes(24)),
            ClientName = string.IsNullOrWhiteSpace(clientName) ? "Unnamed MCP client" : clientName.Trim(),
            RedirectUris = string.Join('\n', redirectUris),
        };

        db.OAuthClients.Add(client);
        await db.SaveChangesAsync(ct);
        return client;
    }

    public Task<OAuthClient?> FindClientAsync(string clientId, CancellationToken ct = default) =>
        db.OAuthClients.FirstOrDefaultAsync(c => c.ClientId == clientId, ct);

    public async Task<string> IssueAuthCodeAsync(
        string clientId, Guid userId, string redirectUri, string codeChallenge,
        ConnectionLimit limit, CancellationToken ct = default)
    {
        var code = Base64Url(RandomNumberGenerator.GetBytes(32));

        db.OAuthAuthCodes.Add(new OAuthAuthCode
        {
            Code = code,
            ClientId = clientId,
            UserId = userId,
            RedirectUri = redirectUri,
            CodeChallenge = codeChallenge,
            ConnectionScope = limit.ToStored(),
            ExpiresAt = DateTimeOffset.UtcNow.Add(CodeLifetime),
        });

        await db.SaveChangesAsync(ct);
        await TouchClientAsync(clientId);
        return code;
    }

    public async Task<TokenGrant?> RedeemCodeAsync(
        string code, string clientId, string redirectUri, string codeVerifier, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;

        // Untracked, and only a pre-check: whether THIS request gets the code is decided by
        // the conditional update below, never by what this read happened to see.
        var record = await db.OAuthAuthCodes.AsNoTracking().FirstOrDefaultAsync(c => c.Code == code, ct);
        if (record is null) return null;

        // Every one of these must hold. Each guards a distinct attack: a stolen code used by
        // another client, an open-redirect swap, and interception without the verifier. They
        // come BEFORE the replay check on purpose — revoking a grant because a spent code was
        // shown again is only safe when whoever showed it also holds the verifier. Otherwise
        // anyone who saw a used code in a log could sign its owner out.
        if (record.ClientId != clientId) return null;
        if (record.RedirectUri != redirectUri) return null;
        if (!VerifyPkce(codeVerifier, record.CodeChallenge)) return null;

        if (record.ConsumedAt is { } spent)
        {
            await OnReplayAsync("authorization code", record.FamilyId, spent, now, record.UserId, clientId);
            return null;
        }

        if (now >= record.ExpiresAt) return null;

        var family = Guid.CreateVersion7();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var claimed = await db.OAuthAuthCodes
            .Where(c => c.Code == code && c.ConsumedAt == null && c.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.ConsumedAt, now)
                .SetProperty(c => c.FamilyId, family), ct);

        if (claimed == 0)
        {
            // Another redemption of the same code got there first. This one read the code
            // unspent a moment ago, so it is a race rather than a replay, and the winner's
            // grant is left alone.
            _log.LogInformation(
                "An authorization code for user {User}, client {Client} lost a race to a concurrent redemption and was refused.",
                record.UserId, clientId);
            return null;
        }

        var grant = IssueToken(
            record.UserId, clientId, record.ConnectionScope,
            family, now + _lifetimes.RefreshAbsoluteLifetime, now);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await TouchClientAsync(clientId);
        return grant;
    }

    public async Task<TokenGrant?> RefreshAsync(string refreshToken, string clientId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(refreshToken)) return null;

        var hash = Hash(refreshToken);
        var now = DateTimeOffset.UtcNow;

        var family = await db.OAuthTokens.AsNoTracking()
            .Where(t => t.RefreshTokenHash == hash && t.ClientId == clientId)
            .Select(t => (Guid?)t.FamilyId)
            .FirstOrDefaultAsync(ct);
        if (family is null) return null;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockFamilyAsync(family.Value, ct);

        // Rotate: the old pair dies with the refresh. A refresh token that keeps working
        // after use cannot be distinguished from a stolen one being replayed. Claimed in one
        // statement, so of N requests carrying the same token exactly one changes the row;
        // the rest wait (on the family lock, and failing that on the row lock), then find
        // RevokedAt set and change nothing. The conditional update alone is what guarantees
        // one winner; the family lock is there for revocation, not for this.
        var claimed = await db.OAuthTokens
            .Where(t => t.RefreshTokenHash == hash && t.ClientId == clientId
                        && t.RevokedAt == null
                        && t.RefreshExpiresAt > now
                        && t.FamilyExpiresAt > now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.RevokedAt, now)
                .SetProperty(t => t.RotatedAt, now), ct);

        if (claimed == 0)
        {
            await tx.RollbackAsync(ct);

            // Why it was refused decides what else happens. Unknown, expired, or turned off
            // by the user: nothing. Spent on an earlier rotation: somebody is presenting a
            // token that has already been exchanged.
            var spent = await db.OAuthTokens.AsNoTracking()
                .FirstOrDefaultAsync(t => t.RefreshTokenHash == hash && t.ClientId == clientId, ct);

            if (spent?.RotatedAt is { } rotatedAt)
                await OnReplayAsync("refresh token", spent.FamilyId, rotatedAt, now, spent.UserId, clientId);

            return null;
        }

        var existing = await db.OAuthTokens.AsNoTracking()
            .FirstAsync(t => t.RefreshTokenHash == hash && t.ClientId == clientId, ct);

        // Same family, same absolute deadline: rotation renews the idle limit and nothing else.
        var grant = IssueToken(
            existing.UserId, clientId, existing.ConnectionScope,
            existing.FamilyId, existing.FamilyExpiresAt, now, existing.Label);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await TouchClientAsync(clientId);
        return grant;
    }

    /// <summary>
    /// Records that <paramref name="clientId"/> was just used, which is what keeps housekeeping
    /// from deleting it as abandoned (OP2-329).
    /// <para>
    /// After the commit, outside the transaction, not cancellable, and never thrown: it is
    /// bookkeeping. By the time it runs a refresh token has been spent, and a failure here
    /// surfacing as a failed request would leave the client holding only the spent one — whose
    /// retry, once the rotation grace is past, revokes the grant it was just given.
    /// </para>
    /// </summary>
    private async Task TouchClientAsync(string clientId)
    {
        try
        {
            await db.OAuthClients.Where(c => c.ClientId == clientId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastUsedAt, DateTimeOffset.UtcNow), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not record a use of OAuth client {Client}.", clientId);
        }
    }

    /// <summary>
    /// A spent code or refresh token was presented again. Refused already; this decides
    /// whether the grant it belongs to dies too (OP2-324, OP2-325).
    /// <para>
    /// Inside <see cref="OAuthOptions.RotationGrace"/> of being spent, no: that is a client
    /// racing itself — two refreshes fired together, or a retry sent before the first answer
    /// came back — and the winner's tokens are the client's own. After it, yes: there are two
    /// copies of the token in the world and no telling which is the real client's, so every
    /// token in the family is revoked, the newest included (RFC 9700 §4.14.2, §4.2.4).
    /// </para>
    /// <para>
    /// Measured from when the replaying request ARRIVED, not from when it finished waiting. A
    /// request that blocked on the winner's row lock started before the winner stamped the
    /// rotation, comes out negative here, and is a race whatever the grace is set to.
    /// </para>
    /// <para>
    /// Not cancellable: a revocation is a security action, and an attacker dropping the
    /// connection must not be able to call it off halfway.
    /// </para>
    /// </summary>
    private async Task OnReplayAsync(
        string what, Guid? family, DateTimeOffset spentAt, DateTimeOffset arrivedAt, Guid userId, string clientId)
    {
        var after = arrivedAt - spentAt;

        if (after <= _lifetimes.RotationGrace)
        {
            _log.LogInformation(
                "A spent {What} for user {User}, client {Client} was presented again {Seconds:0.000}s after use, " +
                "inside the rotation grace. Refused; the grant it belongs to is kept.",
                what, userId, clientId, after.TotalSeconds);
            return;
        }

        // A code spent before families existed has none to revoke.
        if (family is not { } id)
        {
            _log.LogWarning(
                "A spent {What} for user {User}, client {Client} was replayed {Seconds:0.0}s after use. " +
                "It predates token families, so there was nothing to revoke.",
                what, userId, clientId, after.TotalSeconds);
            return;
        }

        int revoked;
        await using (var tx = await db.Database.BeginTransactionAsync(CancellationToken.None))
        {
            await LockFamilyAsync(id, CancellationToken.None);
            revoked = await db.OAuthTokens
                .Where(t => t.FamilyId == id && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, arrivedAt), CancellationToken.None);
            await tx.CommitAsync(CancellationToken.None);
        }

        _log.LogWarning(
            "A spent {What} for user {User}, client {Client} was replayed {Seconds:0.0}s after use. " +
            "Treated as leaked: revoked {Count} live token(s) in family {Family}.",
            what, userId, clientId, after.TotalSeconds, revoked, id);
    }

    // Not async, and no CancellationToken: it adds a row to the change tracker and
    // nothing here goes near the network. The caller's SaveChangesAsync is what can be
    // cancelled, and taking a token that is never observed says otherwise.
    private TokenGrant IssueToken(
        Guid userId, string clientId, string connectionScope,
        Guid family, DateTimeOffset familyExpiresAt, DateTimeOffset now, string? label = null)
    {
        var access = Base64Url(RandomNumberGenerator.GetBytes(32));
        var refresh = Base64Url(RandomNumberGenerator.GetBytes(32));

        // Nothing outlives the grant it came from, the access token included.
        var accessExpires = Earliest(now + AccessLifetime, familyExpiresAt);

        db.OAuthTokens.Add(new OAuthToken
        {
            // Hashed, never stored in the clear: a database leak must not yield working
            // credentials to every user's mail.
            TokenHash = Hash(access),
            RefreshTokenHash = Hash(refresh),
            UserId = userId,
            ClientId = clientId,
            ConnectionScope = connectionScope,
            IssuedAt = now,
            ExpiresAt = accessExpires,
            FamilyId = family,
            FamilyExpiresAt = familyExpiresAt,
            RefreshExpiresAt = Earliest(now + _lifetimes.RefreshIdleLifetime, familyExpiresAt),
            Label = label,
        });

        return new TokenGrant(access, refresh, (int)Math.Max(0, (accessExpires - now).TotalSeconds));
    }

    /// <summary>
    /// Serialises rotation and revocation within one family, for the rest of the current
    /// transaction.
    /// <para>
    /// Without it a revocation can miss a token. A rotation in flight has claimed the newest
    /// token and inserted its successor but not committed; a revocation running at that moment
    /// cannot see the uncommitted successor, revokes everything it can see, and the successor
    /// commits afterwards alive — the one token the revocation existed to kill. Holding this
    /// lock, the revocation either runs first (and the rotation's claim then finds its token
    /// revoked and fails) or runs after the rotation committed, when its statement can see the
    /// successor.
    /// </para>
    /// <para>
    /// A rotation takes the lock BEFORE its claim, never after. The other order deadlocks: the
    /// rotation would hold the token's row lock waiting on this, while the revocation held this
    /// waiting on the row.
    /// </para>
    /// </summary>
    private Task LockFamilyAsync(Guid family, CancellationToken ct)
    {
        // Two-key form, so these can never collide with an advisory lock taken for some other
        // purpose. A collision between two families only makes them wait on each other.
        var b = family.ToByteArray();
        var key = BitConverter.ToInt32(b, 0) ^ BitConverter.ToInt32(b, 4)
                  ^ BitConverter.ToInt32(b, 8) ^ BitConverter.ToInt32(b, 12);

        return db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({FamilyLockClass}, {key})", ct);
    }

    /// <summary>The first key of every token-family advisory lock: "OP2F".</summary>
    private const int FamilyLockClass = 0x4F503246;

    private static DateTimeOffset Earliest(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    public async Task<OAuthToken?> ValidateAsync(string accessToken, CancellationToken ct = default)
    {
        var hash = Hash(accessToken);

        // AsNoTracking is load-bearing, not an optimisation. RevokeAsync writes via
        // ExecuteUpdateAsync, which bypasses the change tracker — so a tracked read would
        // hand back a cached entity with RevokedAt still null and a revoked token would
        // keep working. Revocation must be observed on the very next call.
        var token = await db.OAuthTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TokenHash == hash, ct);

        if (token is null || !token.IsUsable(DateTimeOffset.UtcNow)) return null;

        // Set-based for the same reason, and because this runs on every MCP request.
        await db.OAuthTokens.Where(t => t.TokenHash == hash)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.LastUsedAt, DateTimeOffset.UtcNow), ct);

        return token;
    }

    public async Task<IReadOnlyList<OAuthToken>> ListTokensAsync(Guid userId, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;

        // A grant past its refresh deadline can never be used again, so it is not "connected"
        // any more and is not shown as such (OP2-324).
        return await db.OAuthTokens
            .Where(t => t.UserId == userId && t.RevokedAt == null
                        && (t.RefreshExpiresAt > now || t.ExpiresAt > now))
            .OrderByDescending(t => t.IssuedAt)
            .ToListAsync(ct);
    }

    public async Task RevokeAsync(Guid userId, string tokenHash, CancellationToken ct = default)
    {
        // Scoped by userId: revoking is a privileged act and must not be possible against
        // another user's token even with its hash.
        await db.OAuthTokens
            .Where(t => t.UserId == userId && t.TokenHash == tokenHash)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTimeOffset.UtcNow), ct);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string HashPublic(string value) => Hash(value);

    private static bool VerifyPkce(string verifier, string challenge)
    {
        if (string.IsNullOrEmpty(verifier) || string.IsNullOrEmpty(challenge)) return false;

        var computed = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        // Fixed-time comparison: a timing oracle on the challenge would let an attacker
        // recover it byte by byte.
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(challenge));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
