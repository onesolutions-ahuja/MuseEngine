using System.Text.Json;
using AppRunner;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure;
using Platform.Modules.Identity;
using Platform.Modules.Studio;

namespace Platform.Api;

/// <summary>
/// Runs a generated C# handler on the server: POST /api/apps/{slug}/run
/// with { method, args }, where method is "<c>ClassName.Event</c>", for
/// example "HomePage.OnLoad" or "PayButtonComponent.OnClick".
///
/// Who may call it: a valid platform token (the main login, audience
/// "platform") OR a per-app token (audience "app", carrying tenant_id,
/// user_id and app_slug, expiring per the app's lifetime). Both go
/// through the login service, so a logout revokes the platform token —
/// and the app tokens issued from it. A per-app token only works for
/// the app named in its app_slug claim. The app must belong to the
/// caller's tenant — apps are looked up tenant-scoped
/// (IStudioStore.GetAppBySlugAsync), so an app from another tenant is
/// simply not found.
///
/// What may run: only a method on the allowlist — a public event method
/// the C# converter actually emitted for this app (AppBundleRegistry
/// derives it from the loaded assembly). Anything else is a 400, never
/// an arbitrary method call. Handlers run with a 10-second limit; a
/// timeout is a 504, a handler exception is a 500, and neither can crash
/// the host.
///
/// Wiring (Program.cs): the API needs two lines —
/// <code>
/// builder.Services.AddSingleton&lt;AppRunner.AppBundleRegistry&gt;();
/// app.MapAppRunEndpoints(builder.Configuration);
/// </code>
/// The registry registration is optional: when it is missing the
/// endpoint creates its own registry. The MapAppRunEndpoints call is
/// required — without it the route does not exist.
/// </summary>
public static class AppRunEndpoints
{
    /// <summary>Audience of a per-app token (IPlatformTokenService.AppAudience).</summary>
    public const string AppAudience = "app";

    /// <summary>How long a generated handler may run before the call times out.</summary>
    public static readonly TimeSpan HandlerTimeout = AppBundleRegistry.HandlerTimeout;

    public static IEndpointRouteBuilder MapAppRunEndpoints(this IEndpointRouteBuilder endpoints, IConfiguration configuration)
    {
        var services = endpoints.ServiceProvider;
        var login = services.GetService<ILoginService>()
            ?? throw new InvalidOperationException("ILoginService is not registered, so /api/apps/{slug}/run cannot check tokens.");
        var connectionFactory = services.GetService<ITenantConnectionFactory>()
            ?? throw new InvalidOperationException("ITenantConnectionFactory is not registered, so /api/apps/{slug}/run cannot scope apps per tenant.");
        var studioStore = services.GetService<IStudioStore>()
            ?? throw new InvalidOperationException("IStudioStore is not registered, so /api/apps/{slug}/run cannot find the app.");
        var registry = services.GetService<AppBundleRegistry>() ?? new AppBundleRegistry();
        var bundleStore = services.GetService<AppBundleStore>() ?? new AppBundleStore();

        var rootPath = PublishedAppEndpoints.ResolveRootPath(configuration);

        endpoints.MapPost("/api/apps/{slug}/run", (string slug, HttpRequest request) =>
            RunAsync(rootPath, slug, request, login, connectionFactory, studioStore, registry, bundleStore));

        return endpoints;
    }

    private static async Task<IResult> RunAsync(
        string rootPath,
        string slug,
        HttpRequest request,
        ILoginService login,
        ITenantConnectionFactory connectionFactory,
        IStudioStore studioStore,
        AppBundleRegistry registry,
        AppBundleStore bundleStore)
    {
        // --- Body: { method, args }. Handlers take no arguments, so
        // args must be an object (or absent); anything else is a 400.
        string? method;
        Dictionary<string, JsonElement>? args;
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body);
            var body = document.RootElement;
            method = body.TryGetProperty("method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String
                ? methodElement.GetString()
                : null;
            args = null;
            if (body.TryGetProperty("args", out var argsElement))
            {
                if (argsElement.ValueKind != JsonValueKind.Object)
                {
                    return Results.BadRequest(new { error = "args must be an object." });
                }

                args = argsElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
            }
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "The request body must be JSON with a method, for example { \"method\": \"HomePage.OnLoad\" }." });
        }

        if (string.IsNullOrWhiteSpace(method))
        {
            return Results.BadRequest(new { error = "A method is required, for example \"HomePage.OnLoad\"." });
        }

        // --- Caller: platform token or per-app token, nothing else.
        var caller = await AuthenticateAsync(request, login);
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

        // --- Tenant: the app must belong to the caller's tenant. The
        // lookup is tenant-scoped, so an app from another tenant is
        // simply not found (404) — its existence is never confirmed.
        StudioApp? app;
        try
        {
            var tenant = new TenantContext(caller.TenantId, caller.UserId, caller.Audience);
            await using var connection = await connectionFactory.CreateTenantConnectionAsync(tenant);
            app = await studioStore.GetAppBySlugAsync(connection, caller.TenantId, slug);
            await connection.CommitAsync();
        }
        catch (InvalidOperationException)
        {
            return Results.NotFound(new { error = $"No app '{slug}'." });
        }

        if (app is null)
        {
            return Results.NotFound(new { error = $"No app '{slug}'." });
        }

        // --- Bundle: always load the live version, so a run uses what
        // is live right now (Load is a no-op when it is already loaded).
        var bundle = bundleStore.LoadLiveVersion(rootPath, slug);
        if (bundle is null)
        {
            return Results.NotFound(new { error = $"App '{slug}' has not been published yet." });
        }

        try
        {
            registry.Load(bundle);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(
                new { error = $"App '{slug}' could not be loaded: {ex.Message}" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        // --- Run, and map the outcome to the status the caller sees.
        var result = await registry.RunHandlerAsync(slug, method, args, HandlerTimeout);
        return result.ErrorKind switch
        {
            AppBundleRegistry.RunHandlerError.None => Results.Ok(new
            {
                ok = true,
                method,
                app = slug,
                version = bundle.Version,
                result = result.Result,
            }),
            AppBundleRegistry.RunHandlerError.UnknownApp => Results.NotFound(new { error = result.Error }),
            AppBundleRegistry.RunHandlerError.NoAssembly => Results.Json(
                new { error = result.Error },
                statusCode: StatusCodes.Status503ServiceUnavailable),
            AppBundleRegistry.RunHandlerError.UnknownMethod => Results.BadRequest(new { error = result.Error }),
            AppBundleRegistry.RunHandlerError.BadArguments => Results.BadRequest(new { error = result.Error }),
            AppBundleRegistry.RunHandlerError.Timeout => Results.Json(
                new { error = result.Error },
                statusCode: StatusCodes.Status504GatewayTimeout),
            AppBundleRegistry.RunHandlerError.HandlerError => Results.Json(
                new { error = result.Error },
                statusCode: StatusCodes.Status500InternalServerError),
            _ => Results.Json(
                new { error = result.Error ?? "The handler could not run." },
                statusCode: StatusCodes.Status500InternalServerError),
        };
    }

    /// <summary>
    /// Who is calling: tenant, user, audience, and — for a per-app
    /// token — the app the token is for. Null when the request has no
    /// valid token of either kind.
    /// </summary>
    internal sealed record Caller(Guid TenantId, Guid UserId, string Audience, string? AppSlug);

    /// <summary>
    /// Checks the Bearer token. A platform token goes through the login
    /// service (signature, expiry, audience "platform", revocation). A
    /// per-app token goes through the login service too
    /// (ValidateAppTokenAsync: signature, expiry, audience "app", and
    /// the parent platform token not revoked by a logout). The login
    /// service only accepts platform tokens in ValidateTokenAsync, so
    /// the two checks are tried in order.
    /// </summary>
    internal static async Task<Caller?> AuthenticateAsync(
        HttpRequest request,
        ILoginService login,
        CancellationToken cancellationToken = default)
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

        var token = header[prefix.Length..].Trim();
        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        var platformClaims = await login.ValidateTokenAsync(token, cancellationToken);
        if (platformClaims is not null)
        {
            return new Caller(platformClaims.TenantId, platformClaims.UserId, platformClaims.Audience, null);
        }

        var appClaims = await login.ValidateAppTokenAsync(token, cancellationToken);
        if (appClaims is null)
        {
            return null;
        }

        return new Caller(appClaims.TenantId, appClaims.UserId, AppAudience, appClaims.AppSlug);
    }
}
