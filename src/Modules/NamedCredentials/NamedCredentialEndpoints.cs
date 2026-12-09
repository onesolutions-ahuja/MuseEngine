using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Platform.Infrastructure;
using Platform.Modules.Identity;
using Platform.Modules.Security;

namespace Platform.Modules.NamedCredentials;

/// <summary>
/// Module 8 endpoints: Named Credentials management, secrets, OAuth
/// and a test callout. Every call needs a platform token (the same
/// token login returns); the tenant and user always come from that
/// token, never from the request body.
/// <para/>
/// Management calls need the <c>manage_credentials</c> system
/// permission — except for the first-admin bootstrap: until anyone
/// in the tenant holds manage_credentials, only the tenant
/// superadmin (auto-created with the tenant) may manage
/// credentials, because there is nobody who could hold the
/// permission yet. Any other signed-in user is refused. As soon as
/// someone holds it, only holders get through. This matches the
/// Module 4 security bootstrap (manage_users) and Module 2
/// (manage_objects).
/// <para/>
/// Secrets are never returned: the secrets endpoints only ever list
/// secret <i>names</i>. A secret value is written by name and read
/// only by server-side code (the callout gateway, the OAuth exchange).
/// </summary>
public static class NamedCredentialEndpoints
{
    public static IEndpointRouteBuilder MapNamedCredentialEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var credentials = endpoints.MapGroup("/api/named-credentials");

        credentials.MapGet("/", async (HttpRequest request, ICredentialService credentialService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsCredentialAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage Named Credentials." }, statusCode: StatusCodes.Status403Forbidden);
                }
                var list = await credentialService.ListCredentialsAsync(tenant);
                return Results.Ok(list.Select(c => ToCredentialJson(c)));
            }));

        credentials.MapPost("/", async (HttpRequest request, CreateCredentialRequest body, ICredentialService credentialService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsCredentialAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage Named Credentials." }, statusCode: StatusCodes.Status403Forbidden);
                }
                if (body is null || string.IsNullOrWhiteSpace(body.Label) || string.IsNullOrWhiteSpace(body.AuthType) || string.IsNullOrWhiteSpace(body.EndpointUrl))
                {
                    return Results.BadRequest(new { error = "Label, AuthType and EndpointUrl are required." });
                }
                var created = await credentialService.CreateCredentialAsync(tenant, body.Label, body.AuthType, body.EndpointUrl,
                    body.TokenUrl, body.AuthorizationUrl, body.Scopes, body.ApiKeyHeader);
                return Results.Created($"/api/named-credentials/{created.ApiName}", ToCredentialJson(created));
            }));

        credentials.MapGet("/{apiName}", async (HttpRequest request, string apiName, ICredentialService credentialService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsCredentialAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage Named Credentials." }, statusCode: StatusCodes.Status403Forbidden);
                }
                var credential = await credentialService.GetCredentialAsync(tenant, apiName);
                var secrets = await credentialService.ListSecretNamesAsync(tenant, apiName);
                return Results.Ok(ToCredentialJson(credential, secrets));
            }));

        credentials.MapPut("/{apiName}", async (HttpRequest request, string apiName, UpdateCredentialRequest body, ICredentialService credentialService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsCredentialAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage Named Credentials." }, statusCode: StatusCodes.Status403Forbidden);
                }
                if (body is null || string.IsNullOrWhiteSpace(body.Label) || string.IsNullOrWhiteSpace(body.EndpointUrl))
                {
                    return Results.BadRequest(new { error = "Label and EndpointUrl are required." });
                }
                var updated = await credentialService.UpdateCredentialAsync(tenant, apiName, body.Label, body.EndpointUrl,
                    body.TokenUrl, body.AuthorizationUrl, body.Scopes, body.ApiKeyHeader);
                return Results.Ok(ToCredentialJson(updated));
            }));

        credentials.MapDelete("/{apiName}", async (HttpRequest request, string apiName, ICredentialService credentialService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsCredentialAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage Named Credentials." }, statusCode: StatusCodes.Status403Forbidden);
                }
                await credentialService.DeleteCredentialAsync(tenant, apiName);
                return Results.Ok(new { deleted = true });
            }));

        credentials.MapGet("/{apiName}/secrets", async (HttpRequest request, string apiName, ICredentialService credentialService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsCredentialAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage Named Credentials." }, statusCode: StatusCodes.Status403Forbidden);
                }
                var secrets = await credentialService.ListSecretNamesAsync(tenant, apiName);
                return Results.Ok(secrets.Select(s => new { name = s.Name, keyId = s.KeyId, updatedAt = s.UpdatedAt }));
            }));

        credentials.MapPost("/{apiName}/secrets", async (HttpRequest request, string apiName, SetSecretRequest body, ICredentialService credentialService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsCredentialAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage Named Credentials." }, statusCode: StatusCodes.Status403Forbidden);
                }
                if (body is null || string.IsNullOrWhiteSpace(body.Name) || string.IsNullOrWhiteSpace(body.Value))
                {
                    return Results.BadRequest(new { error = "Name and Value are required." });
                }
                await credentialService.SetSecretAsync(tenant, apiName, body.Name, body.Value);
                return Results.Ok(new { saved = true, name = body.Name.Trim() });
            }));

        credentials.MapDelete("/{apiName}/secrets/{name}", async (HttpRequest request, string apiName, string name, ICredentialService credentialService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsCredentialAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage Named Credentials." }, statusCode: StatusCodes.Status403Forbidden);
                }
                await credentialService.DeleteSecretAsync(tenant, apiName, name);
                return Results.Ok(new { deleted = true });
            }));

        credentials.MapGet("/{apiName}/usage", async (HttpRequest request, string apiName, ICredentialService credentialService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsCredentialAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage Named Credentials." }, statusCode: StatusCodes.Status403Forbidden);
                }
                var usage = await credentialService.GetCredentialUsageAsync(tenant, apiName);
                return Results.Ok(usage.Select(u => new
                {
                    consumerType = u.ConsumerType,
                    consumerId = u.ConsumerId,
                    consumerVersion = u.ConsumerVersion,
                    consumerLabel = u.ConsumerLabel,
                }));
            }));

        credentials.MapPost("/{apiName}/usage", async (HttpRequest request, string apiName, RecordUsageRequest body, ICredentialService credentialService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsCredentialAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage Named Credentials." }, statusCode: StatusCodes.Status403Forbidden);
                }
                if (body is null || string.IsNullOrWhiteSpace(body.ConsumerType) || string.IsNullOrWhiteSpace(body.ConsumerLabel))
                {
                    return Results.BadRequest(new { error = "ConsumerType and ConsumerLabel are required." });
                }
                await credentialService.RecordUsageAsync(tenant, body.ConsumerType, body.ConsumerId, body.ConsumerVersion, body.ConsumerLabel, apiName);
                return Results.Ok(new { recorded = true });
            }));

        credentials.MapPost("/{apiName}/oauth/begin", async (HttpRequest request, string apiName, OAuthBeginRequest body, ICredentialService credentialService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsCredentialAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage Named Credentials." }, statusCode: StatusCodes.Status403Forbidden);
                }
                if (body is null || string.IsNullOrWhiteSpace(body.RedirectUri))
                {
                    return Results.BadRequest(new { error = "RedirectUri is required." });
                }
                var (authorizationUrl, state) = await credentialService.BeginOAuthAsync(tenant, apiName, body.RedirectUri);
                return Results.Ok(new { authorizationUrl, state });
            }));

        credentials.MapPost("/{apiName}/oauth/complete", async (HttpRequest request, string apiName, OAuthCompleteRequest body, ICredentialService credentialService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsCredentialAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage Named Credentials." }, statusCode: StatusCodes.Status403Forbidden);
                }
                if (body is null || string.IsNullOrWhiteSpace(body.State) || string.IsNullOrWhiteSpace(body.Code) || string.IsNullOrWhiteSpace(body.RedirectUri))
                {
                    return Results.BadRequest(new { error = "State, Code and RedirectUri are required." });
                }
                var connected = await credentialService.CompleteOAuthAsync(tenant, body.State, body.Code, body.RedirectUri);
                return connected
                    ? Results.Ok(new { connected = true })
                    : Results.Json(new { error = "The OAuth flow could not be completed. The state may have expired or the provider refused the code." }, statusCode: StatusCodes.Status400BadRequest);
            }));

        credentials.MapPost("/{apiName}/callout", async (HttpRequest request, string apiName, CalloutRequest body, ICalloutGateway gateway, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                // App Studio test call: the same admin gate as
                // management. Published apps do not use this endpoint —
                // App Runner calls ICalloutGateway directly, server-side,
                // with the app token's tenant.
                if (!await IsCredentialAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage Named Credentials." }, statusCode: StatusCodes.Status403Forbidden);
                }
                if (body is null || string.IsNullOrWhiteSpace(body.Method))
                {
                    return Results.BadRequest(new { error = "Method is required." });
                }
                var result = await gateway.CallAsync(tenant, apiName, body.Method, body.Path ?? "/", body.Body, body.ContentType);
                return Results.Ok(new { statusCode = result.StatusCode, contentType = result.ContentType, body = result.Body });
            }));

        return endpoints;
    }

    /// <summary>
    /// Runs a handler with the tenant from the platform token, and
    /// turns the service's errors into the right HTTP status: 401 for
    /// no token, 403 for no permission, 404 for a missing credential,
    /// 409 when something is in use or already exists, 400 for
    /// anything else the caller did wrong, including a blocked callout.
    /// </summary>
    private static async Task<IResult> RunAsync(HttpRequest request, ILoginService login, Func<TenantContext, Task<IResult>> handler)
    {
        var tenant = await AuthenticateAsync(request, login);
        if (tenant is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            return await handler(tenant);
        }
        catch (PermissionDeniedException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (CredentialInUseException ex)
        {
            return Results.Json(new
            {
                error = ex.Message,
                usedBy = ex.UsedBy.Select(u => new
                {
                    consumerType = u.ConsumerType,
                    consumerId = u.ConsumerId,
                    consumerVersion = u.ConsumerVersion,
                    consumerLabel = u.ConsumerLabel,
                }),
            }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (CalloutBlockedException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("was not found", StringComparison.Ordinal))
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status404NotFound);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("already exists", StringComparison.Ordinal))
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    internal static async Task<TenantContext?> AuthenticateAsync(HttpRequest request, ILoginService login)
    {
        if (!request.Headers.TryGetValue("Authorization", out var values))
        {
            return null;
        }

        var header = values.ToString();
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var claims = await login.ValidateTokenAsync(header[prefix.Length..].Trim());
        return claims is null
            ? null
            : new TenantContext(claims.TenantId, claims.UserId, claims.Audience);
    }

    /// <summary>
    /// Credential admin gate: the caller needs manage_credentials —
    /// unless nobody in the tenant holds manage_credentials yet and
    /// the caller is the tenant superadmin (first-admin bootstrap:
    /// the tenant superadmin sets up credentials, because nobody
    /// could hold the permission yet). Any other signed-in user is
    /// refused even while nobody holds it. As soon as someone holds
    /// it, only holders get through. This matches the Module 4
    /// security bootstrap (manage_users) and Module 2
    /// (manage_objects).
    /// </summary>
    private static async Task<bool> IsCredentialAdminAsync(TenantContext tenant, IPermissionService permissions)
    {
        var effective = await permissions.GetEffectivePermissionsAsync(tenant);
        if (effective.HasSystemPermission("manage_credentials"))
        {
            return true;
        }

        return !await permissions.HasAnyManageCredentialsHolderAsync(tenant)
            && await permissions.IsTenantSuperadminAsync(tenant);
    }

    private static object ToCredentialJson(CredentialDefinition definition, IReadOnlyList<CredentialSecretInfo>? secrets = null) => new
    {
        id = definition.Id,
        apiName = definition.ApiName,
        label = definition.Label,
        authType = definition.AuthType,
        endpointUrl = definition.EndpointUrl,
        tokenUrl = definition.TokenUrl,
        authorizationUrl = definition.AuthorizationUrl,
        scopes = definition.Scopes,
        apiKeyHeader = definition.ApiKeyHeader,
        isSystem = definition.IsSystem,
        isDeletable = definition.IsDeletable,
        // Secret values are never returned — only their names.
        secretNames = secrets?.Select(s => s.Name).ToList() ?? [],
        createdAt = definition.CreatedAt,
        updatedAt = definition.UpdatedAt,
    };

    public sealed record CreateCredentialRequest(string? Label, string? AuthType, string? EndpointUrl, string? TokenUrl, string? AuthorizationUrl, string? Scopes, string? ApiKeyHeader);
    public sealed record UpdateCredentialRequest(string? Label, string? EndpointUrl, string? TokenUrl, string? AuthorizationUrl, string? Scopes, string? ApiKeyHeader);
    public sealed record SetSecretRequest(string? Name, string? Value);
    public sealed record RecordUsageRequest(string? ConsumerType, Guid ConsumerId, int ConsumerVersion, string? ConsumerLabel);
    public sealed record OAuthBeginRequest(string? RedirectUri);
    public sealed record OAuthCompleteRequest(string? State, string? Code, string? RedirectUri);
    public sealed record CalloutRequest(string? Method, string? Path, string? Body, string? ContentType);
}
