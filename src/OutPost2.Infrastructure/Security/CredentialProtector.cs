using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace OutPost2.Infrastructure.Security;

/// <summary>
/// Envelope encryption for stored credentials — OAuth refresh tokens and YouTrack PATs
/// (OP2-5, OP2-15).
/// <para>
/// Vault mints a fresh data key per credential; we encrypt locally with AES-256-GCM and
/// persist only the <b>wrapped</b> key alongside the ciphertext. The key-encryption key
/// never leaves Vault, so a stolen database is inert without live Vault access.
/// </para>
/// <para>
/// Per-credential data keys, rather than one key for everything, mean rotation and
/// compromise are both bounded to a single connection.
/// </para>
/// <para>
/// Every seal and every open names a <see cref="SealContext"/> (OP2-331): where the blob
/// belongs. It is bound in as GCM associated data, so a blob moved to another row, another
/// user or another purpose fails authentication instead of quietly decrypting for whoever
/// now holds that row. The context is a required parameter, not an option, so there is no
/// way to write a call site that forgets it.
/// </para>
/// </summary>
public interface ICredentialProtector
{
    Task<ProtectedCredential> ProtectAsync(string plaintext, SealContext context, CancellationToken ct = default);

    /// <exception cref="CredentialBindingException">
    /// The blob was sealed for a different <paramref name="context"/>, was altered, or is a
    /// legacy unbound blob and legacy blobs are refused by configuration.
    /// </exception>
    Task<string> UnprotectAsync(ProtectedCredential sealedCredential, SealContext context, CancellationToken ct = default);

    /// <summary>
    /// Re-wraps the data key under the current KEK version. The ciphertext is untouched,
    /// so rotation costs one Vault call per credential and <b>no user re-authenticates</b>.
    /// The context binding lives in the ciphertext and tag, so it survives a rewrap as is.
    /// </summary>
    Task<ProtectedCredential> RewrapAsync(ProtectedCredential sealedCredential, CancellationToken ct = default);
}

/// <summary>
/// Where a sealed blob belongs: a purpose, plus the identifiers of the one row it was
/// sealed for. Bound into the ciphertext as GCM associated data (OP2-331).
/// <para>
/// Only constructible through the named factories, so every purpose in the system is
/// listed here and no caller can invent an empty or ad-hoc context. Two purposes never
/// share a shape: a blob cannot be read as a different KIND of thing even where the
/// identifiers happen to match.
/// </para>
/// </summary>
public sealed class SealContext
{
    /// <summary>Domain separator, and the envelope version the encoding belongs to.</summary>
    private const string Domain = "OutPost2.SealContext.v2";

    public string Purpose { get; }
    public IReadOnlyList<string> Scope { get; }

    private SealContext(string purpose, params string[] scope)
    {
        Purpose = purpose;
        Scope = scope;
    }

    /// <summary>
    /// A connection's stored credential. Bound to the owning user AND the connection row:
    /// the user alone would let a blob move between one user's own connections — onto a
    /// self-hosted one whose base URL the writer chose — and the row alone would not say
    /// whose it was. Both are init-only on <c>Connection</c> and never change after
    /// creation; the label, instance and account id do change, so they are deliberately
    /// NOT part of it.
    /// </summary>
    public static SealContext ConnectionCredential(Guid userId, Guid connectionId) =>
        new("connection.credential", userId.ToString("D"), connectionId.ToString("D"));

    /// <summary>
    /// An element of the ASP.NET Core data protection key ring (OP2-56). Its own purpose
    /// rather than "no context", so a key ring blob cannot be planted as a connection's
    /// token (which would hand the master key to a provider) and vice versa. There is no
    /// row identity to add: the decryptor is handed the sealed element alone.
    /// </summary>
    public static readonly SealContext DataProtectionKeyRing = new("dataprotection.keyring");

    /// <summary>
    /// The associated-data bytes: the domain, the purpose and each scope value, every one
    /// length-prefixed so no two different contexts can ever encode to the same bytes.
    /// </summary>
    internal byte[] ToAssociatedData()
    {
        var parts = new List<byte[]> { Encoding.UTF8.GetBytes(Domain), Encoding.UTF8.GetBytes(Purpose) };
        parts.AddRange(Scope.Select(Encoding.UTF8.GetBytes));

        var buffer = new byte[parts.Sum(p => 4 + p.Length)];
        var at = 0;
        foreach (var p in parts)
        {
            BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(at), p.Length);
            p.CopyTo(buffer, at + 4);
            at += 4 + p.Length;
        }
        return buffer;
    }

    /// <summary>Identifiers only — nothing here is secret, and this goes into exception messages.</summary>
    public override string ToString() =>
        Scope.Count == 0 ? Purpose : $"{Purpose} [{string.Join(", ", Scope)}]";
}

/// <summary>
/// A sealed credential that will not open in the context it was asked for. Either it
/// belongs somewhere else, it was altered, or it is a legacy unbound blob that
/// configuration says to refuse. Never carries any part of the plaintext.
/// </summary>
public sealed class CredentialBindingException(string message, Exception? inner = null)
    : CryptographicException(message, inner);

/// <summary>
/// Whether blobs sealed before OP2-331 — with no context bound in — are still accepted.
/// </summary>
public sealed class CredentialProtectionOptions
{
    public const string SectionName = "OutPost2:CredentialProtection";

    /// <summary>
    /// True (the default) until every stored blob has been upgraded. A legacy blob cannot
    /// prove where it belongs, so while this is on a database writer can still move one —
    /// but only one that has not yet been re-sealed, and the upgrade pass re-seals them
    /// all at startup. Turn it off once the log reports nothing left to upgrade.
    /// </summary>
    public bool AcceptLegacyUnbound { get; set; } = true;
}

/// <summary>
/// The stored form. Safe to persist: without Vault it is noise. Serialised as compact JSON
/// into <c>Connection.SealedCredential</c> and into the key ring's <c>vaultSealedKey</c>.
/// <para>
/// <b>Envelope versions.</b> Both are the same JSON shape,
/// <c>{"k":wrapped,"n":nonce,"c":ciphertext,"t":tag,"v":version}</c>; they differ only in
/// <c>v</c> and in what the tag covers:
/// </para>
/// <list type="bullet">
/// <item><c>v:1</c> — legacy (before OP2-331). AES-256-GCM with NO associated data. Every
/// blob the old code wrote carries an explicit <c>"v":1</c>, because the property always
/// defaulted to 1 and System.Text.Json writes defaults.</item>
/// <item><c>v:2</c> — AES-256-GCM with the <see cref="SealContext"/> as associated data.</item>
/// </list>
/// <para>
/// Relabelling cannot downgrade a blob: the tag of a v2 blob was computed over the
/// context, so read as v1 (no associated data) it fails authentication, and a v1 blob
/// read as v2 fails the same way.
/// </para>
/// </summary>
public sealed record ProtectedCredential
{
    /// <summary>Sealed with no associated data. Still readable; re-sealed by the upgrade pass.</summary>
    public const int LegacyUnboundVersion = 1;

    /// <summary>Sealed with a <see cref="SealContext"/> bound in as associated data.</summary>
    public const int ContextBoundVersion = 2;

    /// <summary>The data key, wrapped by Vault. Format: <c>vault:v1:...</c> — the version marks the KEK generation.</summary>
    [JsonPropertyName("k")] public required string WrappedKey { get; init; }

    /// <summary>96-bit GCM nonce. Fresh per encryption; never reused with the same key.</summary>
    [JsonPropertyName("n")] public required string Nonce { get; init; }

    [JsonPropertyName("c")] public required string Ciphertext { get; init; }

    /// <summary>128-bit GCM authentication tag — this is what makes the ciphertext tamper-evident.</summary>
    [JsonPropertyName("t")] public required string Tag { get; init; }

    /// <summary>
    /// The envelope version. Defaults to legacy so that a blob with no <c>v</c> at all —
    /// which the old code never wrote, but a hand-edited row might — is read the old way
    /// and cannot pass itself off as context-bound.
    /// </summary>
    [JsonPropertyName("v")] public int Version { get; init; } = LegacyUnboundVersion;

    /// <summary>True for a blob sealed before OP2-331, which the upgrade pass should re-seal.</summary>
    [JsonIgnore] public bool IsLegacyUnbound => Version == LegacyUnboundVersion;

    public string ToJson() => JsonSerializer.Serialize(this);

    public static ProtectedCredential FromJson(string json) =>
        JsonSerializer.Deserialize<ProtectedCredential>(json)
        ?? throw new CryptographicException("Stored credential could not be parsed.");
}

public sealed class CredentialProtector(
    IVaultTransitClient vault, IOptions<CredentialProtectionOptions>? options = null) : ICredentialProtector
{
    private const int NonceBytes = 12;   // 96 bits — the GCM standard; other sizes weaken it
    private const int TagBytes = 16;     // 128 bits — full-strength authentication tag

    private readonly bool _acceptLegacy = options?.Value.AcceptLegacyUnbound ?? true;

    public async Task<ProtectedCredential> ProtectAsync(
        string plaintext, SealContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var dataKey = await vault.GenerateDataKeyAsync(ct);
        try
        {
            var payload = Encoding.UTF8.GetBytes(plaintext);
            var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
            var ciphertext = new byte[payload.Length];
            var tag = new byte[TagBytes];

            using var aes = new AesGcm(dataKey.Plaintext, TagBytes);
            aes.Encrypt(nonce, payload, ciphertext, tag, context.ToAssociatedData());

            CryptographicOperations.ZeroMemory(payload);

            return new ProtectedCredential
            {
                WrappedKey = dataKey.Wrapped,
                Nonce = Convert.ToBase64String(nonce),
                Ciphertext = Convert.ToBase64String(ciphertext),
                Tag = Convert.ToBase64String(tag),
                Version = ProtectedCredential.ContextBoundVersion,
            };
        }
        finally
        {
            // The plaintext DEK must not outlive this method. Vault keeps the wrapped copy;
            // anything we leave in memory is a credential waiting to be read out of a dump.
            CryptographicOperations.ZeroMemory(dataKey.Plaintext);
        }
    }

    public async Task<string> UnprotectAsync(
        ProtectedCredential sealedCredential, SealContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sealedCredential);
        ArgumentNullException.ThrowIfNull(context);

        // Decided before Vault is asked anything: an unknown or refused version must not
        // cost a data key decryption, and must not depend on one succeeding.
        var associatedData = sealedCredential.Version switch
        {
            ProtectedCredential.ContextBoundVersion => context.ToAssociatedData(),
            ProtectedCredential.LegacyUnboundVersion when _acceptLegacy => null,
            ProtectedCredential.LegacyUnboundVersion => throw new CredentialBindingException(
                $"Stored credential for {context} predates context binding (envelope v1), and " +
                "legacy envelopes are refused by configuration. Re-authorise the connection."),
            var v => throw new CredentialBindingException(
                $"Stored credential for {context} has an unsupported envelope version {v}."),
        };

        var key = await vault.DecryptDataKeyAsync(sealedCredential.WrappedKey, ct);
        try
        {
            var ciphertext = Convert.FromBase64String(sealedCredential.Ciphertext);
            var plaintext = new byte[ciphertext.Length];

            using var aes = new AesGcm(key, TagBytes);

            try
            {
                aes.Decrypt(Convert.FromBase64String(sealedCredential.Nonce), ciphertext,
                            Convert.FromBase64String(sealedCredential.Tag), plaintext, associatedData);
            }
            catch (AuthenticationTagMismatchException ex)
            {
                // A credential that fails authentication is not a credential. Surfaced, never
                // returned as anything — and named, because "the tag did not match" after a
                // row was copied reads like corruption when it is the binding doing its job.
                throw new CredentialBindingException(
                    associatedData is null
                        ? $"Stored credential for {context} failed authentication: it has been altered."
                        : $"Stored credential does not open for {context}: it was sealed for a " +
                          "different row or purpose, or it has been altered.",
                    ex);
            }

            var result = Encoding.UTF8.GetString(plaintext);
            CryptographicOperations.ZeroMemory(plaintext);
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<ProtectedCredential> RewrapAsync(ProtectedCredential sealedCredential, CancellationToken ct = default)
    {
        // Vault re-wraps under the newest KEK version without ever revealing the data key,
        // so the credential is never decrypted and never leaves storage in the clear.
        var rewrapped = await vault.RewrapAsync(sealedCredential.WrappedKey, ct);
        return sealedCredential with { WrappedKey = rewrapped };
    }
}
