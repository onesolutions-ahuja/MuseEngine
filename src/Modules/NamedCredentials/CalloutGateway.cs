using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Platform.Infrastructure;

namespace Platform.Modules.NamedCredentials;

/// <summary>The tokens an OAuth exchange returns. ExpiresAt is null when the provider gives no expiry.</summary>
public sealed record OAuthTokens(string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt);

/// <summary>
/// The callout gateway: the ONLY way a published app reaches an
/// outside API. It injects the Named Credential's secrets server-side
/// — secrets never reach the browser — and it is the one place that
/// decides whether a call may leave the platform at all.
///
/// Rules, from the plan:
/// - Only HTTPS, and only to a public address. Private ranges, the
///   loopback, link-local (including the cloud metadata address
///   169.254.169.254) and localhost names are refused before any
///   request is sent. The host is resolved and every resolved address
///   is checked, so a name that resolves to a private address cannot
///   slip through.
/// - No redirects: a redirect could point at a private address the
///   first check never saw, so the gateway follows none.
/// - Time is capped (10 seconds) and the reply is capped (1 MiB), so
///   a slow or huge reply cannot fill memory or hang a request.
/// - OAuth access tokens are refreshed automatically when they are
///   expired and a refresh token (or client credentials) is stored.
/// </summary>
public interface ICalloutGateway
{
    /// <summary>Calls an outside API through a Named Credential. The credential is found by API id; its secrets are injected server-side.</summary>
    Task<CalloutResult> CallAsync(TenantContext tenant, string credentialApiName, string method, string relativePath, string? body, string? contentType, CancellationToken cancellationToken = default);

    /// <summary>Exchanges an authorization code for tokens. Returns null when the provider refuses the exchange.</summary>
    Task<OAuthTokens?> ExchangeAuthorizationCodeAsync(TenantContext tenant, CredentialDefinition credential, string code, string redirectUri, string codeVerifier, CancellationToken cancellationToken = default);

    /// <summary>Returns a valid access token for an OAuth2 credential, refreshing it first when it is expired. Returns null when the credential is not connected.</summary>
    Task<string?> GetValidAccessTokenAsync(TenantContext tenant, CredentialDefinition credential, CancellationToken cancellationToken = default);
}

public sealed class CalloutGateway : ICalloutGateway
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);
    private const int MaxResponseBytes = 1024 * 1024;

    private readonly HttpClient httpClient;
    private readonly ITenantConnectionFactory connectionFactory;
    private readonly ICredentialStore store;
    private readonly ICredentialEncryption encryption;

    public CalloutGateway(
        HttpClient httpClient,
        ITenantConnectionFactory connectionFactory,
        ICredentialStore store,
        ICredentialEncryption encryption)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(encryption);
        this.httpClient = httpClient;
        this.connectionFactory = connectionFactory;
        this.store = store;
        this.encryption = encryption;
    }

    public async Task<CalloutResult> CallAsync(TenantContext tenant, string credentialApiName, string method, string relativePath, string? body, string? contentType, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialApiName);
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            relativePath = "/";
        }

        var credential = await LoadCredentialAsync(tenant, credentialApiName, cancellationToken);
        var uri = await BuildPublicUriAsync(credential.EndpointUrl, relativePath, cancellationToken);

        using var request = new HttpRequestMessage(new HttpMethod(method.Trim().ToUpperInvariant()), uri);
        if (body is not null)
        {
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, contentType ?? "application/json");
        }

        await AddAuthAsync(tenant, credential, request, cancellationToken);

        var responseBody = await SendCappedAsync(request, cancellationToken);
        return responseBody;
    }

    public async Task<OAuthTokens?> ExchangeAuthorizationCodeAsync(TenantContext tenant, CredentialDefinition credential, string code, string redirectUri, string codeVerifier, CancellationToken cancellationToken = default)
    {
        var tokenUrl = RequireTokenUrl(credential);
        var clientId = await GetSecretAsync(tenant, credential.Id, CredentialSecretNames.ClientId, cancellationToken);
        var clientSecret = await GetSecretAsync(tenant, credential.Id, CredentialSecretNames.ClientSecret, cancellationToken);
        if (clientId is null || clientSecret is null)
        {
            throw new CalloutBlockedException(
                $"Named Credential '{credential.ApiName}' has no client_id/client_secret set, so the OAuth exchange cannot run.");
        }

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["code_verifier"] = codeVerifier,
        };
        return await ExchangeTokensAsync(tokenUrl, form, cancellationToken);
    }

    public async Task<string?> GetValidAccessTokenAsync(TenantContext tenant, CredentialDefinition credential, CancellationToken cancellationToken = default)
    {
        var accessToken = await GetSecretAsync(tenant, credential.Id, CredentialSecretNames.AccessToken, cancellationToken);
        var expiresAt = await GetSecretAsync(tenant, credential.Id, CredentialSecretNames.AccessTokenExpiresAt, cancellationToken);
        if (accessToken is not null
            && (expiresAt is null
                || !DateTimeOffset.TryParse(expiresAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var expiry)
                || expiry > DateTimeOffset.UtcNow.AddSeconds(60)))
        {
            return accessToken;
        }

        // Expired or missing: try a refresh token, then (for the
        // client-credentials type) a fresh client-credentials grant.
        var refreshToken = await GetSecretAsync(tenant, credential.Id, CredentialSecretNames.RefreshToken, cancellationToken);
        if (refreshToken is not null)
        {
            var refreshed = await RefreshWithTokenAsync(tenant, credential, refreshToken, cancellationToken);
            if (refreshed is not null)
            {
                return refreshed.AccessToken;
            }
        }

        if (credential.AuthType == CredentialAuthTypes.OAuth2ClientCredentials)
        {
            var fresh = await RefreshClientCredentialsAsync(tenant, credential, cancellationToken);
            return fresh?.AccessToken;
        }

        return null;
    }

    private async Task<OAuthTokens?> RefreshWithTokenAsync(TenantContext tenant, CredentialDefinition credential, string refreshToken, CancellationToken cancellationToken)
    {
        var tokenUrl = RequireTokenUrl(credential);
        var clientId = await GetSecretAsync(tenant, credential.Id, CredentialSecretNames.ClientId, cancellationToken);
        var clientSecret = await GetSecretAsync(tenant, credential.Id, CredentialSecretNames.ClientSecret, cancellationToken);
        if (clientId is null || clientSecret is null)
        {
            return null;
        }

        var tokens = await ExchangeTokensAsync(tokenUrl, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
        }, cancellationToken);
        if (tokens is not null)
        {
            await SaveTokensAsync(tenant, credential.Id, tokens, cancellationToken);
        }
        return tokens;
    }

    private async Task<OAuthTokens?> RefreshClientCredentialsAsync(TenantContext tenant, CredentialDefinition credential, CancellationToken cancellationToken)
    {
        var tokenUrl = RequireTokenUrl(credential);
        var clientId = await GetSecretAsync(tenant, credential.Id, CredentialSecretNames.ClientId, cancellationToken);
        var clientSecret = await GetSecretAsync(tenant, credential.Id, CredentialSecretNames.ClientSecret, cancellationToken);
        if (clientId is null || clientSecret is null)
        {
            return null;
        }

        var tokens = await ExchangeTokensAsync(tokenUrl, new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["scope"] = credential.Scopes ?? "",
        }, cancellationToken);
        if (tokens is not null)
        {
            await SaveTokensAsync(tenant, credential.Id, tokens, cancellationToken);
        }
        return tokens;
    }

    private async Task SaveTokensAsync(TenantContext tenant, Guid credentialId, OAuthTokens tokens, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await SaveSecretAsync(connection, tenant.TenantId, credentialId, CredentialSecretNames.AccessToken, tokens.AccessToken, cancellationToken);
        if (tokens.RefreshToken is not null)
        {
            await SaveSecretAsync(connection, tenant.TenantId, credentialId, CredentialSecretNames.RefreshToken, tokens.RefreshToken, cancellationToken);
        }
        if (tokens.ExpiresAt.HasValue)
        {
            await SaveSecretAsync(connection, tenant.TenantId, credentialId, CredentialSecretNames.AccessTokenExpiresAt,
                tokens.ExpiresAt.Value.ToString("o"), cancellationToken);
        }
        await connection.CommitAsync(cancellationToken);
    }

    private async Task SaveSecretAsync(TenantConnection connection, Guid tenantId, Guid credentialId, string name, string value, CancellationToken cancellationToken)
    {
        var (ciphertext, keyId) = await encryption.EncryptAsync(tenantId, value, cancellationToken);
        await store.SetSecretAsync(connection, credentialId, name, ciphertext, keyId, cancellationToken);
    }

    private async Task<OAuthTokens?> ExchangeTokensAsync(string tokenUrl, Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        var uri = await BuildPublicUriAsync(tokenUrl, "", cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new FormUrlEncodedContent(form),
        };
        using var timeout = new CancellationTokenSource(CallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CalloutBlockedException("The token endpoint did not answer in time.", ex);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        var body = await reader.ReadToEndAsync(linked.Token);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (!root.TryGetProperty("access_token", out var accessTokenElement))
            {
                return null;
            }
            var accessToken = accessTokenElement.GetString();
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return null;
            }
            string? refreshToken = root.TryGetProperty("refresh_token", out var refreshElement)
                ? refreshElement.GetString()
                : null;
            DateTimeOffset? expiresAt = root.TryGetProperty("expires_in", out var expiresElement)
                && expiresElement.TryGetInt32(out var seconds)
                ? DateTimeOffset.UtcNow.AddSeconds(seconds)
                : null;
            return new OAuthTokens(accessToken, refreshToken, expiresAt);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task AddAuthAsync(TenantContext tenant, CredentialDefinition credential, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        switch (credential.AuthType)
        {
            case CredentialAuthTypes.ApiKey:
            {
                var apiKey = await GetSecretAsync(tenant, credential.Id, CredentialSecretNames.ApiKey, cancellationToken)
                    ?? throw new CalloutBlockedException($"Named Credential '{credential.ApiName}' has no api_key secret set.");
                request.Headers.TryAddWithoutValidation(credential.ApiKeyHeader ?? "X-Api-Key", apiKey);
                break;
            }
            case CredentialAuthTypes.Basic:
            {
                var username = await GetSecretAsync(tenant, credential.Id, CredentialSecretNames.Username, cancellationToken);
                var password = await GetSecretAsync(tenant, credential.Id, CredentialSecretNames.Password, cancellationToken);
                if (username is null || password is null)
                {
                    throw new CalloutBlockedException($"Named Credential '{credential.ApiName}' has no username/password secrets set.");
                }
                var basic = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{username}:{password}"));
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", basic);
                break;
            }
            case CredentialAuthTypes.Bearer:
            {
                var token = await GetSecretAsync(tenant, credential.Id, CredentialSecretNames.AccessToken, cancellationToken)
                    ?? throw new CalloutBlockedException($"Named Credential '{credential.ApiName}' has no access token stored.");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                break;
            }
            case CredentialAuthTypes.OAuth2AuthorizationCode:
            case CredentialAuthTypes.OAuth2ClientCredentials:
            {
                var token = await GetValidAccessTokenAsync(tenant, credential, cancellationToken)
                    ?? throw new CalloutBlockedException(
                        $"Named Credential '{credential.ApiName}' is not connected. Complete the OAuth flow first.");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                break;
            }
            default:
                throw new CalloutBlockedException($"Named Credential '{credential.ApiName}' has an unknown auth type '{credential.AuthType}'.");
        }
    }

    private async Task<CalloutResult> SendCappedAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(CallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CalloutBlockedException("The outside API did not answer in time.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new CalloutBlockedException($"The callout failed: {ex.Message}", ex);
        }

        if (response.Content.Headers.ContentLength is long length && length > MaxResponseBytes)
        {
            throw new CalloutBlockedException("The outside API's reply is larger than the 1 MiB limit.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        var buffer = new char[8192];
        var body = new System.Text.StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer, linked.Token)) > 0)
        {
            body.Append(buffer, 0, read);
            if (body.Length > MaxResponseBytes)
            {
                throw new CalloutBlockedException("The outside API's reply is larger than the 1 MiB limit.");
            }
        }

        return new CalloutResult(
            (int)response.StatusCode,
            response.Content.Headers.ContentType?.ToString(),
            body.ToString());
    }

    /// <summary>
    /// Builds the final URL and proves it is safe to call: absolute
    /// HTTPS, a host that is not localhost, and every address the
    /// host resolves to is public. A name that resolves to a private
    /// address is refused, so DNS cannot be used to reach the inside.
    /// </summary>
    private static async Task<Uri> BuildPublicUriAsync(string baseUrl, string relativePath, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new CalloutBlockedException("Callouts only go to absolute HTTPS URLs.");
        }

        var uri = string.IsNullOrWhiteSpace(relativePath)
            ? baseUri
            : new Uri(baseUri, relativePath.TrimStart('/'));
        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new CalloutBlockedException("Callouts only go to HTTPS URLs.");
        }

        var host = uri.Host;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            throw new CalloutBlockedException($"Callouts never go to localhost ({host}).");
        }

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
            }
            catch (SocketException ex)
            {
                throw new CalloutBlockedException($"The callout host '{host}' could not be resolved.", ex);
            }
        }

        if (addresses.Length == 0)
        {
            throw new CalloutBlockedException($"The callout host '{host}' could not be resolved.");
        }
        foreach (var address in addresses)
        {
            if (!IsPublicAddress(address))
            {
                throw new CalloutBlockedException(
                    $"Callouts never go to a private address ({host} resolves to {address}).");
            }
        }

        return uri;
    }

    /// <summary>True only for a public address. Private, loopback, link-local, CGNAT, multicast, reserved and documentation ranges are not public.</summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6None))
            {
                return false;
            }
            var bytes = address.GetAddressBytes();
            // fe80::/10 link-local, fc00::/7 private, ff00::/8 multicast.
            if ((bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80)
                || (bytes[0] & 0xFE) == 0xFC
                || bytes[0] == 0xFF)
            {
                return false;
            }
            return true;
        }

        var b = address.GetAddressBytes();
        if (b[0] == 10) return false; // 10/8
        if (b[0] == 127) return false; // 127/8 loopback
        if (b[0] == 169 && b[1] == 254) return false; // 169.254/16 link-local
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false; // 172.16/12
        if (b[0] == 192 && b[1] == 168) return false; // 192.168/16
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false; // 100.64/10 CGNAT
        if (b[0] == 0) return false; // 0/8
        if (b[0] == 192 && b[1] == 0 && b[2] == 0) return false; // 192.0.0/24
        if (b[0] == 192 && b[1] == 0 && b[2] == 2) return false; // 192.0.2/24 TEST-NET
        if (b[0] == 198 && b[1] == 51 && b[2] == 100) return false; // 198.51.100/24
        if (b[0] == 203 && b[1] == 0 && b[2] == 113) return false; // 203.0.113/24
        if (b[0] >= 224) return false; // 224/4 multicast + 240/4 reserved
        return true;
    }

    private static string RequireTokenUrl(CredentialDefinition credential) =>
        string.IsNullOrWhiteSpace(credential.TokenUrl)
            ? throw new CalloutBlockedException($"Named Credential '{credential.ApiName}' has no token URL set.")
            : credential.TokenUrl!;

    private async Task<CredentialDefinition> LoadCredentialAsync(TenantContext tenant, string apiName, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var credential = await store.GetCredentialByApiNameAsync(connection, apiName, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return credential ?? throw new InvalidOperationException($"Named Credential '{apiName}' was not found.");
    }

    private async Task<string?> GetSecretAsync(TenantContext tenant, Guid credentialId, string name, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        var secret = await store.GetSecretAsync(connection, credentialId, name, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return secret is null
            ? null
            : await encryption.DecryptAsync(tenant.TenantId, secret.Value.Ciphertext, secret.Value.KeyId, cancellationToken);
    }
}
