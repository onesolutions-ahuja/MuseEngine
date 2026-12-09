using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Platform.Infrastructure;
using Platform.Modules.Identity;
using Platform.Modules.Security;

namespace Platform.Modules.Store;

/// <summary>
/// Module 5 endpoints: the App Store and the tenant app registry.
/// Every call needs a platform token (the same token login returns);
/// the tenant and user always come from that token, never from the
/// request body.
/// <para/>
/// Publish Global and unlist need the <c>manage_store</c> system
/// permission; install and saving or deleting app versions need
/// <c>manage_apps</c>. Both use the Module 4 first-admin bootstrap:
/// until anyone in the tenant holds the permission, only the tenant
/// superadmin may do it, so the first admin can be set up. Any other
/// signed-in user is refused. Listing packages and apps needs
/// only a valid token.
/// </summary>
public static class StoreEndpoints
{
    public static IEndpointRouteBuilder MapStoreEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var store = endpoints.MapGroup("/api/store");

        store.MapGet("/packages", async (HttpRequest request, IStoreService storeService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var packages = await storeService.ListPackagesAsync(tenant);
                return Results.Ok(packages.Select(ToPackageJson));
            }));

        store.MapGet("/packages/{packageId:guid}", async (HttpRequest request, Guid packageId, IStoreService storeService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var detail = await storeService.GetPackageAsync(tenant, packageId);
                return Results.Ok(new
                {
                    package = ToPackageJson(detail.Package),
                    versions = detail.Versions.Select(v => new
                    {
                        id = v.Id,
                        versionNo = v.VersionNo,
                        createdBy = v.CreatedBy,
                        createdAt = v.CreatedAt,
                    }),
                });
            }));

        store.MapPost("/packages", async (HttpRequest request, PublishPackageRequest body, IStoreService storeService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (body is null
                    || string.IsNullOrWhiteSpace(body.Name)
                    || string.IsNullOrWhiteSpace(body.Label)
                    || body.Definition.ValueKind != JsonValueKind.Object)
                {
                    return Results.BadRequest(new { error = "Name, Label and a definition object are required." });
                }
                var (packageId, versionNo) = await storeService.PublishGlobalAsync(
                    tenant, body.Name, body.Label, body.Description ?? "", body.Definition);
                return Results.Created($"/api/store/packages/{packageId}",
                    new { packageId, versionNo });
            }));

        store.MapPost("/packages/{packageId:guid}/unlist", async (HttpRequest request, Guid packageId, IStoreService storeService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                await storeService.UnlistPackageAsync(tenant, packageId);
                return Results.Ok(new { unlisted = true });
            }));

        store.MapPost("/packages/{packageId:guid}/install", async (HttpRequest request, Guid packageId, InstallPackageRequest? body, IStoreService storeService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var result = await storeService.InstallAsync(tenant, packageId, body?.VersionNo);
                return Results.Ok(new
                {
                    app = ToAppJson(result.App),
                    installedVersionNo = result.InstalledVersion.VersionNo,
                    isNewApp = result.IsNewApp,
                    objectsUpserted = result.ObjectsUpserted,
                    fieldsUpserted = result.FieldsUpserted,
                    recordsUpserted = result.RecordsUpserted,
                    recordsUpdated = result.RecordsUpdated,
                });
            }));

        store.MapGet("/apps", async (HttpRequest request, IStoreService storeService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var apps = await storeService.ListTenantAppsAsync(tenant);
                return Results.Ok(apps.Select(ToAppJson));
            }));

        store.MapGet("/apps/{appId:guid}/versions", async (HttpRequest request, Guid appId, IStoreService storeService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var versions = await storeService.GetAppVersionsAsync(tenant, appId);
                return Results.Ok(versions.Select(v => new
                {
                    id = v.Id,
                    versionNo = v.VersionNo,
                    isProtected = v.IsProtected,
                    createdBy = v.CreatedBy,
                    createdAt = v.CreatedAt,
                }));
            }));

        store.MapPost("/apps/{appId:guid}/versions", async (HttpRequest request, Guid appId, SaveVersionRequest body, IStoreService storeService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (body is null || body.Definition.ValueKind != JsonValueKind.Object)
                {
                    return Results.BadRequest(new { error = "A definition object is required." });
                }
                var version = await storeService.SaveEditedVersionAsync(tenant, appId, body.Definition);
                return Results.Created($"/api/store/apps/{appId}/versions/{version.VersionNo}",
                    new { id = version.Id, versionNo = version.VersionNo, isProtected = version.IsProtected });
            }));

        store.MapDelete("/apps/{appId:guid}/versions/{versionNo:int}", async (HttpRequest request, Guid appId, int versionNo, IStoreService storeService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                await storeService.DeleteAppVersionAsync(tenant, appId, versionNo);
                return Results.Ok(new { deleted = true });
            }));

        return endpoints;
    }

    /// <summary>
    /// Runs a handler with the tenant from the platform token, and
    /// turns the service's errors into the right HTTP status: 401 for
    /// no token, 403 for no permission, 404 for a missing package or
    /// app, 409 when something is protected or already exists, 400
    /// for anything else the caller did wrong.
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
        catch (StoreConflictException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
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

    private static object ToPackageJson(StorePackage package) => new
    {
        id = package.Id,
        name = package.Name,
        label = package.Label,
        description = package.Description,
        publisherTenantId = package.PublisherTenantId,
        publisherName = package.PublisherName,
        isListed = package.IsListed,
        createdAt = package.CreatedAt,
    };

    private static object ToAppJson(TenantApp app) => new
    {
        id = app.Id,
        name = app.Name,
        label = app.Label,
        publisherTenantId = app.PublisherTenantId,
        sourcePackageId = app.SourcePackageId,
        sourcePackageVersion = app.SourcePackageVersion,
        isLive = app.IsLive,
        landingPage = app.LandingPage,
        tokenLifetimeSeconds = app.TokenLifetimeSeconds,
        createdAt = app.CreatedAt,
    };

    public sealed record PublishPackageRequest(string? Name, string? Label, string? Description, JsonElement Definition);
    public sealed record InstallPackageRequest(int? VersionNo);
    public sealed record SaveVersionRequest(JsonElement Definition);
}
