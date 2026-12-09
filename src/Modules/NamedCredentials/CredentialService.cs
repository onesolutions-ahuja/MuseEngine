using System.Security.Cryptography;
using Platform.DataResolver;
using Platform.Infrastructure;
using Platform.Modules.Metadata;
using Platform.Modules.Security;

namespace Platform.Modules.NamedCredentials;

/// <summary>
/// Module 8 — Named Credentials (Salesforce model, HTTP callout).
/// A credential is a reusable connection to an outside API, called in
/// an app by its API id — @credential.uber. It is also a table (a
/// system object, like tenant): one record per credential, and its API
/// name is the call key, so it can never change once anything uses it.
///
/// Rules, from the plan and the project decisions:
/// - Secrets live in credential_secrets, encrypted with the tenant's
///   data key. They are never stored in records.data and never
///   returned to the browser. Only server-side code (the callout
///   gateway, OAuth exchange) may decrypt a secret value.
/// - The credential object itself can never be deleted. One
///   credential can be deleted only while no app version uses it —
///   including old saved versions, not just the live one. The error
///   lists the apps and versions, so the user knows what to remove
///   first. Usage is recorded in metadata_dependencies, the table
///   Module 2 owns, with target object "credential".
/// - The endpoint URL must be absolute HTTPS. Callouts go through
///   the gateway only, never from the browser.
/// - Managing credentials needs the manage_credentials system
///   permission. The endpoints apply that gate (with the first-admin
///   bootstrap: while nobody holds it yet, only the tenant
///   superadmin may manage them); this service assumes the caller
///   already passed it.
/// </summary>
public interface ICredentialService
{
    Task<CredentialDefinition> CreateCredentialAsync(TenantContext tenant, string label, string authType, string endpointUrl, string? tokenUrl, string? authorizationUrl, string? scopes, string? apiKeyHeader, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CredentialDefinition>> ListCredentialsAsync(TenantContext tenant, CancellationToken cancellationToken = default);
    Task<CredentialDefinition> GetCredentialAsync(TenantContext tenant, string apiName, CancellationToken cancellationToken = default);
    Task<CredentialDefinition> UpdateCredentialAsync(TenantContext tenant, string apiName, string label, string endpointUrl, string? tokenUrl, string? authorizationUrl, string? scopes, string? apiKeyHeader, CancellationToken cancellationToken = default);
    Task DeleteCredentialAsync(TenantContext tenant, string apiName, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CredentialSecretInfo>> ListSecretNamesAsync(TenantContext tenant, string apiName, CancellationToken cancellationToken = default);
    Task SetSecretAsync(TenantContext tenant, string apiName, string name, string value, CancellationToken cancellationToken = default);
    Task DeleteSecretAsync(TenantContext tenant, string apiName, string name, CancellationToken cancellationToken = default);

    /// <summary>Server-side only. Decrypts one secret value. Never called from an endpoint that returns it to the browser.</summary>
    Task<string?> GetSecretValueAsync(TenantContext tenant, string apiName, string name, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CredentialUsage>> GetCredentialUsageAsync(TenantContext tenant, string apiName, CancellationToken cancellationToken = default);
    Task RecordUsageAsync(TenantContext tenant, string consumerType, Guid consumerId, int consumerVersion, string consumerLabel, string apiName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves an @credential path, for the Data Resolver (Phase 6):
    /// @credential.uber returns the Uber credential. Anything after
    /// the credential name is refused — credential settings and secrets
    /// are server-side only and are never readable from a page.
    /// </summary>
    Task<CredentialDefinition> ResolveCredentialPathAsync(TenantContext tenant, string rawPath, CancellationToken cancellationToken = default);

    Task<(string AuthorizationUrl, string State)> BeginOAuthAsync(TenantContext tenant, string apiName, string redirectUri, CancellationToken cancellationToken = default);
    Task<bool> CompleteOAuthAsync(TenantContext tenant, string state, string code, string redirectUri, CancellationToken cancellationToken = default);
}

public sealed class CredentialService : ICredentialService
{
    private readonly ITenantConnectionFactory connectionFactory;
    private readonly ICredentialStore store;
    private readonly ICredentialEncryption encryption;
    private readonly ICalloutGateway gateway;
    private readonly IAuditLogWriter auditLog;

    public CredentialService(
        ITenantConnectionFactory connectionFactory,
        ICredentialStore store,
        ICredentialEncryption encryption,
        ICalloutGateway gateway,
        IAuditLogWriter auditLog)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(encryption);
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(auditLog);
        this.connectionFactory = connectionFactory;
        this.store = store;
        this.encryption = encryption;
        this.gateway = gateway;
        this.auditLog = auditLog;
    }

    public async Task<CredentialDefinition> CreateCredentialAsync(TenantContext tenant, string label, string authType, string endpointUrl, string? tokenUrl, string? authorizationUrl, string? scopes, string? apiKeyHeader, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointUrl);
        if (!CredentialAuthTypes.Known.Contains(authType))
        {
            throw new InvalidOperationException(
                $"Unknown auth type '{authType}'. Known types: {string.Join(", ", CredentialAuthTypes.Known)}.");
        }
        if (!Uri.TryCreate(endpointUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException(
                "Endpoint URL must be an absolute HTTPS URL. Callouts never go to plain HTTP or to a private address.");
        }

        var apiName = ApiNames.FromLabel(label);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        if (await store.GetCredentialByApiNameAsync(connection, apiName, cancellationToken) is not null)
        {
            throw new InvalidOperationException($"A Named Credential with API name '{apiName}' already exists.");
        }

        var id = await store.CreateCredentialAsync(connection, apiName, label.Trim(), authType, endpointUrl.Trim(),
            tokenUrl?.Trim(), authorizationUrl?.Trim(), scopes?.Trim(), apiKeyHeader?.Trim(), cancellationToken);
        var created = await store.GetCredentialByIdAsync(connection, id, cancellationToken)
            ?? throw new InvalidOperationException("The credential was created but could not be read back.");
        await AuditAsync(connection, tenant, "credential.create", "named_credential", id.ToString(), new { apiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return created;
    }

    public async Task<IReadOnlyList<CredentialDefinition>> ListCredentialsAsync(TenantContext tenant, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var result = await store.ListCredentialsAsync(connection, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<CredentialDefinition> GetCredentialAsync(TenantContext tenant, string apiName, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var credential = await RequireCredentialAsync(connection, apiName, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return credential;
    }

    public async Task<CredentialDefinition> UpdateCredentialAsync(TenantContext tenant, string apiName, string label, string endpointUrl, string? tokenUrl, string? authorizationUrl, string? scopes, string? apiKeyHeader, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointUrl);
        if (!Uri.TryCreate(endpointUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Endpoint URL must be an absolute HTTPS URL.");
        }

        // The API name is the call key: it can never change, so there
        // is no rename path at all. Only the label and settings change.
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var credential = await RequireCredentialAsync(connection, apiName, cancellationToken);
        await store.UpdateCredentialAsync(connection, credential.Id, label.Trim(), endpointUrl.Trim(),
            tokenUrl?.Trim(), authorizationUrl?.Trim(), scopes?.Trim(), apiKeyHeader?.Trim(), cancellationToken);
        var updated = await store.GetCredentialByIdAsync(connection, credential.Id, cancellationToken)
            ?? throw new InvalidOperationException("The credential was updated but could not be read back.");
        await AuditAsync(connection, tenant, "credential.update", "named_credential", credential.Id.ToString(), new { apiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task DeleteCredentialAsync(TenantContext tenant, string apiName, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var credential = await RequireCredentialAsync(connection, apiName, cancellationToken);
        if (!credential.IsDeletable)
        {
            throw new InvalidOperationException($"Named Credential '{apiName}' is a system credential and cannot be deleted.");
        }

        var usedBy = await store.GetCredentialUsageAsync(connection, apiName, cancellationToken);
        if (usedBy.Count > 0)
        {
            var list = string.Join(", ", usedBy.Select(u =>
                $"{u.ConsumerLabel} (version {u.ConsumerVersion})"));
            throw new CredentialInUseException(
                $"Named Credential '{apiName}' is used by {list}. Remove the reference from those app versions before deleting it.",
                usedBy);
        }

        await store.DeleteCredentialAsync(connection, credential.Id, cancellationToken);
        await AuditAsync(connection, tenant, "credential.delete", "named_credential", credential.Id.ToString(), new { apiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<CredentialSecretInfo>> ListSecretNamesAsync(TenantContext tenant, string apiName, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var credential = await RequireCredentialAsync(connection, apiName, cancellationToken);
        var result = await store.ListSecretsAsync(connection, credential.Id, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return result;
    }

    public async Task SetSecretAsync(TenantContext tenant, string apiName, string name, string value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var secretName = name.Trim();
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var credential = await RequireCredentialAsync(connection, apiName, cancellationToken);
        var (ciphertext, keyId) = await encryption.EncryptAsync(tenant.TenantId, value, cancellationToken);
        await store.SetSecretAsync(connection, credential.Id, secretName, ciphertext, keyId, cancellationToken);
        await AuditAsync(connection, tenant, "credential.secret.set", "named_credential", credential.Id.ToString(), new { apiName, secretName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task DeleteSecretAsync(TenantContext tenant, string apiName, string name, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var credential = await RequireCredentialAsync(connection, apiName, cancellationToken);
        await store.DeleteSecretAsync(connection, credential.Id, name.Trim(), cancellationToken);
        await AuditAsync(connection, tenant, "credential.secret.delete", "named_credential", credential.Id.ToString(), new { apiName, secretName = name.Trim() }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task<string?> GetSecretValueAsync(TenantContext tenant, string apiName, string name, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var credential = await RequireCredentialAsync(connection, apiName, cancellationToken);
        var secret = await store.GetSecretAsync(connection, credential.Id, name, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return secret is null
            ? null
            : await encryption.DecryptAsync(tenant.TenantId, secret.Value.Ciphertext, secret.Value.KeyId, cancellationToken);
    }

    public async Task<IReadOnlyList<CredentialUsage>> GetCredentialUsageAsync(TenantContext tenant, string apiName, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await RequireCredentialAsync(connection, apiName, cancellationToken);
        var result = await store.GetCredentialUsageAsync(connection, apiName, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return result;
    }

    public async Task RecordUsageAsync(TenantContext tenant, string consumerType, Guid consumerId, int consumerVersion, string consumerLabel, string apiName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerType);
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerLabel);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await RequireCredentialAsync(connection, apiName, cancellationToken);
        await store.RecordCredentialUsageAsync(connection, consumerType, consumerId, consumerVersion, consumerLabel, apiName, cancellationToken);
        await connection.CommitAsync(cancellationToken);
    }

    public async Task<CredentialDefinition> ResolveCredentialPathAsync(TenantContext tenant, string rawPath, CancellationToken cancellationToken = default)
    {
        var path = AtPathParser.Parse(rawPath);
        if (!string.Equals(path.Root, "credential", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Data path '{rawPath}' is not a credential path. Use @credential.<name>, for example @credential.uber.");
        }
        if (path.Hops.Count == 0)
        {
            throw new InvalidOperationException(
                $"Data path '{rawPath}' names no credential. Use @credential.<name>, for example @credential.uber.");
        }
        if (path.Hops.Count > 1)
        {
            throw new InvalidOperationException(
                $"Data path '{rawPath}' has more parts after the credential name. Credential settings and secrets are server-side only and can never be read from a page — call the credential from VB6-style code instead.");
        }

        return await GetCredentialAsync(tenant, path.Hops[0], cancellationToken);
    }

    public async Task<(string AuthorizationUrl, string State)> BeginOAuthAsync(TenantContext tenant, string apiName, string redirectUri, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(redirectUri);
        if (!Uri.TryCreate(redirectUri.Trim(), UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Redirect URI must be an absolute URL.");
        }

        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var credential = await RequireCredentialAsync(connection, apiName, cancellationToken);
        if (credential.AuthType != CredentialAuthTypes.OAuth2AuthorizationCode)
        {
            throw new InvalidOperationException(
                $"Named Credential '{apiName}' uses {credential.AuthType}, not OAuth2 authorization code, so there is no browser flow to begin.");
        }
        if (string.IsNullOrWhiteSpace(credential.AuthorizationUrl))
        {
            throw new InvalidOperationException($"Named Credential '{apiName}' has no authorization URL set.");
        }

        var clientId = await GetDecryptedSecretAsync(connection, credential.Id, CredentialSecretNames.ClientId, cancellationToken)
            ?? throw new InvalidOperationException($"Named Credential '{apiName}' has no client_id secret set. Set it before starting OAuth.");

        // PKCE: a random verifier, a SHA-256 challenge of it. The
        // verifier itself is stored encrypted and single-use.
        var verifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64UrlEncode(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)));
        var state = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

        var (ciphertext, keyId) = await encryption.EncryptAsync(tenant.TenantId, verifier, cancellationToken);
        await store.CreateOAuthStateAsync(connection, credential.Id, state, ciphertext, keyId, redirectUri.Trim(), DateTimeOffset.UtcNow.AddMinutes(10), cancellationToken);
        await AuditAsync(connection, tenant, "credential.oauth.begin", "named_credential", credential.Id.ToString(), new { apiName }, cancellationToken);
        await connection.CommitAsync(cancellationToken);

        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri.Trim(),
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        };
        if (!string.IsNullOrWhiteSpace(credential.Scopes))
        {
            query["scope"] = credential.Scopes!;
        }

        var url = credential.AuthorizationUrl! + "?" + string.Join("&",
            query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return (url, state);
    }

    public async Task<bool> CompleteOAuthAsync(TenantContext tenant, string state, string code, string redirectUri, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(redirectUri);

        // Load the state first, then mark it used before exchanging
        // the code: a replayed callback then finds a used state and
        // fails, instead of exchanging the same code twice.
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var oauthState = await store.GetUnusedOAuthStateAsync(connection, state.Trim(), cancellationToken);
        if (oauthState is null)
        {
            await connection.CommitAsync(cancellationToken);
            return false;
        }
        if (!string.Equals(oauthState.Value.RedirectUri, redirectUri.Trim(), StringComparison.Ordinal))
        {
            await connection.CommitAsync(cancellationToken);
            return false;
        }
        var verifier = await encryption.DecryptAsync(tenant.TenantId, oauthState.Value.CodeVerifierCiphertext, oauthState.Value.CodeVerifierKeyId, cancellationToken);
        var credential = await store.GetCredentialByIdAsync(connection, oauthState.Value.CredentialId, cancellationToken)
            ?? throw new InvalidOperationException("The credential for this OAuth flow no longer exists.");
        await store.MarkOAuthStateUsedAsync(connection, oauthState.Value.Id, cancellationToken);
        await connection.CommitAsync(cancellationToken);

        var tokens = await gateway.ExchangeAuthorizationCodeAsync(tenant, credential, code.Trim(), redirectUri.Trim(), verifier, cancellationToken);
        if (tokens is null)
        {
            return false;
        }

        await using var saveConnection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await SaveSecretAsync(saveConnection, tenant.TenantId, credential.Id, CredentialSecretNames.AccessToken, tokens.AccessToken, cancellationToken);
        if (tokens.RefreshToken is not null)
        {
            await SaveSecretAsync(saveConnection, tenant.TenantId, credential.Id, CredentialSecretNames.RefreshToken, tokens.RefreshToken, cancellationToken);
        }
        if (tokens.ExpiresAt.HasValue)
        {
            await SaveSecretAsync(saveConnection, tenant.TenantId, credential.Id, CredentialSecretNames.AccessTokenExpiresAt,
                tokens.ExpiresAt.Value.ToString("o"), cancellationToken);
        }
        await AuditAsync(saveConnection, tenant, "credential.oauth.complete", "named_credential", credential.Id.ToString(), new { apiName = credential.ApiName }, cancellationToken);
        await saveConnection.CommitAsync(cancellationToken);
        return true;
    }

    private async Task SaveSecretAsync(TenantConnection connection, Guid tenantId, Guid credentialId, string name, string value, CancellationToken cancellationToken)
    {
        var (ciphertext, keyId) = await encryption.EncryptAsync(tenantId, value, cancellationToken);
        await store.SetSecretAsync(connection, credentialId, name, ciphertext, keyId, cancellationToken);
    }

    private async Task<CredentialDefinition> RequireCredentialAsync(TenantConnection connection, string apiName, CancellationToken cancellationToken)
    {
        var credential = await store.GetCredentialByApiNameAsync(connection, apiName, cancellationToken);
        return credential ?? throw new InvalidOperationException($"Named Credential '{apiName}' was not found.");
    }

    private async Task<string?> GetDecryptedSecretAsync(TenantConnection connection, Guid credentialId, string name, CancellationToken cancellationToken)
    {
        var secret = await store.GetSecretAsync(connection, credentialId, name, cancellationToken);
        if (secret is null)
        {
            return null;
        }
        // The tenant id is not on the connection object; read it from
        // the setting the factory set on the transaction.
        var tenantId = await CurrentTenantIdAsync(connection, cancellationToken);
        return await encryption.DecryptAsync(tenantId, secret.Value.Ciphertext, secret.Value.KeyId, cancellationToken);
    }

    private static async Task<Guid> CurrentTenantIdAsync(TenantConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT NULLIF(current_setting('app.tenant_id', true), '')::uuid",
            connection.Connection, connection.Transaction);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is Guid id ? id : throw new InvalidOperationException("No tenant is set on this connection.");
    }

    private async Task AuditAsync(TenantConnection connection, TenantContext tenant, string action, string entityType, string entityId, object details, CancellationToken cancellationToken)
    {
        await auditLog.WriteAsync(connection, tenant.UserId, action, entityType, entityId, details, cancellationToken);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
