using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Platform.Infrastructure;
using Platform.Modules.Identity;
using Platform.Modules.Security;

namespace Platform.Modules.Superadmin;

/// <summary>
/// Superadmin endpoints. The platform superadmin manages tenants;
/// a normal tenant cannot see the tenants list at all.
/// <list type="bullet">
/// <item>POST /api/admin/bootstrap — one-time platform setup (no
/// login yet on a fresh install). Creates the platform tenant and
/// the support user on a freshly generated temporary password,
/// returned once in the response. Refuses with 409 once a platform
/// superadmin exists. Disabled by default: it only runs when the
/// MUSEENGINE_ALLOW_PLATFORM_BOOTSTRAP environment variable is
/// "true". Leave it unset (or anything else) on any machine with
/// real data.</item>
/// <item>GET /api/admin/tenants — every tenant.</item>
/// <item>POST /api/admin/tenants — create a tenant; auto-creates its
/// tenant superadmin and its platform email.</item>
/// <item>GET /api/admin/tenants/{id} — one tenant, with its
/// superadmin's login email.</item>
/// <item>DELETE /api/admin/tenants/{id} — soft-delete a tenant.</item>
/// <item>POST /api/admin/tenants/{id}/superadmin/reset-password —
/// the platform superadmin changes a tenant superadmin's password.
/// </item>
/// </list>
/// Every admin call needs a platform token from a user in the
/// platform tenant who holds manage_tenants. A tenant superadmin
/// never holds it, so the platform hat and the tenant hat stay
/// separate. Errors follow the other modules: 401 no token, 403 no
/// permission, 404 unknown tenant, 409 already exists, 400 bad input.
/// </summary>
public static class SuperadminEndpoints
{
    public static IEndpointRouteBuilder MapSuperadminEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var admin = endpoints.MapGroup("/api/admin");

        admin.MapPost("/bootstrap", async (ISuperadminService superadmin) =>
        {
            // Off by default: bootstrap only runs when explicitly
            // enabled. An unset variable, "false", or anything other
            // than "true" all mean disabled.
            if (!string.Equals(
                    Environment.GetEnvironmentVariable("MUSEENGINE_ALLOW_PLATFORM_BOOTSTRAP"),
                    "true",
                    StringComparison.OrdinalIgnoreCase))
            {
                return Results.Json(
                    new { error = "Platform bootstrap is disabled." },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            try
            {
                var result = await superadmin.BootstrapPlatformAsync();
                return Results.Created($"/api/admin/tenants/{result.TenantId}", new
                {
                    tenantId = result.TenantId,
                    userId = result.UserId,
                    email = result.Email,
                    temporaryPassword = result.TemporaryPassword,
                    mustChangePassword = result.MustChangePassword,
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        });

        admin.MapGet("/tenants", async (HttpRequest request, ISuperadminService superadmin, ILoginService login) =>
        {
            var tenant = await AuthenticateAsync(request, login);
            if (tenant is null)
            {
                return Results.Unauthorized();
            }

            try
            {
                var tenants = await superadmin.ListTenantsAsync(tenant);
                return Results.Ok(tenants.Select(ToTenantJson));
            }
            catch (PermissionDeniedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
        });

        admin.MapPost("/tenants", async (HttpRequest request, CreateTenantRequest body, ISuperadminService superadmin, ILoginService login) =>
        {
            var tenant = await AuthenticateAsync(request, login);
            if (tenant is null)
            {
                return Results.Unauthorized();
            }

            if (body is null || string.IsNullOrWhiteSpace(body.Name))
            {
                return Results.BadRequest(new { error = "Name is required." });
            }

            try
            {
                var created = await superadmin.CreateTenantAsync(tenant, body.Name, body.Plan, body.AdminEmail);
                return Results.Created($"/api/admin/tenants/{created.Id}", new
                {
                    id = created.Id,
                    name = created.Name,
                    slug = created.Slug,
                    platformEmail = created.PlatformEmail,
                    status = created.Status,
                    superadminEmail = created.SuperadminEmail,
                    temporaryPassword = created.TemporaryPassword,
                    mustChangePassword = created.MustChangePassword,
                });
            }
            catch (PermissionDeniedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("already belongs", StringComparison.Ordinal))
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        admin.MapGet("/tenants/{tenantId:guid}", async (HttpRequest request, Guid tenantId, ISuperadminService superadmin, ILoginService login) =>
        {
            var tenant = await AuthenticateAsync(request, login);
            if (tenant is null)
            {
                return Results.Unauthorized();
            }

            try
            {
                var detail = await superadmin.GetTenantAsync(tenant, tenantId);
                return Results.Ok(new
                {
                    id = detail.Id,
                    name = detail.Name,
                    slug = detail.Slug,
                    platformEmail = detail.PlatformEmail,
                    status = detail.Status,
                    plan = detail.Plan,
                    isPlatform = detail.IsPlatform,
                    createdAt = detail.CreatedAt,
                    superadminEmail = detail.SuperadminEmail,
                });
            }
            catch (PermissionDeniedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (InvalidOperationException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
        });

        admin.MapDelete("/tenants/{tenantId:guid}", async (HttpRequest request, Guid tenantId, ISuperadminService superadmin, ILoginService login) =>
        {
            var tenant = await AuthenticateAsync(request, login);
            if (tenant is null)
            {
                return Results.Unauthorized();
            }

            try
            {
                await superadmin.DeleteTenantAsync(tenant, tenantId);
                return Results.Ok(new { deleted = true });
            }
            catch (PermissionDeniedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("was not found", StringComparison.Ordinal))
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        admin.MapPost("/tenants/{tenantId:guid}/superadmin/reset-password", async (HttpRequest request, Guid tenantId, ResetPasswordRequest body, ISuperadminService superadmin, ILoginService login) =>
        {
            var tenant = await AuthenticateAsync(request, login);
            if (tenant is null)
            {
                return Results.Unauthorized();
            }

            try
            {
                var result = await superadmin.ResetTenantSuperadminPasswordAsync(tenant, tenantId, body?.NewPassword);
                return Results.Ok(new
                {
                    reset = true,
                    email = result.Email,
                    temporaryPassword = result.TemporaryPassword,
                    mustChangePassword = result.MustChangePassword,
                });
            }
            catch (PermissionDeniedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("was not found", StringComparison.Ordinal)
                || ex.Message.Contains("has no tenant superadmin", StringComparison.Ordinal))
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        return endpoints;
    }

    private static object ToTenantJson(TenantInfo tenant) => new
    {
        id = tenant.Id,
        name = tenant.Name,
        slug = tenant.Slug,
        platformEmail = tenant.PlatformEmail,
        status = tenant.Status,
        plan = tenant.Plan,
        isPlatform = tenant.IsPlatform,
        createdAt = tenant.CreatedAt,
    };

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

    public sealed record CreateTenantRequest(string? Name, string? Plan, string? AdminEmail);
    public sealed record ResetPasswordRequest(string? NewPassword);
}
