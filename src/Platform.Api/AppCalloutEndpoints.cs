using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure;
using Platform.Modules.Identity;
using Platform.Modules.NamedCredentials;
using Platform.Modules.Studio;

namespace Platform.Api;

/// <summary>
/// Named Credential callouts for published apps: POST /api/apps/{slug}/callout.
/// The published app's JavaScript (app.js, emitted by StudioPublishBuilder)
/// sends only the credential's API name, an operation and a payload. The
/// server runs the HTTP callout through the callout gateway, which injects
/// the credential's secrets server-side — secrets never reach the browser.
/// <para/>
/// Operation is "METHOD /relative/path" (for example "GET /v1/trips"), or
/// just "/relative/path" (GET). The payload, when present, is sent as the
/// request body. The reply is the provider's status code and body.
/// <para/>
/// Auth: a platform token or a per-app token for this app (same as
/// /api/apps/{slug}/run). The app must belong to the caller's tenant; an
/// app from another tenant is simply not found (404), so its existence
/// is never confirmed. An unknown credential is 404; a refused call
/// (private address, bad URL) is 400; a provider that does not answer
/// in time is 504.
/// </summary>
public static class AppCalloutEndpoints
{
    public static IEndpointRouteBuilder MapAppCalloutEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var services = endpoints.ServiceProvider;
        var login = services.GetService<ILoginService>()
            ?? throw new InvalidOperationException("ILoginService is not registered, so /api/apps/{slug}/callout cannot check tokens.");
        var connectionFactory = services.GetService<ITenantConnectionFactory>()
            ?? throw new InvalidOperationException("ITenantConnectionFactory is not registered, so /api/apps/{slug}/callout cannot scope apps per tenant.");
        var studioStore = services.GetService<IStudioStore>()
            ?? throw new InvalidOperationException("IStudioStore is not registered, so /api/apps/{slug}/callout cannot find the app.");
        var gateway = services.GetService<ICalloutGateway>()
            ?? throw new InvalidOperationException("ICalloutGateway is not registered, so /api/apps/{slug}/callout cannot run a callout.");

        endpoints.MapPost("/api/apps/{slug}/callout", (string slug, HttpRequest request) =>
            CalloutAsync(slug, request, login, connectionFactory, studioStore, gateway));

        return endpoints;
    }

    private static async Task<IResult> CalloutAsync(
        string slug,
        HttpRequest request,
        ILoginService login,
        ITenantConnectionFactory connectionFactory,
        IStudioStore studioStore,
        ICalloutGateway gateway)
    {
        // --- Body: { credentialApiName, operation, payload }.
        string? credentialApiName;
        string? operation;
        JsonElement payload;
        var hasPayload = false;
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body);
            var body = document.RootElement;
            credentialApiName = body.TryGetProperty("credentialApiName", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()
                : null;
            operation = body.TryGetProperty("operation", out var operationElement) && operationElement.ValueKind == JsonValueKind.String
                ? operationElement.GetString()
                : null;
            hasPayload = body.TryGetProperty("payload", out payload);
            if (hasPayload)
            {
                payload = payload.Clone();
            }
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "The request body must be JSON, for example { \"credentialApiName\": \"uber\", \"operation\": \"GET /v1/trips\" }." });
        }

        if (string.IsNullOrWhiteSpace(credentialApiName))
        {
            return Results.BadRequest(new { error = "A credentialApiName is required, for example \"uber\"." });
        }

        if (string.IsNullOrWhiteSpace(operation))
        {
            return Results.BadRequest(new { error = "An operation is required, for example \"GET /v1/trips\"." });
        }

        // --- Caller: platform token or per-app token, nothing else.
        var caller = await AppRunEndpoints.AuthenticateAsync(request, login);
        if (caller is null)
        {
            return Results.Unauthorized();
        }

        // A per-app token only works for the app named in its claim.
        if (caller.AppSlug is not null && !caller.AppSlug.Equals(slug, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Json(
                new { error = "This app token is for a different app." },
                statusCode: StatusCodes.Status403Forbidden);
        }

        // --- Tenant: the app must belong to the caller's tenant.
        try
        {
            var tenant = new TenantContext(caller.TenantId, caller.UserId, caller.Audience);
            await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant);
            var app = await studioStore.GetAppBySlugAsync(connection, caller.TenantId, slug);
            await connection.CommitAsync();
            if (app is null)
            {
                return Results.NotFound(new { error = $"No app '{slug}'." });
            }
        }
        catch (InvalidOperationException)
        {
            return Results.NotFound(new { error = $"No app '{slug}'." });
        }

        // --- Operation: "METHOD /path" or just "/path" (GET).
        var method = "GET";
        var relativePath = operation.Trim();
        var space = relativePath.IndexOf(' ');
        if (space > 0)
        {
            method = relativePath[..space].Trim().ToUpperInvariant();
            relativePath = relativePath[(space + 1)..].Trim();
        }

        string? bodyText = null;
        string? contentType = null;
        if (hasPayload && payload.ValueKind != JsonValueKind.Null && payload.ValueKind != JsonValueKind.Undefined)
        {
            if (payload.ValueKind == JsonValueKind.String)
            {
                bodyText = payload.GetString();
            }
            else
            {
                bodyText = payload.GetRawText();
                contentType = "application/json";
            }
        }

        // --- Run it server-side. Secrets are injected by the gateway;
        // the browser never sees them.
        CalloutResult result;
        try
        {
            var tenant = new TenantContext(caller.TenantId, caller.UserId, caller.Audience);
            result = await gateway.CallAsync(tenant, credentialApiName, method, relativePath, bodyText, contentType);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("was not found", StringComparison.OrdinalIgnoreCase))
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (HttpRequestException ex)
        {
            return Results.Json(
                new { error = $"The outside service could not be reached: {ex.Message}" },
                statusCode: StatusCodes.Status502BadGateway);
        }
        catch (OperationCanceledException)
        {
            return Results.Json(
                new { error = "The outside service did not answer in time." },
                statusCode: StatusCodes.Status504GatewayTimeout);
        }

        return Results.Ok(new
        {
            ok = true,
            statusCode = result.StatusCode,
            contentType = result.ContentType,
            body = result.Body,
        });
    }
}
