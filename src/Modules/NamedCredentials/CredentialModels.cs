namespace Platform.Modules.NamedCredentials;

/// <summary>
/// A Named Credential: a reusable connection to an outside API, called
/// in an app by its API id — @credential.uber. It is also a table (a
/// system object, like tenant): one record per credential, and its API
/// name is the call key, so it can never change once anything uses it.
/// Secret values are never on this record; see <see cref="CredentialSecretInfo"/>.
/// </summary>
public sealed record CredentialDefinition(
    Guid Id,
    string ApiName,
    string Label,
    string AuthType,
    string EndpointUrl,
    string? TokenUrl,
    string? AuthorizationUrl,
    string? Scopes,
    string? ApiKeyHeader,
    bool IsSystem,
    bool IsDeletable,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// What the API may tell a caller about a stored secret: its name and
/// when it was set. The value is never included — secrets are
/// write-only through the API and readable only by server-side code.
/// </summary>
public sealed record CredentialSecretInfo(
    string Name,
    string KeyId,
    DateTimeOffset UpdatedAt);

/// <summary>
/// One app version that uses a credential, for the delete lock: the
/// error lists these, so the user knows what to remove first.
/// ConsumerVersion 0 is the protected installed version; old saved
/// versions count too, so a rollback can never break.
/// </summary>
public sealed record CredentialUsage(
    string ConsumerType,
    Guid ConsumerId,
    int ConsumerVersion,
    string ConsumerLabel);

/// <summary>
/// The result of a callout through the gateway: the outside API's
/// answer, with the body capped so a huge reply cannot fill memory.
/// </summary>
public sealed record CalloutResult(
    int StatusCode,
    string? ContentType,
    string Body);

/// <summary>
/// Thrown when a credential cannot be deleted because an app version
/// still uses it. The message lists the apps and versions that use it,
/// so the user knows what to remove first.
/// </summary>
public sealed class CredentialInUseException : Exception
{
    public CredentialInUseException(string message, IReadOnlyList<CredentialUsage> usedBy)
        : base(message)
    {
        UsedBy = usedBy;
    }

    public IReadOnlyList<CredentialUsage> UsedBy { get; }
}

/// <summary>
/// Thrown when a callout is refused before any request leaves the
/// platform — a private address, a non-HTTPS URL, a missing token —
/// so the caller can tell a blocked call from a failed one.
/// </summary>
public sealed class CalloutBlockedException : Exception
{
    public CalloutBlockedException(string message) : base(message)
    {
    }

    public CalloutBlockedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The auth types a Named Credential knows. Unknown types are refused
/// when a credential is created, so a bad type can never reach the
/// database. The names are the ones Salesforce uses, so a user coming
/// from there recognises them.
/// </summary>
public static class CredentialAuthTypes
{
    public const string OAuth2AuthorizationCode = "oauth2_authorization_code";
    public const string OAuth2ClientCredentials = "oauth2_client_credentials";
    public const string ApiKey = "api_key";
    public const string Basic = "basic";
    public const string Bearer = "bearer";

    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
    {
        OAuth2AuthorizationCode,
        OAuth2ClientCredentials,
        ApiKey,
        Basic,
        Bearer,
    };

    public static bool IsOAuth2(string authType) =>
        authType is OAuth2AuthorizationCode or OAuth2ClientCredentials;
}

/// <summary>
/// The secret names a credential stores, by auth type. Keeping the
/// names fixed means the gateway always knows where to look, and a
/// credential can never hide a secret under an unexpected name.
/// </summary>
public static class CredentialSecretNames
{
    public const string ClientId = "client_id";
    public const string ClientSecret = "client_secret";
    public const string AccessToken = "access_token";
    public const string RefreshToken = "refresh_token";

    /// <summary>When the access token expires, as a UTC ISO-8601 string. Stored as a secret so it lives with the tokens.</summary>
    public const string AccessTokenExpiresAt = "access_token_expires_at";

    public const string ApiKey = "api_key";
    public const string Username = "username";
    public const string Password = "password";
}
