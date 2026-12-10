using System.Security.Cryptography;
using Platform.Infrastructure.Security;
using Platform.Modules.NamedCredentials;

namespace Platform.Tests;

/// <summary>
/// The encryption behind Named Credential secrets: AES-256-GCM under
/// the tenant's data key. No database needed — the dev vault derives
/// the key from an environment variable, set here for the test only.
/// </summary>
public sealed class CredentialEncryptionTests
{
    private const string DevMasterKey = "test-dev-master-key-for-encryption-tests";

    private static ICredentialEncryption Encryption()
    {
        Environment.SetEnvironmentVariable(LocalDevKeyVault.DevMasterKeyVariable, DevMasterKey);
        return new AesGcmCredentialEncryption(new LocalDevKeyVault());
    }

    [Fact]
    public async Task EncryptDecrypt_RoundTrip()
    {
        var encryption = Encryption();
        var tenantId = Guid.NewGuid();

        var (ciphertext, keyId) = await encryption.EncryptAsync(tenantId, "sk-uber-secret-value");
        Assert.NotEmpty(ciphertext);
        Assert.NotEmpty(keyId);

        var plain = await encryption.DecryptAsync(tenantId, ciphertext, keyId);
        Assert.Equal("sk-uber-secret-value", plain);
    }

    [Fact]
    public async Task Encrypt_SameValue_Twice_GivesDifferentCiphertext()
    {
        var encryption = Encryption();
        var tenantId = Guid.NewGuid();

        var (first, _) = await encryption.EncryptAsync(tenantId, "same-value");
        var (second, _) = await encryption.EncryptAsync(tenantId, "same-value");
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task Decrypt_TamperedCiphertext_Fails()
    {
        var encryption = Encryption();
        var tenantId = Guid.NewGuid();
        var (ciphertext, keyId) = await encryption.EncryptAsync(tenantId, "do-not-tamper");

        ciphertext[^1] ^= 0xFF;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            encryption.DecryptAsync(tenantId, ciphertext, keyId));
    }

    [Fact]
    public async Task Decrypt_WithAnotherTenantsKey_Fails()
    {
        var encryption = Encryption();
        var (ciphertext, keyId) = await encryption.EncryptAsync(Guid.NewGuid(), "tenant-a-secret");

        // A different tenant gets a different data key, so the stored
        // key id does not match and decryption is refused.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            encryption.DecryptAsync(Guid.NewGuid(), ciphertext, keyId));
    }

    [Fact]
    public async Task Decrypt_TooShort_Fails()
    {
        var encryption = Encryption();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            encryption.DecryptAsync(Guid.NewGuid(), [1, 2, 3], "some-key"));
    }

    [Fact]
    public async Task Encrypt_EmptyValue_IsRefused()
    {
        var encryption = Encryption();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            encryption.EncryptAsync(Guid.NewGuid(), "   "));
    }
}
