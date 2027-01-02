using System.Security.Cryptography;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OutPost2.Core.Connections;
using OutPost2.Core.Users;
using OutPost2.Infrastructure.Connections;
using OutPost2.Infrastructure.Data;
using OutPost2.Infrastructure.Security;

namespace OutPost2.Tests.Security;

/// <summary>
/// OP2-331. A sealed credential must open only where it was sealed.
/// <para>
/// Every credential already had its own data key, and GCM already made each blob
/// tamper-evident — but nothing bound a blob to its ROW. Anyone able to write the
/// database could copy one user's sealed refresh token onto their own connection (or
/// onto a self-hosted connection whose base URL they control) and the app would
/// decrypt it and use it for them. These tests move whole, untouched blobs between
/// rows, which is exactly the move an attacker makes, and require it to fail.
/// </para>
/// <para>
/// Written against the store's public surface, not the protector's, so they compile
/// and run against the code before the fix as well — where every one of them fails.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class CredentialBindingTests : IAsyncLifetime
{
    private const string Admin =
        "Host=localhost;Port=5435;Database=postgres;Username=outpost2;Password=outpost2-dev";

    private readonly string _dbName = "op2_bind_" + Guid.NewGuid().ToString("n")[..12];
    private OutPostDbContext _db = null!;
    private ConnectionStore _store = null!;
    private CredentialProtector _protector = null!;
    private InMemoryVault _vault = null!;
    private Guid _alice, _bob;
    private bool _available;

    /// <summary>Transit in process: a fresh key per call, unwrapping only what it minted.</summary>
    internal sealed class InMemoryVault : IVaultTransitClient
    {
        private readonly Dictionary<string, byte[]> _wrapped = [];
        private int _n;

        public Task<DataKey> GenerateDataKeyAsync(CancellationToken ct = default)
        {
            var key = RandomNumberGenerator.GetBytes(32);
            var handle = $"vault:v1:bind{_n++}";
            _wrapped[handle] = key;
            return Task.FromResult(new DataKey((byte[])key.Clone(), handle));
        }

        public Task<byte[]> DecryptDataKeyAsync(string wrappedKey, CancellationToken ct = default) =>
            _wrapped.TryGetValue(wrappedKey, out var k)
                ? Task.FromResult((byte[])k.Clone())
                : throw new VaultException($"unknown wrapped key {wrappedKey}");

        public Task<string> RewrapAsync(string wrappedKey, CancellationToken ct = default)
        {
            var handle = $"vault:v1:bind{_n++}";
            _wrapped[handle] = _wrapped[wrappedKey];
            return Task.FromResult(handle);
        }

        public Task<bool> HealthyAsync(CancellationToken ct = default) => Task.FromResult(true);
    }

    public async Task InitializeAsync()
    {
        try
        {
            await using (var admin = new OutPostDbContext(
                new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Admin).Options))
            {
                await admin.Database.ExecuteSqlRawAsync($"CREATE DATABASE {_dbName}");
            }

            _db = new OutPostDbContext(new DbContextOptionsBuilder<OutPostDbContext>()
                .UseNpgsql(Admin.Replace("Database=postgres", $"Database={_dbName}")).Options);
            await _db.Database.MigrateAsync();

            _vault = new InMemoryVault();
            _protector = new CredentialProtector(_vault);
            _store = new ConnectionStore(_db, _protector);

            var a = new User { GitHubUserId = 1, GitHubLogin = "alice" };
            var b = new User { GitHubUserId = 2, GitHubLogin = "bob" };
            _db.Users.AddRange(a, b);
            await _db.SaveChangesAsync();
            (_alice, _bob) = (a.Id, b.Id);

            _available = true;
        }
        catch (Exception)
        {
            _available = false;
        }
    }

    public async Task DisposeAsync()
    {
        if (!_available) return;
        await _db.DisposeAsync();

        await using var admin = new OutPostDbContext(
            new DbContextOptionsBuilder<OutPostDbContext>().UseNpgsql(Admin).Options);
        await admin.Database.ExecuteSqlRawAsync($"DROP DATABASE IF EXISTS {_dbName} WITH (FORCE)");
    }

    private Task<Connection> Add(Guid user, string label, string credential,
                                 ProviderKind provider = ProviderKind.YouTrack) =>
        _store.UpsertAsync(user, provider, $"https://{label}.example.test", null,
            label, AuthKind.PersonalAccessToken, credential, []);

    /// <summary>Copies one row's stored blob onto another, the way a database writer would.</summary>
    private async Task CopyBlob(Connection from, Connection to)
    {
        var blob = await _db.Connections.Where(c => c.Id == from.Id)
            .Select(c => c.SealedCredential).SingleAsync();

        await _db.Connections.Where(c => c.Id == to.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.SealedCredential, blob));

        _db.ChangeTracker.Clear();
    }

    private async Task<Connection> Reload(Connection c) =>
        (await _store.GetAsync(c.UserId, c.Id))!;

    [SkippableFact]
    public async Task A_blob_moved_to_another_users_connection_does_not_open()
    {
        Skip.IfNot(_available, "Postgres not reachable on localhost:5435");

        var alices = await Add(_alice, "lab", "alice-secret-token");
        var bobs = await Add(_bob, "lab", "bob-token");

        await CopyBlob(alices, bobs);

        var ex = await Assert.ThrowsAnyAsync<CryptographicException>(
            async () => await _store.GetCredentialAsync(await Reload(bobs)));
        Assert.DoesNotContain("alice-secret-token", ex.Message, StringComparison.Ordinal);

        // The owner's own copy is unaffected.
        Assert.Equal("alice-secret-token", await _store.GetCredentialAsync(await Reload(alices)));
    }

    [SkippableFact]
    public async Task A_blob_moved_between_one_users_own_connections_does_not_open()
    {
        Skip.IfNot(_available, "Postgres not reachable on localhost:5435");

        // The same user, so a user-id binding alone would not catch it: the target
        // is a self-hosted connection whose base URL the writer could point anywhere.
        var work = await Add(_alice, "work", "work-token");
        var mine = await Add(_alice, "mine", "mine-token", ProviderKind.Gitea);

        await CopyBlob(work, mine);

        await Assert.ThrowsAnyAsync<CryptographicException>(
            async () => await _store.GetCredentialAsync(await Reload(mine)));
    }

    [SkippableFact]
    public async Task A_key_ring_element_moved_into_a_connection_does_not_open()
    {
        Skip.IfNot(_available, "Postgres not reachable on localhost:5435");

        // The worst swap available: the key ring's master key handed to a provider as
        // if it were a token, i.e. sent to a server of the writer's choosing.
        var ring = new VaultXmlEncryptor(_protector)
            .Encrypt(new XElement("key", new XElement("masterKey", "bWFzdGVyLWtleS1ieXRlcw==")));

        var mine = await Add(_alice, "mine", "mine-token", ProviderKind.Gitea);
        await _db.Connections.Where(c => c.Id == mine.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.SealedCredential, ring.EncryptedElement.Value));
        _db.ChangeTracker.Clear();

        await Assert.ThrowsAnyAsync<CryptographicException>(
            async () => await _store.GetCredentialAsync(await Reload(mine)));
    }

    [SkippableFact]
    public async Task A_connection_blob_moved_into_the_key_ring_does_not_open()
    {
        Skip.IfNot(_available, "Postgres not reachable on localhost:5435");

        // A credential that happens to parse as XML, so the only thing that can stop
        // it being accepted as a key ring element is the binding itself.
        var c = await Add(_alice, "lab", "<key><masterKey>chosen-by-the-writer</masterKey></key>");
        var blob = await _db.Connections.Where(x => x.Id == c.Id)
            .Select(x => x.SealedCredential).SingleAsync();

        var decryptor = new VaultXmlDecryptor(_protector);

        Assert.ThrowsAny<CryptographicException>(
            () => decryptor.Decrypt(new XElement("vaultSealedKey", blob)));
    }
    // ── upgrading what is already stored ─────────────────────────────────────

    private LegacyCredentialUpgrader Upgrader() =>
        new(_db, _protector, NullLogger<LegacyCredentialUpgrader>.Instance);

    /// <summary>Puts a pre-OP2-331 blob on a row, exactly as the old code stored it.</summary>
    private async Task PlantLegacy(Connection c, string plaintext)
    {
        var v1 = await LegacyEnvelope.SealAsync(_vault, plaintext);
        await _db.Connections.Where(x => x.Id == c.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.SealedCredential, v1));
        _db.ChangeTracker.Clear();
    }

    private async Task<ProtectedCredential> Stored(Connection c) =>
        ProtectedCredential.FromJson(await _db.Connections.AsNoTracking()
            .Where(x => x.Id == c.Id).Select(x => x.SealedCredential).SingleAsync());

    [SkippableFact]
    public async Task A_v1_credential_already_in_the_database_still_opens_through_the_store()
    {
        Skip.IfNot(_available, "Postgres not reachable on localhost:5435");

        var c = await Add(_alice, "lab", "placeholder");
        await PlantLegacy(c, "synthetic-legacy-pat");

        Assert.True((await Stored(c)).IsLegacyUnbound);
        Assert.Equal("synthetic-legacy-pat", await _store.GetCredentialAsync(await Reload(c)));
    }

    [SkippableFact]
    public async Task The_upgrade_pass_reseals_every_v1_credential_as_v2_bound_to_its_row()
    {
        Skip.IfNot(_available, "Postgres not reachable on localhost:5435");

        var alices = await Add(_alice, "lab", "placeholder");
        var bobs = await Add(_bob, "lab", "bob-token");           // already v2: left alone
        var parked = await _store.ParkForAdminApprovalAsync(
            _alice, ProviderKind.Microsoft, Connection.UnknownTenant, "work", [], id => $"https://consent.example.test/{id}");
        await PlantLegacy(alices, "alice-legacy-token");
        var bobsBefore = (await Stored(bobs)).ToJson();

        var result = await Upgrader().UpgradeAsync();

        Assert.Equal(1, result.ConnectionsUpgraded);
        Assert.True(result.Complete);

        var after = await Stored(alices);
        Assert.Equal(ProtectedCredential.ContextBoundVersion, after.Version);
        Assert.Equal("alice-legacy-token", await _store.GetCredentialAsync(await Reload(alices)));
        Assert.Equal(bobsBefore, (await Stored(bobs)).ToJson());
        Assert.Null(await _store.GetCredentialAsync(await Reload(parked)));   // nothing to seal, nothing sealed

        // And now it is bound: the same move that worked on the v1 blob no longer does.
        await CopyBlob(alices, bobs);
        await Assert.ThrowsAnyAsync<CryptographicException>(
            async () => await _store.GetCredentialAsync(await Reload(bobs)));

        // A second pass finds nothing left to do.
        var again = await Upgrader().UpgradeAsync();
        Assert.Equal(0, again.Upgraded);
        Assert.True(again.Complete);
    }

    [SkippableFact]
    public async Task One_unreadable_row_is_counted_and_does_not_stop_the_rest()
    {
        Skip.IfNot(_available, "Postgres not reachable on localhost:5435");

        var good = await Add(_alice, "good", "placeholder");
        var bad = await Add(_alice, "bad", "placeholder");
        await PlantLegacy(good, "good-token");

        // A v1 blob whose data key this Vault never minted — a lost KEK, a restored dump.
        var orphan = LegacyEnvelope.Seal(new DataKey(RandomNumberGenerator.GetBytes(32), "vault:v1:orphan"), "x");
        await _db.Connections.Where(x => x.Id == bad.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.SealedCredential, orphan));

        var result = await Upgrader().UpgradeAsync();

        Assert.Equal(1, result.ConnectionsUpgraded);
        Assert.Equal(1, result.Failed);
        Assert.False(result.Complete);
        Assert.Equal(orphan, await _db.Connections.AsNoTracking()
            .Where(x => x.Id == bad.Id).Select(x => x.SealedCredential).SingleAsync());   // left as it was
        Assert.Equal("good-token", await _store.GetCredentialAsync(await Reload(good)));
    }

    // ── identity transitions keep the binding valid ──────────────────────────

    [SkippableFact]
    public async Task A_parked_connection_adopted_on_sign_in_keeps_its_id_and_its_credential_opens()
    {
        Skip.IfNot(_available, "Postgres not reachable on localhost:5435");

        // OP2-100: the row exists before anyone signs in, with no credential; the first
        // successful sign-in adopts it rather than inserting a new row.
        var parked = await _store.ParkForAdminApprovalAsync(
            _alice, ProviderKind.Microsoft, Connection.UnknownTenant, "work", [], id => $"https://consent.example.test/{id}");

        var adopted = await _store.UpsertAsync(_alice, ProviderKind.Microsoft, "real-tenant", "oid.tid",
            "work", AuthKind.OAuth2, "msal-cache-after-approval", []);

        Assert.Equal(parked.Id, adopted.Id);
        _db.ChangeTracker.Clear();
        Assert.Equal("msal-cache-after-approval", await _store.GetCredentialAsync(await Reload(adopted)));
    }

    [SkippableFact]
    public async Task A_reconnect_renames_and_identity_changes_all_keep_the_credential_opening()
    {
        Skip.IfNot(_available, "Postgres not reachable on localhost:5435");

        var first = await _store.UpsertAsync(_alice, ProviderKind.Microsoft, "tenant", "oid.tid",
            "work", AuthKind.OAuth2, "cache-1", []);

        // Reconnect: same identity, so the same row, re-sealed for it.
        var again = await _store.UpsertAsync(_alice, ProviderKind.Microsoft, "tenant", "oid.tid",
            "work", AuthKind.OAuth2, "cache-2", []);
        Assert.Equal(first.Id, again.Id);

        // Everything that is allowed to change about a connection is outside the binding.
        await _store.RenameAsync(_alice, first.Id, "office");
        await _store.SetAccountIdentityAsync(again, "someone@example.test", isPersonal: false);
        _db.ChangeTracker.Clear();

        var reloaded = await Reload(first);
        Assert.Equal("cache-2", await _store.GetCredentialAsync(reloaded));

        // A token refresh writes through SetCredentialAsync, bound to the same row.
        await _store.SetCredentialAsync(reloaded, "cache-3");
        _db.ChangeTracker.Clear();
        Assert.Equal("cache-3", await _store.GetCredentialAsync(await Reload(first)));
    }
}
