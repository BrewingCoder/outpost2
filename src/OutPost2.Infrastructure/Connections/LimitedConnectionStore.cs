using OutPost2.Core.Auth;
using OutPost2.Core.Connections;

namespace OutPost2.Infrastructure.Connections;

/// <summary>
/// Thrown when something asks the store to act on a connection the current caller's limit
/// does not include. Only reachable by a bug — every connection a limited caller holds came
/// out of this store already filtered — so it is loud rather than a quiet null.
/// </summary>
public sealed class ConnectionOutOfLimitException()
    : InvalidOperationException(LimitedConnections.NotAvailable);

/// <summary>
/// Enforces a Claude app's connection limit for everything that reaches a connection
/// through the store (OP2-323).
/// <para>
/// The consent page let a user limit an app to some connections, stored the choice, showed
/// it on Connected Apps — and nothing read it. Every tool asked this store for the user's
/// connections and got all of them. Fixing that at ~35 call sites would leave the next tool
/// to get it wrong, so it is fixed here instead: the one place every tool, and every
/// provider service behind a tool, already goes through.
/// </para>
/// <para>
/// <b>When it filters.</b> Always registered; the decision is made per call from
/// <see cref="IConnectionLimitSource.Current"/>, not once when the store is built, so it
/// cannot be wrong about a request just because something resolved the store early.
/// Anything without an MCP token behind it — a cookie-signed page, the job runner, ticket
/// redemption, a background service — gets <see cref="ConnectionLimit.All"/> and sees what
/// it always saw. Jobs and download tickets are safe under that because they record one
/// connection id when minted, and minting happens inside a tool call that was already
/// filtered.
/// </para>
/// <para>
/// <b>What it does under a limit.</b>
/// </para>
/// <list type="bullet">
/// <item>Reads that hand connections out — list, get, find by label — return only allowed
/// ones. A label is resolved first and the <i>id</i> checked after, so renaming another
/// connection to an allowed name grants nothing.</item>
/// <item>Per-connection operations — credentials, touch, state, expiry, identity — refuse a
/// connection outside the limit by throwing.</item>
/// <item>Administrative writes — create, park, approve, rename, delete, defaults, capability
/// switches — refuse outright. They belong to the cookie-signed settings pages, and
/// several of them (a default, a rename) change what OTHER connections mean.</item>
/// </list>
/// </summary>
public sealed class LimitedConnectionStore(IConnectionStore inner, IConnectionLimitSource limits)
    : IConnectionStore, IDisposable
{
    public void Dispose() => (inner as IDisposable)?.Dispose();

    private void Require(Guid connectionId)
    {
        if (!limits.Current.Allows(connectionId)) throw new ConnectionOutOfLimitException();
    }

    private void Administrative()
    {
        if (limits.Current.IsLimited) throw new ConnectionOutOfLimitException();
    }

    // ── reads that hand connections out: filtered ────────────────────────────

    public async Task<IReadOnlyList<Connection>> ListAsync(Guid userId, CancellationToken ct = default)
    {
        var limit = limits.Current;
        var all = await inner.ListAsync(userId, ct);
        return limit.IsLimited ? new LimitedConnections(all.Where(c => limit.Allows(c.Id))) : all;
    }

    public async Task<Connection?> GetAsync(Guid userId, Guid connectionId, CancellationToken ct = default)
    {
        // Not even asked for: an id outside the limit is answered without a query, so
        // there is no timing difference between one that exists and one that does not.
        if (!limits.Current.Allows(connectionId)) return null;
        return await inner.GetAsync(userId, connectionId, ct);
    }

    public async Task<Connection?> FindByLabelAsync(Guid userId, string label, CancellationToken ct = default)
    {
        var limit = limits.Current;
        var c = await inner.FindByLabelAsync(userId, label, ct);
        return c is not null && limit.Allows(c.Id) ? c : null;
    }

    // ── per-connection operations: only on an allowed connection ─────────────

    public Task<string?> GetCredentialAsync(Connection connection, CancellationToken ct = default)
    {
        Require(connection.Id);
        return inner.GetCredentialAsync(connection, ct);
    }

    public Task SetCredentialAsync(Connection connection, string credential, CancellationToken ct = default)
    {
        Require(connection.Id);
        return inner.SetCredentialAsync(connection, credential, ct);
    }

    public Task SetStateAsync(Guid userId, Guid connectionId, ConnectionState state, CancellationToken ct = default)
    {
        Require(connectionId);
        return inner.SetStateAsync(userId, connectionId, state, ct);
    }

    public Task SetAccountIdentityAsync(
        Connection connection, string? accountIdentifier, bool isPersonal, CancellationToken ct = default)
    {
        Require(connection.Id);
        return inner.SetAccountIdentityAsync(connection, accountIdentifier, isPersonal, ct);
    }

    public Task SetCredentialExpiryAsync(Connection connection, DateTimeOffset? expiresAt, CancellationToken ct = default)
    {
        Require(connection.Id);
        return inner.SetCredentialExpiryAsync(connection, expiresAt, ct);
    }

    public Task TouchAsync(Guid connectionId, CancellationToken ct = default)
    {
        Require(connectionId);
        return inner.TouchAsync(connectionId, ct);
    }

    // ── administrative: never under a limit ──────────────────────────────────

    public Task<Connection> UpsertAsync(
        Guid userId, ProviderKind provider, string instance, string? homeAccountId,
        string label, AuthKind authKind, string credential,
        IEnumerable<Capability> capabilities, CancellationToken ct = default)
    {
        Administrative();
        return inner.UpsertAsync(userId, provider, instance, homeAccountId, label, authKind, credential, capabilities, ct);
    }

    public Task<Connection> ParkForAdminApprovalAsync(
        Guid userId, ProviderKind provider, string instance, string label,
        IEnumerable<Capability> capabilities, Func<Guid, string> adminConsentUrl,
        CancellationToken ct = default)
    {
        Administrative();
        return inner.ParkForAdminApprovalAsync(userId, provider, instance, label, capabilities, adminConsentUrl, ct);
    }

    public Task<Connection?> MarkAdminConsentGrantedAsync(Guid connectionId, CancellationToken ct = default)
    {
        Administrative();
        return inner.MarkAdminConsentGrantedAsync(connectionId, ct);
    }

    public Task SetDefaultAsync(Guid userId, Guid connectionId, CancellationToken ct = default)
    {
        Administrative();
        return inner.SetDefaultAsync(userId, connectionId, ct);
    }

    public Task ClearDefaultAsync(Guid userId, ProviderKind provider, CancellationToken ct = default)
    {
        Administrative();
        return inner.ClearDefaultAsync(userId, provider, ct);
    }

    public Task SetCapabilityEnabledAsync(
        Guid userId, Guid connectionId, string capability, bool enabled, CancellationToken ct = default)
    {
        Administrative();
        return inner.SetCapabilityEnabledAsync(userId, connectionId, capability, enabled, ct);
    }

    public Task RenameAsync(Guid userId, Guid connectionId, string label, CancellationToken ct = default)
    {
        Administrative();
        return inner.RenameAsync(userId, connectionId, label, ct);
    }

    public Task DeleteAsync(Guid userId, Guid connectionId, CancellationToken ct = default)
    {
        Administrative();
        return inner.DeleteAsync(userId, connectionId, ct);
    }
}
