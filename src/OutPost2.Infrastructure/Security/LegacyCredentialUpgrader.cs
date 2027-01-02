using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OutPost2.Infrastructure.Data;

namespace OutPost2.Infrastructure.Security;

/// <summary>What one upgrade pass did. Counts only — never an identifier of a secret.</summary>
public sealed record CredentialUpgradeResult(
    int ConnectionsUpgraded, int KeyRingElementsUpgraded, int Skipped, int Failed)
{
    public int Upgraded => ConnectionsUpgraded + KeyRingElementsUpgraded;

    /// <summary>Nothing was left unupgraded: no failures and nothing raced away from us.</summary>
    public bool Complete => Failed == 0 && Skipped == 0;
}

/// <summary>
/// Re-seals every legacy (v1, unbound) envelope as v2, bound to where it lives (OP2-331).
/// <para>
/// "Rewritten on the next save" is not enough: a connection whose token never refreshes —
/// a YouTrack or GitHub PAT, say — would keep its unbound blob, and stay movable, forever.
/// So the whole table is walked once at startup and every v1 blob is re-sealed in place.
/// The key ring gets the same treatment, because its elements are the most valuable thing
/// in the database to move.
/// </para>
/// <para>
/// Each write is a compare-and-swap on the exact blob that was read. A token refresh that
/// lands between our read and our write has already produced a v2 blob; ours affects no
/// row and is counted as skipped, rather than overwriting a newer credential with an
/// older one. The same is what makes two replicas running this at once harmless.
/// </para>
/// </summary>
public sealed class LegacyCredentialUpgrader(
    OutPostDbContext db, ICredentialProtector protector, ILogger<LegacyCredentialUpgrader> log)
{
    public async Task<CredentialUpgradeResult> UpgradeAsync(CancellationToken ct = default)
    {
        var (connections, connSkipped, connFailed) = await UpgradeConnectionsAsync(ct);
        var (ring, ringSkipped, ringFailed) = await UpgradeKeyRingAsync(ct);
        return new CredentialUpgradeResult(connections, ring, connSkipped + ringSkipped, connFailed + ringFailed);
    }

    private async Task<(int Upgraded, int Skipped, int Failed)> UpgradeConnectionsAsync(CancellationToken ct)
    {
        // Projected, untracked: a per-user handful of rows, and nothing here should ever be
        // saved through the change tracker by accident.
        var rows = await db.Connections.AsNoTracking()
            .Where(c => c.SealedCredential != "")
            .Select(c => new { c.Id, c.UserId, c.SealedCredential })
            .ToListAsync(ct);

        int upgraded = 0, skipped = 0, failed = 0;

        foreach (var row in rows)
        {
            try
            {
                var stored = ProtectedCredential.FromJson(row.SealedCredential);
                if (!stored.IsLegacyUnbound) continue;

                var context = SealContext.ConnectionCredential(row.UserId, row.Id);
                var plaintext = await protector.UnprotectAsync(stored, context, ct);
                var resealed = (await protector.ProtectAsync(plaintext, context, ct)).ToJson();

                var old = row.SealedCredential;
                var written = await db.Connections
                    .Where(c => c.Id == row.Id && c.SealedCredential == old)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.SealedCredential, resealed), ct);

                if (written == 1) upgraded++; else skipped++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // One unreadable row must not stop the rest being upgraded. The id is not a
                // secret and is what an operator needs to find it; the exception type is
                // logged without its message, which for a crypto failure names nothing useful.
                failed++;
                log.LogWarning("Could not upgrade the sealed credential of connection {ConnectionId}: {Error}",
                    row.Id, ex.GetType().Name);
            }
        }

        return (upgraded, skipped, failed);
    }

    private async Task<(int Upgraded, int Skipped, int Failed)> UpgradeKeyRingAsync(CancellationToken ct)
    {
        var rows = await db.DataProtectionKeys.AsNoTracking()
            .Select(k => new { k.Id, k.Xml })
            .ToListAsync(ct);

        int upgraded = 0, skipped = 0, failed = 0;

        foreach (var row in rows)
        {
            if (string.IsNullOrEmpty(row.Xml)) continue;

            try
            {
                // PreserveWhitespace and DisableFormatting: everything outside the sealed
                // element must come back exactly as the framework wrote it.
                var doc = XElement.Parse(row.Xml, LoadOptions.PreserveWhitespace);
                var changed = 0;

                foreach (var sealedElement in doc.Descendants("vaultSealedKey"))
                {
                    var stored = ProtectedCredential.FromJson(sealedElement.Value);
                    if (!stored.IsLegacyUnbound) continue;

                    var plaintext = await protector.UnprotectAsync(stored, SealContext.DataProtectionKeyRing, ct);
                    sealedElement.Value =
                        (await protector.ProtectAsync(plaintext, SealContext.DataProtectionKeyRing, ct)).ToJson();
                    changed++;
                }

                if (changed == 0) continue;

                var old = row.Xml;
                var resealed = doc.ToString(SaveOptions.DisableFormatting);
                var written = await db.DataProtectionKeys
                    .Where(k => k.Id == row.Id && k.Xml == old)
                    .ExecuteUpdateAsync(s => s.SetProperty(k => k.Xml, resealed), ct);

                if (written == 1) upgraded += changed; else skipped += changed;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                failed++;
                log.LogWarning("Could not upgrade data protection key row {KeyRowId}: {Error}",
                    row.Id, ex.GetType().Name);
            }
        }

        return (upgraded, skipped, failed);
    }
}
