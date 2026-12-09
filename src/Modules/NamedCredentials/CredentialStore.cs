using Npgsql;
using Platform.Infrastructure;

namespace Platform.Modules.NamedCredentials;

/// <summary>
/// The rows the credential service reads and writes. Kept behind an
/// interface so the rules can be tested without a database, and so the
/// data layer — not UI code — is the one place that decides access.
/// Every method runs inside the caller's tenant-scoped connection, so
/// RLS filters the rows even if a query forgets its tenant filter.
/// Readers are always closed before the caller commits: Npgsql refuses
/// to commit while a reader is still open on the transaction.
/// Secret values are never read here as plain text: the store returns
/// the ciphertext, and only <see cref="ICredentialEncryption"/>
/// turns it back into a value, server-side.
/// </summary>
public interface ICredentialStore
{
    Task<CredentialDefinition?> GetCredentialByApiNameAsync(TenantConnection connection, string apiName, CancellationToken cancellationToken = default);
    Task<CredentialDefinition?> GetCredentialByIdAsync(TenantConnection connection, Guid credentialId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CredentialDefinition>> ListCredentialsAsync(TenantConnection connection, CancellationToken cancellationToken = default);
    Task<Guid> CreateCredentialAsync(TenantConnection connection, string apiName, string label, string authType, string endpointUrl, string? tokenUrl, string? authorizationUrl, string? scopes, string? apiKeyHeader, CancellationToken cancellationToken = default);
    Task UpdateCredentialAsync(TenantConnection connection, Guid credentialId, string label, string endpointUrl, string? tokenUrl, string? authorizationUrl, string? scopes, string? apiKeyHeader, CancellationToken cancellationToken = default);
    Task DeleteCredentialAsync(TenantConnection connection, Guid credentialId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CredentialSecretInfo>> ListSecretsAsync(TenantConnection connection, Guid credentialId, CancellationToken cancellationToken = default);
    Task<(byte[] Ciphertext, string KeyId)?> GetSecretAsync(TenantConnection connection, Guid credentialId, string name, CancellationToken cancellationToken = default);
    Task SetSecretAsync(TenantConnection connection, Guid credentialId, string name, byte[] ciphertext, string keyId, CancellationToken cancellationToken = default);
    Task DeleteSecretAsync(TenantConnection connection, Guid credentialId, string name, CancellationToken cancellationToken = default);

    Task<Guid> CreateOAuthStateAsync(TenantConnection connection, Guid credentialId, string state, byte[] codeVerifierCiphertext, string codeVerifierKeyId, string redirectUri, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);
    Task<(Guid Id, Guid CredentialId, byte[] CodeVerifierCiphertext, string CodeVerifierKeyId, string RedirectUri)?> GetUnusedOAuthStateAsync(TenantConnection connection, string state, CancellationToken cancellationToken = default);
    Task MarkOAuthStateUsedAsync(TenantConnection connection, Guid stateId, CancellationToken cancellationToken = default);

    /// <summary>App versions that use a credential, from metadata_dependencies (target object "credential", target field = credential api name). Old saved versions count too.</summary>
    Task<IReadOnlyList<CredentialUsage>> GetCredentialUsageAsync(TenantConnection connection, string apiName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that an app version uses a credential, in
    /// metadata_dependencies, the table Module 2 owns. This is a
    /// direct insert, not MetadataService.RecordDependencyAsync:
    /// that method requires a "credential" object row in the objects
    /// table, and Named Credentials are a system table, not an
    /// Object Manager object — there is no such row to require.
    /// </summary>
    Task RecordCredentialUsageAsync(TenantConnection connection, string consumerType, Guid consumerId, int consumerVersion, string consumerLabel, string apiName, CancellationToken cancellationToken = default);
}

public sealed class DbCredentialStore : ICredentialStore
{
    private static CredentialDefinition ReadCredential(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.GetBoolean(9),
        reader.GetBoolean(10),
        reader.GetDateTime(11),
        reader.GetDateTime(12));

    private const string CredentialColumns =
        "id, api_name, label, auth_type, endpoint_url, token_url, authorization_url, scopes, api_key_header, is_system, is_deletable, created_at, updated_at";

    public async Task<CredentialDefinition?> GetCredentialByApiNameAsync(TenantConnection connection, string apiName, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {CredentialColumns} FROM named_credentials WHERE api_name = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(apiName);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCredential(reader) : null;
    }

    public async Task<CredentialDefinition?> GetCredentialByIdAsync(TenantConnection connection, Guid credentialId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {CredentialColumns} FROM named_credentials WHERE id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(credentialId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCredential(reader) : null;
    }

    public async Task<IReadOnlyList<CredentialDefinition>> ListCredentialsAsync(TenantConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {CredentialColumns} FROM named_credentials ORDER BY created_at",
            connection.Connection, connection.Transaction);
        var result = new List<CredentialDefinition>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadCredential(reader));
        }
        return result;
    }

    public async Task<Guid> CreateCredentialAsync(TenantConnection connection, string apiName, string label, string authType, string endpointUrl, string? tokenUrl, string? authorizationUrl, string? scopes, string? apiKeyHeader, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO named_credentials (tenant_id, api_name, label, auth_type, endpoint_url, token_url, authorization_url, scopes, api_key_header)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid,
                    $1, $2, $3, $4, $5, $6, $7, $8)
            RETURNING id
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(apiName);
        command.Parameters.AddWithValue(label);
        command.Parameters.AddWithValue(authType);
        command.Parameters.AddWithValue(endpointUrl);
        command.Parameters.AddWithValue(tokenUrl is null ? DBNull.Value : tokenUrl);
        command.Parameters.AddWithValue(authorizationUrl is null ? DBNull.Value : authorizationUrl);
        command.Parameters.AddWithValue(scopes is null ? DBNull.Value : scopes);
        command.Parameters.AddWithValue(apiKeyHeader is null ? DBNull.Value : apiKeyHeader);
        var id = await command.ExecuteScalarAsync(cancellationToken);
        return (Guid)id!;
    }

    public async Task UpdateCredentialAsync(TenantConnection connection, Guid credentialId, string label, string endpointUrl, string? tokenUrl, string? authorizationUrl, string? scopes, string? apiKeyHeader, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE named_credentials
            SET label = $2, endpoint_url = $3, token_url = $4, authorization_url = $5,
                scopes = $6, api_key_header = $7, updated_at = now()
            WHERE id = $1
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(credentialId);
        command.Parameters.AddWithValue(label);
        command.Parameters.AddWithValue(endpointUrl);
        command.Parameters.AddWithValue(tokenUrl is null ? DBNull.Value : tokenUrl);
        command.Parameters.AddWithValue(authorizationUrl is null ? DBNull.Value : authorizationUrl);
        command.Parameters.AddWithValue(scopes is null ? DBNull.Value : scopes);
        command.Parameters.AddWithValue(apiKeyHeader is null ? DBNull.Value : apiKeyHeader);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteCredentialAsync(TenantConnection connection, Guid credentialId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM named_credentials WHERE id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(credentialId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<CredentialSecretInfo>> ListSecretsAsync(TenantConnection connection, Guid credentialId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT name, key_id, updated_at FROM credential_secrets
            WHERE credential_id = $1 ORDER BY name
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(credentialId);
        var result = new List<CredentialSecretInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new CredentialSecretInfo(
                reader.GetString(0), reader.GetString(1), reader.GetDateTime(2)));
        }
        return result;
    }

    public async Task<(byte[] Ciphertext, string KeyId)?> GetSecretAsync(TenantConnection connection, Guid credentialId, string name, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT ciphertext, key_id FROM credential_secrets
            WHERE credential_id = $1 AND name = $2
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(credentialId);
        command.Parameters.AddWithValue(name);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ((byte[])reader.GetValue(0), reader.GetString(1))
            : null;
    }

    public async Task SetSecretAsync(TenantConnection connection, Guid credentialId, string name, byte[] ciphertext, string keyId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO credential_secrets (tenant_id, credential_id, name, ciphertext, key_id)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4)
            ON CONFLICT (tenant_id, credential_id, name)
            DO UPDATE SET ciphertext = EXCLUDED.ciphertext, key_id = EXCLUDED.key_id, updated_at = now()
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(credentialId);
        command.Parameters.AddWithValue(name);
        command.Parameters.AddWithValue(ciphertext);
        command.Parameters.AddWithValue(keyId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteSecretAsync(TenantConnection connection, Guid credentialId, string name, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "DELETE FROM credential_secrets WHERE credential_id = $1 AND name = $2",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(credentialId);
        command.Parameters.AddWithValue(name);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Guid> CreateOAuthStateAsync(TenantConnection connection, Guid credentialId, string state, byte[] codeVerifierCiphertext, string codeVerifierKeyId, string redirectUri, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO credential_oauth_states (tenant_id, credential_id, state, code_verifier_ciphertext, code_verifier_key_id, redirect_uri, expires_at)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4, $5, $6)
            RETURNING id
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(credentialId);
        command.Parameters.AddWithValue(state);
        command.Parameters.AddWithValue(codeVerifierCiphertext);
        command.Parameters.AddWithValue(codeVerifierKeyId);
        command.Parameters.AddWithValue(redirectUri);
        command.Parameters.AddWithValue(expiresAt.UtcDateTime);
        var id = await command.ExecuteScalarAsync(cancellationToken);
        return (Guid)id!;
    }

    public async Task<(Guid Id, Guid CredentialId, byte[] CodeVerifierCiphertext, string CodeVerifierKeyId, string RedirectUri)?> GetUnusedOAuthStateAsync(TenantConnection connection, string state, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT id, credential_id, code_verifier_ciphertext, code_verifier_key_id, redirect_uri
            FROM credential_oauth_states
            WHERE state = $1 AND used_at IS NULL AND expires_at > now()
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(state);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (reader.GetGuid(0), reader.GetGuid(1), (byte[])reader.GetValue(2), reader.GetString(3), reader.GetString(4))
            : null;
    }

    public async Task MarkOAuthStateUsedAsync(TenantConnection connection, Guid stateId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE credential_oauth_states SET used_at = now() WHERE id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(stateId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<CredentialUsage>> GetCredentialUsageAsync(TenantConnection connection, string apiName, CancellationToken cancellationToken = default)
    {
        // Usage lives in metadata_dependencies, the table Module 2
        // owns: target object "credential", target field = the
        // credential's api name. Reading it here keeps the delete lock
        // in this module without a second copy of the table.
        await using var command = new NpgsqlCommand(
            """
            SELECT consumer_type, consumer_id, consumer_version, consumer_label
            FROM metadata_dependencies
            WHERE target_object_api_name = 'credential' AND target_field_api_name = $1
            ORDER BY consumer_label, consumer_version
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(apiName);
        var result = new List<CredentialUsage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new CredentialUsage(
                reader.GetString(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetString(3)));
        }
        return result;
    }

    public async Task RecordCredentialUsageAsync(TenantConnection connection, string consumerType, Guid consumerId, int consumerVersion, string consumerLabel, string apiName, CancellationToken cancellationToken = default)
    {
        // Same row shape as DbMetadataStore.RecordDependencyAsync:
        // target object "credential", target field = the credential's
        // api name. No object or field row is required — Named
        // Credentials are a system table, not an Object Manager
        // object. ON CONFLICT DO NOTHING: recording the same use
        // twice is not an error.
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO metadata_dependencies
                (tenant_id, consumer_type, consumer_id, consumer_version, consumer_label,
                 target_object_api_name, target_field_api_name)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4, 'credential', $5)
            ON CONFLICT DO NOTHING
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(consumerType);
        command.Parameters.AddWithValue(consumerId);
        command.Parameters.AddWithValue(consumerVersion);
        command.Parameters.AddWithValue(consumerLabel);
        command.Parameters.AddWithValue(apiName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
