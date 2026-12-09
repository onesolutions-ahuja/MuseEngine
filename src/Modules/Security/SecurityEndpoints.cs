using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Platform.Infrastructure;
using Platform.Modules.Identity;

namespace Platform.Modules.Security;

/// <summary>
/// Module 4 endpoints. Every call needs a platform token (the same
/// token login returns); the tenant and user always come from that
/// token, never from the request body. Admin calls also need the
/// <c>manage_users</c> system permission — except for the first-admin
/// bootstrap: until anyone in the tenant holds manage_users, only
/// the tenant superadmin (auto-created with the tenant) may create
/// the first base profile and grant themself manage_users. Any other
/// signed-in user is refused, so a second user cannot make themself
/// admin. As soon as one holder exists, that path closes.
/// </summary>
public static class SecurityEndpoints
{
    public static IEndpointRouteBuilder MapSecurityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var security = endpoints.MapGroup("/api/security");

        security.MapGet("/me/permissions", async (HttpRequest request, IPermissionService permissions, ILoginService login) =>
        {
            var tenant = await AuthenticateAsync(request, login);
            if (tenant is null)
            {
                return Results.Unauthorized();
            }

            // One call, platform AND app permissions together, no
            // duplicates — this is the call App Studio and App Runner
            // use instead of asking for each permission separately.
            var effective = await permissions.GetEffectivePermissionsAsync(tenant);
            return Results.Ok(new
            {
                tenantId = effective.TenantId,
                userId = effective.UserId,
                version = effective.Version,
                objects = effective.Objects.ToDictionary(
                    kv => kv.Key,
                    kv => new
                    {
                        read = kv.Value.CanRead,
                        create = kv.Value.CanCreate,
                        edit = kv.Value.CanEdit,
                        delete = kv.Value.CanDelete,
                        viewAll = kv.Value.ViewAll,
                        modifyAll = kv.Value.ModifyAll,
                    }),
                fields = effective.Fields.ToDictionary(
                    kv => kv.Key.ObjectApiName + "." + kv.Key.FieldApiName,
                    kv => new { read = kv.Value.CanRead, edit = kv.Value.CanEdit }),
                system = effective.SystemPermissions.OrderBy(p => p),
                apps = effective.AppPermissions.ToDictionary(
                    kv => kv.Key.ToString(),
                    kv => kv.Value.OrderBy(p => p)),
            });
        });

        security.MapGet("/me/landing-app", async (HttpRequest request, IPermissionService permissions, ILoginService login) =>
        {
            var tenant = await AuthenticateAsync(request, login);
            if (tenant is null)
            {
                return Results.Unauthorized();
            }

            var appId = await permissions.GetLandingAppIdAsync(tenant);
            return Results.Ok(new { landingAppId = appId });
        });

        security.MapPut("/me/landing-app", async (HttpRequest request, LandingAppRequest body, IPermissionService permissions, ILoginService login) =>
        {
            var tenant = await AuthenticateAsync(request, login);
            if (tenant is null)
            {
                return Results.Unauthorized();
            }

            await permissions.SetLandingAppIdAsync(tenant, body?.LandingAppId);
            return Results.Ok(new { landingAppId = body?.LandingAppId });
        });

        security.MapGet("/roles", async (HttpRequest request, IPermissionService permissions, ILoginService login) =>
        {
            var tenant = await AuthenticateAsync(request, login);
            if (tenant is null)
            {
                return Results.Unauthorized();
            }

            var roles = await permissions.GetRolesAsync(tenant);
            return Results.Ok(roles.Select(r => new { id = r.Id, parentRoleId = r.ParentRoleId, name = r.Name, description = r.Description }));
        });

        security.MapPost("/roles", async (HttpRequest request, CreateRoleRequest body, IPermissionService permissions, ILoginService login) =>
        {
            var tenant = await RequireAdminAsync(request, permissions, login);
            if (tenant is null)
            {
                return Results.Json(new { error = "You do not have permission to manage users." }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (body is null || string.IsNullOrWhiteSpace(body.Name))
            {
                return Results.BadRequest(new { error = "Name is required." });
            }

            var roleId = await permissions.CreateRoleAsync(tenant, body.ParentRoleId, body.Name, body.Description ?? "");
            return Results.Created($"/api/security/roles/{roleId}", new { id = roleId });
        });

        security.MapPost("/permission-sets", async (HttpRequest request, CreatePermissionSetRequest body, IPermissionService permissions, ILoginService login) =>
        {
            var tenant = await RequireAdminAsync(request, permissions, login);
            if (tenant is null)
            {
                return Results.Json(new { error = "You do not have permission to manage users." }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (body is null || string.IsNullOrWhiteSpace(body.Name))
            {
                return Results.BadRequest(new { error = "Name is required." });
            }

            var setId = await permissions.CreatePermissionSetAsync(tenant, body.Name, body.Description ?? "", body.IsBaseProfile);
            return Results.Created($"/api/security/permission-sets/{setId}", new { id = setId });
        });

        security.MapPost("/permission-sets/{permissionSetId:guid}/assign", async (HttpRequest request, Guid permissionSetId, AssignRequest body, IPermissionService permissions, ILoginService login) =>
        {
            var tenant = await RequireAdminAsync(request, permissions, login);
            if (tenant is null)
            {
                return Results.Json(new { error = "You do not have permission to manage users." }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (body is null || body.UserId == Guid.Empty)
            {
                return Results.BadRequest(new { error = "UserId is required." });
            }

            await permissions.AssignPermissionSetAsync(tenant, body.UserId, permissionSetId);
            return Results.Ok(new { assigned = true });
        });

        security.MapPut("/permission-sets/{permissionSetId:guid}/objects/{objectApiName}", async (HttpRequest request, Guid permissionSetId, string objectApiName, ObjectPermissionsRequest body, IPermissionService permissions, ILoginService login) =>
        {
            var tenant = await RequireAdminAsync(request, permissions, login);
            if (tenant is null)
            {
                return Results.Json(new { error = "You do not have permission to manage users." }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (body is null)
            {
                return Results.BadRequest(new { error = "Permissions are required." });
            }

            await permissions.SetObjectPermissionsAsync(tenant, permissionSetId, objectApiName,
                new ObjectPermissions(body.Read, body.Create, body.Edit, body.Delete, body.ViewAll, body.ModifyAll));
            return Results.Ok(new { saved = true });
        });

        security.MapPut("/permission-sets/{permissionSetId:guid}/objects/{objectApiName}/fields/{fieldApiName}", async (HttpRequest request, Guid permissionSetId, string objectApiName, string fieldApiName, FieldPermissionsRequest body, IPermissionService permissions, ILoginService login) =>
        {
            var tenant = await RequireAdminAsync(request, permissions, login);
            if (tenant is null)
            {
                return Results.Json(new { error = "You do not have permission to manage users." }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (body is null)
            {
                return Results.BadRequest(new { error = "Permissions are required." });
            }

            await permissions.SetFieldPermissionsAsync(tenant, permissionSetId, objectApiName, fieldApiName,
                new FieldPermissions(body.Read, body.Edit));
            return Results.Ok(new { saved = true });
        });

        security.MapPut("/permission-sets/{permissionSetId:guid}/system/{systemPermission}", async (HttpRequest request, Guid permissionSetId, string systemPermission, GrantedRequest body, IPermissionService permissions, ILoginService login) =>
        {
            var tenant = await RequireAdminAsync(request, permissions, login);
            if (tenant is null)
            {
                return Results.Json(new { error = "You do not have permission to manage users." }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (body is null)
            {
                return Results.BadRequest(new { error = "Granted is required." });
            }

            await permissions.SetSystemPermissionAsync(tenant, permissionSetId, systemPermission, body.Granted);
            return Results.Ok(new { saved = true });
        });

        security.MapPut("/permission-sets/{permissionSetId:guid}/apps/{appId:guid}/{permissionName}", async (HttpRequest request, Guid permissionSetId, Guid appId, string permissionName, GrantedRequest body, IPermissionService permissions, ILoginService login) =>
        {
            var tenant = await RequireAdminAsync(request, permissions, login);
            if (tenant is null)
            {
                return Results.Json(new { error = "You do not have permission to manage users." }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (body is null)
            {
                return Results.BadRequest(new { error = "Granted is required." });
            }

            await permissions.SetAppPermissionAsync(tenant, permissionSetId, appId, permissionName, body.Granted);
            return Results.Ok(new { saved = true });
        });

        security.MapPut("/users/{userId:guid}/role", async (HttpRequest request, Guid userId, SetRoleRequest body, IPermissionService permissions, ILoginService login) =>
        {
            var tenant = await RequireAdminAsync(request, permissions, login);
            if (tenant is null)
            {
                return Results.Json(new { error = "You do not have permission to manage users." }, statusCode: StatusCodes.Status403Forbidden);
            }

            await permissions.SetUserRoleAsync(tenant, userId, body?.RoleId);
            return Results.Ok(new { saved = true });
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
    /// Admin gate: the caller needs manage_users — unless nobody in
    /// the tenant holds it yet and the caller is the tenant
    /// superadmin (first-admin bootstrap: the tenant superadmin
    /// creates the first base profile, because nobody could hold the
    /// permission yet). Any other signed-in user is refused even
    /// while nobody holds it. Returns null when the caller may not
    /// proceed.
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

        // Bootstrap: nobody holds manage_users yet, so nobody could
        // hold the permission. Only the tenant superadmin may use
        // this path, to create the first base profile and grant
        // themself manage_users; as soon as one holder exists, this
        // path closes and only manage_users holders get through.
        if (!await permissions.HasAnyManageUsersHolderAsync(tenant)
            && await permissions.IsTenantSuperadminAsync(tenant))
        {
            return tenant;
        }

        return null;
    }

    public sealed record LandingAppRequest(Guid? LandingAppId);
    public sealed record CreateRoleRequest(Guid? ParentRoleId, string? Name, string? Description);
    public sealed record CreatePermissionSetRequest(string? Name, string? Description, bool IsBaseProfile);
    public sealed record AssignRequest(Guid UserId);
    public sealed record ObjectPermissionsRequest(bool Read, bool Create, bool Edit, bool Delete, bool ViewAll, bool ModifyAll);
    public sealed record FieldPermissionsRequest(bool Read, bool Edit);
    public sealed record GrantedRequest(bool Granted);
    public sealed record SetRoleRequest(Guid? RoleId);
}
