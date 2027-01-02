using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using OutPost2.Infrastructure.Security;

namespace OutPost2.Tests.Security;

/// <summary>
/// OP2-331: the v2 envelope binds a <see cref="SealContext"/>, and every v1 blob already
/// in production — Microsoft and Google refresh tokens, YouTrack and GitHub tokens, the
/// key ring — must still open.
/// <para>
/// The v1 side is tested against blobs produced by the OLD algorithm, reproduced here
/// independently of the production types: a copy of the pre-OP2-331 sealing code and
/// record, plus a literal envelope computed outside .NET altogether. Neither goes through
/// the new <see cref="ProtectedCredential"/> on the way in, so a change to it that broke
/// reading existing rows could not also quietly change what the test writes.
/// </para>
/// </summary>
public class CredentialEnvelopeTests
{
    /// <summary>A fake Transit that can also be handed a known data key, for fixtures.</summary>
    private sealed class FakeVault : IVaultTransitClient
    {
        private readonly Dictionary<string, byte[]> _wrapped = [];
        private int _n;

        public void Register(string handle, byte[] key) => _wrapped[handle] = key;

        public Task<DataKey> GenerateDataKeyAsync(CancellationToken ct = default)
        {
            var key = RandomNumberGenerator.GetBytes(32);
            var handle = $"vault:v1:env{_n++}";
            _wrapped[handle] = key;
            return Task.FromResult(new DataKey((byte[])key.Clone(), handle));
        }

        public Task<byte[]> DecryptDataKeyAsync(string wrappedKey, CancellationToken ct = default) =>
            _wrapped.TryGetValue(wrappedKey, out var k)
                ? Task.FromResult((byte[])k.Clone())
                : throw new VaultException($"unknown wrapped key {wrappedKey}");

        public Task<string> RewrapAsync(string wrappedKey, CancellationToken ct = default)
        {
            var handle = $"vault:v2:env{_n++}";
            _wrapped[handle] = _wrapped[wrappedKey];
            return Task.FromResult(handle);
        }

        public Task<bool> HealthyAsync(CancellationToken ct = default) => Task.FromResult(true);
    }

    private static string OldSeal(DataKey dataKey, string plaintext, byte[]? nonce = null) =>
        LegacyEnvelope.Seal(dataKey, plaintext, nonce);

    private static Task<string> OldSeal(FakeVault vault, string plaintext) => LegacyEnvelope.SealAsync(vault, plaintext);

    // A v1 envelope computed OUTSIDE .NET (Python `cryptography`, AESGCM with associated
    // data None) from a synthetic key and nonce. Byte-for-byte what the old code stores,
    // including System.Text.Json's escaping of '+' in base64.
    private const string FixtureHandle = "vault:v1:legacy-fixture";
    private static readonly byte[] FixtureKey = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];
    private static readonly byte[] FixtureNonce = [.. Enumerable.Range(0xA0, 12).Select(i => (byte)i)];
    private const string FixturePlaintext = "synthetic-refresh-token-for-op2-331";
    private const string FixtureV1Json =
        """{"k":"vault:v1:legacy-fixture","n":"oKGio6Slpqeoqaqr","c":"lWESWS2udtYBSPW2YQilrRiBLX/50ixB\u002BmFUqxDbRyzhRXY=","t":"gE0/tUe7JC9unbWPbSeUyw==","v":1}""";

    private static readonly Guid Alice = Guid.Parse("0197a000-0000-7000-8000-00000000a11c");
    private static readonly Guid Bob = Guid.Parse("0197a000-0000-7000-8000-000000000b0b");
    private static readonly Guid Work = Guid.Parse("0197a000-0000-7000-8000-00000000c001");
    private static readonly Guid Home = Guid.Parse("0197a000-0000-7000-8000-00000000c002");

    private static SealContext Conn(Guid user, Guid connection) => SealContext.ConnectionCredential(user, connection);

    private static CredentialProtector Protector(FakeVault vault, bool acceptLegacy = true) =>
        new(vault, Options.Create(new CredentialProtectionOptions { AcceptLegacyUnbound = acceptLegacy }));

    // ── v1 keeps opening ─────────────────────────────────────────────────────

    [Fact]
    public void The_fixture_is_exactly_what_the_old_code_writes()
    {
        // Ties the two independent reproductions together: the copied old algorithm,
        // given the fixture's key and nonce, must emit the literal byte for byte.
        var json = OldSeal(new DataKey((byte[])FixtureKey.Clone(), FixtureHandle), FixturePlaintext, FixtureNonce);

        Assert.Equal(FixtureV1Json, json);
    }

    [Fact]
    public async Task A_v1_envelope_written_by_the_old_code_opens_with_the_new_code()
    {
        var vault = new FakeVault();
        vault.Register(FixtureHandle, (byte[])FixtureKey.Clone());

        var stored = ProtectedCredential.FromJson(FixtureV1Json);

        Assert.True(stored.IsLegacyUnbound);
        Assert.Equal(1, stored.Version);

        // Any context: a v1 blob carries no binding to check it against.
        Assert.Equal(FixturePlaintext, await Protector(vault).UnprotectAsync(stored, Conn(Alice, Work)));
        Assert.Equal(FixturePlaintext,
            await Protector(vault).UnprotectAsync(stored, SealContext.DataProtectionKeyRing));
    }

    [Theory]
    [InlineData("0.AXkAeyJhbGciOiJ...a-synthetic-entra-refresh-token")]
    [InlineData("perm:synthetic.youtrack.token")]
    [InlineData("unicode: ü ñ 日本語 🔑")]
    [InlineData("")]
    public async Task Any_v1_blob_sealed_by_the_old_algorithm_opens(string plaintext)
    {
        var vault = new FakeVault();
        var json = await OldSeal(vault, plaintext);

        Assert.Equal(plaintext,
            await Protector(vault).UnprotectAsync(ProtectedCredential.FromJson(json), Conn(Alice, Work)));
    }

    [Fact]
    public async Task A_v1_blob_can_be_refused_by_configuration()
    {
        var vault = new FakeVault();
        var stored = ProtectedCredential.FromJson(await OldSeal(vault, "legacy"));

        var ex = await Assert.ThrowsAsync<CredentialBindingException>(
            () => Protector(vault, acceptLegacy: false).UnprotectAsync(stored, Conn(Alice, Work)));
        Assert.Contains("v1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Legacy_blobs_are_accepted_when_nothing_is_configured()
    {
        // The default must be accept: refusing by default would lock every existing user
        // out of every existing connection on the first deploy.
        var vault = new FakeVault();
        var stored = ProtectedCredential.FromJson(await OldSeal(vault, "legacy"));

        Assert.Equal("legacy", await new CredentialProtector(vault).UnprotectAsync(stored, Conn(Alice, Work)));
        Assert.True(new CredentialProtectionOptions().AcceptLegacyUnbound);
    }

    // ── v2 is bound ──────────────────────────────────────────────────────────

    [Fact]
    public async Task New_blobs_are_v2_and_say_so_on_the_wire()
    {
        var sealedCred = await Protector(new FakeVault()).ProtectAsync("x", Conn(Alice, Work));

        Assert.Equal(ProtectedCredential.ContextBoundVersion, sealedCred.Version);
        Assert.False(sealedCred.IsLegacyUnbound);
        Assert.EndsWith(",\"v\":2}", sealedCred.ToJson(), StringComparison.Ordinal);
        Assert.Equal(2, ProtectedCredential.FromJson(sealedCred.ToJson()).Version);
    }

    [Fact]
    public async Task A_v2_blob_opens_only_in_its_own_context()
    {
        var p = Protector(new FakeVault());
        var sealedCred = await p.ProtectAsync("alice-work-token", Conn(Alice, Work));

        Assert.Equal("alice-work-token", await p.UnprotectAsync(sealedCred, Conn(Alice, Work)));
    }

    public static TheoryData<string> WrongPlaces => ["other user", "other connection", "both swapped", "key ring"];

    [Theory]
    [MemberData(nameof(WrongPlaces))]
    public async Task A_v2_blob_moved_anywhere_else_fails_with_a_clear_exception(string where)
    {
        var p = Protector(new FakeVault());
        var sealedCred = await p.ProtectAsync("alice-work-token", Conn(Alice, Work));

        var elsewhere = where switch
        {
            "other user" => Conn(Bob, Work),
            "other connection" => Conn(Alice, Home),
            "both swapped" => Conn(Work, Alice),     // the same two GUIDs in the other order
            _ => SealContext.DataProtectionKeyRing,
        };

        var ex = await Assert.ThrowsAsync<CredentialBindingException>(() => p.UnprotectAsync(sealedCred, elsewhere));

        Assert.IsType<AuthenticationTagMismatchException>(ex.InnerException);
        Assert.Contains("different row or purpose", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("alice-work-token", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_key_ring_purpose_does_not_open_a_connection_blob_or_vice_versa()
    {
        var p = Protector(new FakeVault());

        var ring = await p.ProtectAsync("<key/>", SealContext.DataProtectionKeyRing);
        var conn = await p.ProtectAsync("<key/>", Conn(Alice, Work));

        await Assert.ThrowsAsync<CredentialBindingException>(() => p.UnprotectAsync(ring, Conn(Alice, Work)));
        await Assert.ThrowsAsync<CredentialBindingException>(
            () => p.UnprotectAsync(conn, SealContext.DataProtectionKeyRing));
    }

    // ── the version marker cannot be used to strip the binding ───────────────

    [Fact]
    public async Task Relabelling_a_v2_blob_as_v1_does_not_bypass_the_binding()
    {
        // The obvious attack on a versioned envelope: claim to be the old, unbound format.
        // The tag was computed over the context, so without it authentication fails.
        var p = Protector(new FakeVault());
        var sealedCred = await p.ProtectAsync("alice-work-token", Conn(Alice, Work));

        var downgraded = ProtectedCredential.FromJson(sealedCred.ToJson().Replace("\"v\":2", "\"v\":1"));
        Assert.True(downgraded.IsLegacyUnbound);

        await Assert.ThrowsAsync<CredentialBindingException>(() => p.UnprotectAsync(downgraded, Conn(Bob, Home)));
        await Assert.ThrowsAsync<CredentialBindingException>(() => p.UnprotectAsync(downgraded, Conn(Alice, Work)));
    }

    [Fact]
    public async Task Dropping_the_version_field_reads_as_v1_and_still_fails()
    {
        var p = Protector(new FakeVault());
        var sealedCred = await p.ProtectAsync("alice-work-token", Conn(Alice, Work));

        var stripped = ProtectedCredential.FromJson(sealedCred.ToJson().Replace(",\"v\":2", ""));
        Assert.True(stripped.IsLegacyUnbound);

        await Assert.ThrowsAsync<CredentialBindingException>(() => p.UnprotectAsync(stripped, Conn(Alice, Work)));
    }

    [Fact]
    public async Task Relabelling_a_v1_blob_as_v2_does_not_open_either()
    {
        var vault = new FakeVault();
        vault.Register(FixtureHandle, (byte[])FixtureKey.Clone());

        var upgraded = ProtectedCredential.FromJson(FixtureV1Json.Replace("\"v\":1", "\"v\":2"));

        await Assert.ThrowsAsync<CredentialBindingException>(
            () => Protector(vault).UnprotectAsync(upgraded, Conn(Alice, Work)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(-1)]
    public async Task An_unknown_version_is_refused_before_vault_is_asked(int version)
    {
        var vault = new FakeVault();
        var sealedCred = await Protector(vault).ProtectAsync("x", Conn(Alice, Work));

        // A wrapped key Vault has never seen: reaching Vault would throw VaultException.
        var odd = sealedCred with { Version = version, WrappedKey = "vault:v1:never-minted" };

        var ex = await Assert.ThrowsAsync<CredentialBindingException>(
            () => Protector(vault).UnprotectAsync(odd, Conn(Alice, Work)));
        Assert.Contains("unsupported envelope version", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rewrapped_v2_blob_keeps_its_binding()
    {
        var p = Protector(new FakeVault());
        var sealedCred = await p.ProtectAsync("alice-work-token", Conn(Alice, Work));

        var rewrapped = await p.RewrapAsync(sealedCred);

        Assert.StartsWith("vault:v2:", rewrapped.WrappedKey);
        Assert.Equal(2, rewrapped.Version);
        Assert.Equal("alice-work-token", await p.UnprotectAsync(rewrapped, Conn(Alice, Work)));
        await Assert.ThrowsAsync<CredentialBindingException>(() => p.UnprotectAsync(rewrapped, Conn(Bob, Work)));
    }

    [Fact]
    public void A_context_describes_itself_without_any_secret()
    {
        Assert.Equal("dataprotection.keyring", SealContext.DataProtectionKeyRing.ToString());
        Assert.Equal($"connection.credential [{Alice}, {Work}]", Conn(Alice, Work).ToString());
    }
}
