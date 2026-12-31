using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OutPost2.Infrastructure.Auth;
using OutPost2.Infrastructure.Data;

namespace OutPost2.Web.Auth;

/// <summary>
/// The GitHub allowlist, parsed once at startup and shared by everything that asks.
/// <para>
/// Configuration only (<c>OutPost2:GitHub:AllowedUserIds</c>, an environment variable in
/// every deployment), so a change takes a restart. The set is held in memory, which makes
/// asking it free, and the first request after the restart already sees the new one.
/// </para>
/// </summary>
public sealed class GitHubAllowlist(IReadOnlySet<long> ids)
{
    public bool Allows(long gitHubUserId) => ids.Contains(gitHubUserId);
}

/// <summary>
/// Whether a product user is still on the allowlist (OP2-326).
/// <para>
/// Sign-in was the only place the allowlist was asked, so taking someone off it did nothing
/// to what they already held: the session cookie slides for seven days at a time for as long
/// as it is used, and a Claude app's refresh token renews itself indefinitely. Every
/// credential that acts as a user is now checked against the list as it is NOW, on every
/// use — the cookie, the MCP bearer, the token endpoint, the consent post and a preview link.
/// </para>
/// <para>
/// Cost: the only thing cached is which GitHub account a product user is, and that never
/// changes (<c>User.GitHubUserId</c> is init-only). So a cache hit is exact, never stale,
/// and the per-request price is a dictionary lookup; a miss is one indexed primary-key read.
/// The decision itself is never cached, which is why a change applies on the first request
/// after the process reads the new list rather than after some expiry.
/// </para>
/// <para>
/// Refusing does NOT revoke anything in the database. The gate sits on every path that
/// accepts one of these credentials, so revoking would add no protection while removed —
/// and it would turn a configuration slip into permanent damage. The deployments default
/// the list to empty when its variable is missing; with revocation, one deploy like that
/// would destroy every user's Claude app grants on their first request, where without it,
/// fixing the variable and restarting puts everything back. Re-adding a person on purpose
/// likewise gives them their apps back without re-consenting each one.
/// </para>
/// </summary>
public sealed class UserAccess(
    GitHubAllowlist allowlist, IMemoryCache cache, OutPostDbContext db, ILogger<UserAccess> log)
{
    private const string CacheTag = "op2:github-id-of";

    public async Task<bool> AllowsAsync(Guid userId, CancellationToken ct = default)
    {
        var gitHubId = await GitHubIdAsync(userId, ct);
        if (gitHubId is { } id && allowlist.Allows(id)) return true;

        log.LogWarning(
            "Refused user {UserId} (GitHub id {GitHubId}): not on the allowlist.",
            userId, gitHubId?.ToString() ?? "none — no such user");
        return false;
    }

    /// <summary>
    /// Whether a token-endpoint request is for a grant whose owner is no longer allowed.
    /// <para>
    /// Asked before the grant is redeemed rather than after, so a refusal consumes nothing
    /// and rotates nothing: the refresh token and the code are left exactly as they were.
    /// An unknown token or code is not refused here — the token service refuses it itself,
    /// with the same <c>invalid_grant</c>.
    /// </para>
    /// </summary>
    public async Task<bool> RefusesGrantAsync(IFormCollection form, CancellationToken ct = default)
    {
        var owner = form["grant_type"].ToString() switch
        {
            "refresh_token" => await RefreshTokenOwnerAsync(
                form["refresh_token"].ToString(), form["client_id"].ToString(), ct),
            "authorization_code" => await AuthCodeOwnerAsync(form["code"].ToString(), ct),
            _ => null,
        };

        return owner is { } userId && !await AllowsAsync(userId, ct);
    }

    private async Task<long?> GitHubIdAsync(Guid userId, CancellationToken ct)
    {
        var key = (CacheTag, userId);
        if (cache.TryGetValue(key, out long cached)) return cached;

        var found = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => (long?)u.GitHubUserId)
            .FirstOrDefaultAsync(ct);

        // Only a hit is kept. A user that does not exist is refused on every request, and
        // re-reading costs one indexed lookup for a case that should never happen.
        if (found is { } id)
            cache.Set(key, id, new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromHours(1) });

        return found;
    }

    private async Task<Guid?> RefreshTokenOwnerAsync(string refreshToken, string clientId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(refreshToken)) return null;

        // The token service's own hash, so the two cannot disagree about which row this is.
        var hash = OAuthService.HashPublic(refreshToken);
        return await db.OAuthTokens.AsNoTracking()
            .Where(t => t.RefreshTokenHash == hash && t.ClientId == clientId)
            .Select(t => (Guid?)t.UserId)
            .FirstOrDefaultAsync(ct);
    }

    private async Task<Guid?> AuthCodeOwnerAsync(string code, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(code)) return null;

        return await db.OAuthAuthCodes.AsNoTracking()
            .Where(c => c.Code == code)
            .Select(c => (Guid?)c.UserId)
            .FirstOrDefaultAsync(ct);
    }
}
