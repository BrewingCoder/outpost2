using OutPost2.Infrastructure.Security;

namespace OutPost2.Web.Jobs;

/// <summary>
/// Runs <see cref="LegacyCredentialUpgrader"/> shortly after startup, re-sealing every
/// credential and key ring element written before OP2-331 so it is bound to where it lives.
/// <para>
/// One pass is normally all it takes, after which this service stops. If the pass cannot
/// finish — Vault sealed, the database unreachable, a row that would not open — it tries
/// again hourly until one pass comes back clean, because an unbound blob left behind is
/// exactly the thing that stays movable.
/// </para>
/// <para>
/// Not part of housekeeping: that runs forever on a timer, and this is a migration with an
/// end. Keeping it separate means it can be deleted outright once every deployment has
/// logged a clean pass and <c>AcceptLegacyUnbound</c> has been switched off.
/// </para>
/// </summary>
public sealed class CredentialUpgradeService(IServiceScopeFactory scopes, ILogger<CredentialUpgradeService> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let startup, and the key ring's own first load, finish before competing with it.
        await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var result = await scope.ServiceProvider
                    .GetRequiredService<LegacyCredentialUpgrader>().UpgradeAsync(stoppingToken);

                if (result.Upgraded > 0 || !result.Complete)
                    log.LogInformation(
                        "Credential upgrade (OP2-331): re-sealed {Connections} connection credential(s) and " +
                        "{KeyRing} key ring element(s) as v2; {Skipped} changed underneath us, {Failed} could not be opened.",
                        result.ConnectionsUpgraded, result.KeyRingElementsUpgraded, result.Skipped, result.Failed);

                if (result.Complete)
                {
                    log.LogInformation("Credential upgrade (OP2-331): no legacy unbound envelopes remain.");
                    return;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "Credential upgrade pass failed; retrying in an hour."); }

            await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
        }
    }
}
