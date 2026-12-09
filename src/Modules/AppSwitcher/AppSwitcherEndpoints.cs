using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Platform.Infrastructure;
using Platform.Modules.Identity;
using Platform.Modules.Security;

namespace Platform.Modules.AppSwitcher;

/// <summary>
/// Module 7 endpoints. Every call needs a platform token (the same
/// token login returns); the tenant and user always come from that
/// token, never from the request body. An app the user may not open
/// is answered with 404, exactly like an app that does not exist —
/// the list endpoint is the only place that reveals which apps
/// exist, and it only ever lists openable ones.
/// </summary>
public static class AppSwitcherEndpoints
{
    public static IEndpointRouteBuilder MapAppSwitcherEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var apps = endpoints.MapGroup("/api/apps");

        apps.MapGet("", async (HttpRequest request, IAppSwitcherService switcher, ILoginService login) =>
        {
            var tenant = await AuthenticateAsync(request, login);
            if (tenant is null)
            {
                return Results.Unauthorized();
            }

            var list = await switcher.ListAppsAsync(tenant);
            return Results.Ok(list.Select(a => new
            {
                id = a.Id,
                slug = a.Slug,
                label = a.Label,
                description = a.Description,
                source = a.Source,
                landingPage = a.LandingPage,
                url = a.Url,
                isLandingApp = a.IsLandingApp,
            }));
        });

        apps.MapGet("/landing", async (HttpRequest request, IAppSwitcherService switcher, ILoginService login) =>
        {
            var tenant = await AuthenticateAsync(request, login);
            if (tenant is null)
            {
                return Results.Unauthorized();
            }

            // No landing app — or a landing app that can no longer be
            // opened — means the setup page, not an error.
            var landing = await switcher.GetLandingAppAsync(tenant);
            return Results.Ok(new
            {
                landingApp = landing is null
                    ? null
                    : new { appId = landing.AppId, slug = landing.Slug, label = landing.Label, url = landing.Url, landingPage = landing.LandingPage },
                fallback = "setup",
                setupUrl = "/setup",
            });
        });

        apps.MapGet("/{appId:guid}", async (HttpRequest request, Guid appId, IAppSwitcherService switcher, ILoginService login) =>
        {
            var tenant = await AuthenticateAsync(request, login);
            if (tenant is null)
            {
                return Results.Unauthorized();
            }

            var target = await switcher.GetLaunchTargetAsync(tenant, appId);
            return target is null
                ? Results.NotFound(new { error = "App not found." })
                : Results.Ok(new { appId = target.AppId, slug = target.Slug, label = target.Label, url = target.Url, landingPage = target.LandingPage });
        });

        apps.MapGet("/{appId:guid}/launch", async (HttpRequest request, Guid appId, IAppSwitcherService switcher, ILoginService login) =>
        {
            var tenant = await AuthenticateAsync(request, login);
            if (tenant is null)
            {
                return Results.Unauthorized();
            }

            var target = await switcher.GetLaunchTargetAsync(tenant, appId);
            return target is null
                ? Results.NotFound(new { error = "App not found." })
                : Results.Ok(new { appId = target.AppId, slug = target.Slug, label = target.Label, url = target.Url, landingPage = target.LandingPage });
        });

        // User Management sets another user's landing app. This lives
        // under /api/security with the other user-management calls,
        // even though the work is the switcher's: setting it is a
        // User Management action, reading it on login is the
        // switcher's.
        endpoints.MapPut("/api/security/users/{userId:guid}/landing-app", async (
            HttpRequest request, Guid userId, LandingAppRequest body,
            IAppSwitcherService switcher, IPermissionService permissions, ILoginService login) =>
        {
            var tenant = await RequireAdminAsync(request, permissions, login);
            if (tenant is null)
            {
                return Results.Json(new { error = "You do not have permission to manage users." }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (body is null)
            {
                return Results.BadRequest(new { error = "Landing app is required." });
            }

            if (body.LandingAppId.HasValue && !await switcher.AppExistsAsync(tenant, body.LandingAppId.Value))
            {
                return Results.NotFound(new { error = "App not found in this tenant." });
            }

            try
            {
                await switcher.SetLandingAppForUserAsync(tenant, userId, body.LandingAppId);
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("User not found", StringComparison.Ordinal))
            {
                return Results.NotFound(new { error = "User not found in this tenant." });
            }

            return Results.Ok(new { landingAppId = body.LandingAppId });
        });

        return endpoints;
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
    /// Admin gate, mirroring SecurityEndpoints.RequireAdminAsync: the
    /// caller needs manage_users — unless nobody in the tenant holds
    /// it yet and the caller is the tenant superadmin (first-admin
    /// bootstrap). Any other signed-in user is refused even while
    /// nobody holds it.
    /// </summary>
    internal static async Task<TenantContext?> RequireAdminAsync(HttpRequest request, IPermissionService permissions, ILoginService login)
    {
        var tenant = await AuthenticateAsync(request, login);
        if (tenant is null)
        {
            return null;
        }

        var effective = await permissions.GetEffectivePermissionsAsync(tenant);
        if (effective.HasSystemPermission("manage_users"))
        {
            return tenant;
        }

        if (!await permissions.HasAnyManageUsersHolderAsync(tenant)
            && await permissions.IsTenantSuperadminAsync(tenant))
        {
            return tenant;
        }

        return null;
    }

    public sealed record LandingAppRequest(Guid? LandingAppId);
}
