using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OutPost2.Infrastructure.Security;

namespace OutPost2.Tests.Security;

/// <summary>
/// The pre-OP2-331 sealing code, copied out of <c>CredentialProtector</c> as it stood, so
/// tests can write the v1 envelopes production already holds without going through any
/// production type that the fix might have changed.
/// </summary>
internal static class LegacyEnvelope
{
    /// <summary>Field-for-field the record the old code serialised. Declaration order is the JSON order.</summary>
    private sealed record OldProtectedCredential
    {
        [JsonPropertyName("k")] public required string WrappedKey { get; init; }
        [JsonPropertyName("n")] public required string Nonce { get; init; }
        [JsonPropertyName("c")] public required string Ciphertext { get; init; }
        [JsonPropertyName("t")] public required string Tag { get; init; }
        [JsonPropertyName("v")] public int Version { get; init; } = 1;
    }

    /// <summary>The old <c>ProtectAsync</c>: AES-256-GCM under the data key, NO associated data.</summary>
    public static string Seal(DataKey dataKey, string plaintext, byte[]? nonce = null)
    {
        var payload = Encoding.UTF8.GetBytes(plaintext);
        nonce ??= RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[payload.Length];
        var tag = new byte[16];

        using var aes = new AesGcm(dataKey.Plaintext, 16);
        aes.Encrypt(nonce, payload, ciphertext, tag);

        return JsonSerializer.Serialize(new OldProtectedCredential
        {
            WrappedKey = dataKey.Wrapped,
            Nonce = Convert.ToBase64String(nonce),
            Ciphertext = Convert.ToBase64String(ciphertext),
            Tag = Convert.ToBase64String(tag),
        });
    }

    public static async Task<string> SealAsync(IVaultTransitClient vault, string plaintext) =>
        Seal(await vault.GenerateDataKeyAsync(), plaintext);
}
