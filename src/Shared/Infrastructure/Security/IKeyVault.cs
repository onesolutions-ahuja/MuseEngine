namespace Platform.Infrastructure.Security;

/// <summary>
/// One data key per tenant. The data key encrypts that tenant's secrets
/// (for example Named Credential OAuth keys); the master key that wraps
/// the data keys lives in a key vault, never in config and never in the
/// database. See the plan, "Secrets: envelope encryption".
/// </summary>
public sealed record TenantDataKey(Guid TenantId, byte[] KeyMaterial, string KeyId);

public interface IKeyVault
{
    /// <summary>
    /// The tenant's data key, unwrapped with the master key.
    /// Implementations must never log or return the master key itself.
    /// </summary>
    Task<TenantDataKey> GetDataKeyAsync(Guid tenantId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Local development only. Reads a dev master key from the environment
/// variable <c>MUSEENGINE_KEY_VAULT_KEY</c> and refuses to start without
/// it, so a missing key is loud instead of silently insecure. There is
/// no fallback value and no hardcoded key: if the variable is not set,
/// this throws. The startup guard calls this at startup, so a missing
/// key fails startup with a clear message.
/// This must never be used with real tenant data. The real implementation
/// (Azure Key Vault or equivalent) replaces this class in a later phase.
/// </summary>
public sealed class LocalDevKeyVault : IKeyVault
{
    public const string DevMasterKeyVariable = "MUSEENGINE_KEY_VAULT_KEY";

    public Task<TenantDataKey> GetDataKeyAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var masterKey = Environment.GetEnvironmentVariable(DevMasterKeyVariable);
        if (string.IsNullOrWhiteSpace(masterKey))
        {
            throw new InvalidOperationException(
                "LocalDevKeyVault needs the environment variable " +
                $"{DevMasterKeyVariable} to be set. " +
                "This is a development-only key vault. Do not use it with real data.");
        }

        // Development only: derive one key per tenant from the dev master
        // key, so each tenant still gets a different key. The real vault
        // will store one wrapped key per tenant instead.
        var keyMaterial = System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(masterKey),
            tenantId.ToByteArray());

        return Task.FromResult(new TenantDataKey(tenantId, keyMaterial, "dev-" + tenantId));
    }
}
