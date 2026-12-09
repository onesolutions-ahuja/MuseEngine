using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Platform.Infrastructure;
using Platform.Modules.Identity;
using Platform.Modules.Metadata;
using Platform.Modules.Security;

namespace Platform.Modules.CompanySetting;

/// <summary>
/// Module 6 endpoints: Company Setting, the @tenant system object.
/// Every call needs a platform token (the same token login returns);
/// the tenant and user always come from that token, never from the
/// request body.
/// <para/>
/// - Reading is open to any logged-in user of the tenant: it is the
///   tenant's own company information, and row-level security already
///   confines every query to the caller's own tenant.
/// - Editing needs the manage_company_setting system permission,
///   except for the first-admin bootstrap: until anyone in the tenant
///   holds it, only the tenant superadmin may edit, so the first
///   admin can be set up. Any other signed-in user is refused.
/// - There is no delete endpoint: the tenant object can never be
///   deleted. Trying to delete it through the Object Manager
///   (DELETE /api/objects/tenant) is refused with 409 by the
///   MetadataService, because the object is a system object.
/// - Adding, renaming or deleting fields on the tenant object is an
///   Object Manager job: POST /api/objects/tenant/fields, gated on
///   manage_objects, with the unsafe-delete lock.
/// </summary>
public static class CompanySettingEndpoints
{
    public static IEndpointRouteBuilder MapCompanySettingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var company = endpoints.MapGroup("/api/company-setting");

        company.MapGet("/", async (HttpRequest request, ICompanySettingService companySetting, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var setting = await companySetting.GetTenantAsync(tenant);
                return Results.Ok(ToSettingJson(setting));
            }));

        company.MapPut("/", async (HttpRequest request, JsonElement body, ICompanySettingService companySetting, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var values = ReadValues(body);
                var setting = await companySetting.UpdateTenantAsync(tenant, values);
                return Results.Ok(ToSettingJson(setting));
            }));

        company.MapGet("/fields", async (HttpRequest request, ICompanySettingService companySetting, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var fields = await companySetting.ListFieldsAsync(tenant);
                return Results.Ok(fields.Select(f => new
                {
                    id = f.Id,
                    apiName = f.ApiName,
                    label = f.Label,
                    type = f.Type,
                    required = f.Required,
                    secret = f.IsSecret,
                    atPath = $"@tenant.{f.ApiName}",
                }));
            }));

        return endpoints;
    }

    private static Dictionary<string, JsonElement> ReadValues(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("The Company Setting body must be a JSON object of field names to values.");
        }
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in body.EnumerateObject())
        {
            values[property.Name] = property.Value.Clone();
        }
        return values;
    }

    /// <summary>
    /// Runs a handler with the tenant from the platform token, and
    /// turns the service's errors into the right HTTP status: 401 for
    /// no token, 403 for no permission, 404 for a missing tenant, 409
    /// when something is in use, 400 for anything else the caller did
    /// wrong. Same shape as the MetadataEndpoints error mapping.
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
        catch (ObjectInUseException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Field 'tenant.", StringComparison.Ordinal))
        {
            // An unknown field name in the PUT body is a bad request, not
            // a missing resource: the client sent a field that does not
            // exist on the tenant object.
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("was not found", StringComparison.Ordinal))
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status404NotFound);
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

    private static object ToSettingJson(TenantSetting setting) => new
    {
        recordId = setting.RecordId,
        tenantId = setting.TenantId,
        name = setting.Name,
        taxNumber = setting.TaxNumber,
        values = setting.Values,
        fields = setting.Fields.Select(f => new
        {
            id = f.Id,
            apiName = f.ApiName,
            label = f.Label,
            type = f.Type,
            required = f.Required,
            secret = f.IsSecret,
            atPath = $"@tenant.{f.ApiName}",
        }),
    };
}
