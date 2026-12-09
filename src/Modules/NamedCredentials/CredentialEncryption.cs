using System.Security.Cryptography;
using Platform.Infrastructure.Security;

namespace Platform.Modules.NamedCredentials;

/// <summary>
/// Encrypts and decrypts one secret value under the tenant's data key
/// (envelope encryption: one data key per tenant, master key in the
/// key vault). The ciphertext is one byte array — 12-byte nonce,
/// 16-byte tag, then the encrypted bytes — so the store needs only one
/// column and the key id that wrapped it.
/// </summary>
public interface ICredentialEncryption
{
    Task<(byte[] Ciphertext, string KeyId)> EncryptAsync(
        Guid tenantId, string plaintext, CancellationToken cancellationToken = default);

    Task<string> DecryptAsync(
        Guid tenantId, byte[] ciphertext, string keyId, CancellationToken cancellationToken = default);
}

public sealed class AesGcmCredentialEncryption : ICredentialEncryption
{
    private const int NonceLength = 12;
    private const int TagLength = 16;

    private readonly IKeyVault keyVault;

    public AesGcmCredentialEncryption(IKeyVault keyVault)
    {
        ArgumentNullException.ThrowIfNull(keyVault);
        this.keyVault = keyVault;
    }

    public async Task<(byte[] Ciphertext, string KeyId)> EncryptAsync(
        Guid tenantId, string plaintext, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintext);
        var key = await GetKeyAsync(tenantId, cancellationToken);

        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var plainBytes = System.Text.Encoding.UTF8.GetBytes(plaintext);
        var cipherBytes = new byte[plainBytes.Length];
        var tag = new byte[TagLength];

        using var aes = new AesGcm(key.KeyMaterial, TagLength);
        aes.Encrypt(nonce, plainBytes, cipherBytes, tag);

        // Zero the plaintext bytes: the string itself is the caller's,
        // but the byte copy should not linger in memory.
        CryptographicOperations.ZeroMemory(plainBytes);

        var result = new byte[NonceLength + TagLength + cipherBytes.Length];
        nonce.CopyTo(result, 0);
        tag.CopyTo(result, NonceLength);
        cipherBytes.CopyTo(result, NonceLength + TagLength);
        return (result, key.KeyId);
    }

    public async Task<string> DecryptAsync(
        Guid tenantId, byte[] ciphertext, string keyId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        if (ciphertext.Length < NonceLength + TagLength)
        {
            throw new InvalidOperationException("The stored secret is too short to be a valid encrypted value.");
        }

        var key = await GetKeyAsync(tenantId, cancellationToken);
        if (!string.Equals(key.KeyId, keyId, StringComparison.Ordinal))
        {
            // The key id is how a rotated key is found; the dev vault
            // derives the key id from the tenant, so a mismatch means
            // the stored row does not belong to this tenant's key.
            // This is reported as an invalid operation, not a crypto
            // error, so callers only need one failure type to handle.
            throw new InvalidOperationException(
                $"The stored secret was encrypted with key '{keyId}', not the current key '{key.KeyId}'.");
        }

        var nonce = ciphertext.AsSpan(0, NonceLength).ToArray();
        var tag = ciphertext.AsSpan(NonceLength, TagLength).ToArray();
        var cipherBytes = ciphertext.AsSpan(NonceLength + TagLength).ToArray();
        var plainBytes = new byte[cipherBytes.Length];

        using var aes = new AesGcm(key.KeyMaterial, TagLength);
        try
        {
            aes.Decrypt(nonce, cipherBytes, tag, plainBytes);
        }
        catch (CryptographicException)
        {
            // Tampered ciphertext, or a value encrypted under a
            // different key that happens to share the key id.
            throw new InvalidOperationException("The stored secret could not be decrypted. It may have been tampered with.");
        }
        return System.Text.Encoding.UTF8.GetString(plainBytes);
    }

    private async Task<TenantDataKey> GetKeyAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var key = await keyVault.GetDataKeyAsync(tenantId, cancellationToken);
        if (key.KeyMaterial.Length == 32)
        {
            return key;
        }

        // AesGcm needs a 16, 24 or 32-byte key. A vault that returns a
        // different length still gives a fixed 32-byte key this way, so
        // encryption never fails on a key-format surprise.
        var derived = SHA256.HashData(key.KeyMaterial);
        return new TenantDataKey(key.TenantId, derived, key.KeyId);
    }
}
