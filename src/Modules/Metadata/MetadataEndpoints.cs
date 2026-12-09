using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Platform.Infrastructure;
using Platform.Modules.Identity;
using Platform.Modules.Security;

namespace Platform.Modules.Metadata;

/// <summary>
/// Module 2 endpoints: the Object Manager admin API and the automatic
/// REST API every object gets for its records. Every call needs a
/// platform token (the same token login returns); the tenant and user
/// always come from that token, never from the request body.
/// <para/>
/// Admin calls (create objects, fields, field sets) need the
/// <c>manage_objects</c> system permission — except for the
/// first-admin bootstrap: until anyone in the tenant holds
/// manage_objects, only the tenant superadmin (auto-created with the
/// tenant) may set up objects, because there is nobody who could
/// hold the permission yet. Any other signed-in user is refused.
/// As soon as someone holds it, only holders get through. Record
/// calls are checked by the metadata service against the object and
/// field permissions (Module 4), in the data layer.
/// </summary>
public static class MetadataEndpoints
{
    public static IEndpointRouteBuilder MapMetadataEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var metadata = endpoints.MapGroup("/api");

        metadata.MapGet("/objects", async (HttpRequest request, IMetadataService metadataService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var objects = await metadataService.ListObjectsAsync(tenant);
                return Results.Ok(objects.Select(ToObjectJson));
            }));

        metadata.MapPost("/objects", async (HttpRequest request, CreateObjectRequest body, IMetadataService metadataService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsMetadataAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage objects." }, statusCode: StatusCodes.Status403Forbidden);
                }
                if (body is null || string.IsNullOrWhiteSpace(body.Label))
                {
                    return Results.BadRequest(new { error = "Label is required." });
                }
                var created = await metadataService.CreateObjectAsync(tenant, body.Label);
                return Results.Created($"/api/objects/{created.ApiName}", ToObjectJson(created));
            }));

        metadata.MapGet("/objects/{apiName}", async (HttpRequest request, string apiName, IMetadataService metadataService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var definition = await metadataService.GetObjectAsync(tenant, apiName);
                return Results.Ok(ToObjectJson(definition));
            }));

        metadata.MapDelete("/objects/{apiName}", async (HttpRequest request, string apiName, IMetadataService metadataService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsMetadataAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage objects." }, statusCode: StatusCodes.Status403Forbidden);
                }
                await metadataService.DeleteObjectAsync(tenant, apiName);
                return Results.Ok(new { deleted = true });
            }));

        metadata.MapGet("/objects/{apiName}/fields", async (HttpRequest request, string apiName, IMetadataService metadataService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var fields = await metadataService.ListFieldsAsync(tenant, apiName);
                return Results.Ok(fields.Select(ToFieldJson));
            }));

        metadata.MapPost("/objects/{apiName}/fields", async (HttpRequest request, string apiName, CreateFieldRequest body, IMetadataService metadataService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsMetadataAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage objects." }, statusCode: StatusCodes.Status403Forbidden);
                }
                if (body is null || string.IsNullOrWhiteSpace(body.Label) || string.IsNullOrWhiteSpace(body.Type))
                {
                    return Results.BadRequest(new { error = "Label and Type are required." });
                }
                var created = await metadataService.CreateFieldAsync(tenant, apiName, body.Label, body.Type,
                    body.Required, body.Unique, body.Indexed, body.LookupObject, body.PicklistValues, body.Secret);
                return Results.Created($"/api/objects/{apiName}/fields/{created.ApiName}", ToFieldJson(created));
            }));

        metadata.MapPut("/objects/{apiName}/fields/{fieldApiName}", async (HttpRequest request, string apiName, string fieldApiName, UpdateFieldRequest body, IMetadataService metadataService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsMetadataAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage objects." }, statusCode: StatusCodes.Status403Forbidden);
                }
                if (body is null)
                {
                    return Results.BadRequest(new { error = "Label or ApiName is required." });
                }
                FieldDefinition updated;
                if (body.ApiName is not null)
                {
                    updated = await metadataService.RenameFieldApiNameAsync(tenant, apiName, fieldApiName, body.ApiName);
                }
                else if (body.Label is not null)
                {
                    updated = await metadataService.UpdateFieldLabelAsync(tenant, apiName, fieldApiName, body.Label);
                }
                else
                {
                    return Results.BadRequest(new { error = "Label or ApiName is required." });
                }
                return Results.Ok(ToFieldJson(updated));
            }));

        metadata.MapDelete("/objects/{apiName}/fields/{fieldApiName}", async (HttpRequest request, string apiName, string fieldApiName, IMetadataService metadataService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsMetadataAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage objects." }, statusCode: StatusCodes.Status403Forbidden);
                }
                await metadataService.DeleteFieldAsync(tenant, apiName, fieldApiName);
                return Results.Ok(new { deleted = true });
            }));

        metadata.MapGet("/objects/{apiName}/fields/{fieldApiName}/usage", async (HttpRequest request, string apiName, string fieldApiName, IMetadataService metadataService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var usedBy = await metadataService.GetFieldUsageAsync(tenant, apiName, fieldApiName);
                return Results.Ok(usedBy.Select(d => new
                {
                    consumerType = d.ConsumerType,
                    consumerId = d.ConsumerId,
                    consumerVersion = d.ConsumerVersion,
                    consumerLabel = d.ConsumerLabel,
                    field = d.TargetFieldApiName,
                }));
            }));

        metadata.MapPost("/objects/{apiName}/field-sets", async (HttpRequest request, string apiName, CreateFieldSetRequest body, IMetadataService metadataService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsMetadataAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage objects." }, statusCode: StatusCodes.Status403Forbidden);
                }
                if (body is null || string.IsNullOrWhiteSpace(body.Label))
                {
                    return Results.BadRequest(new { error = "Label is required." });
                }
                var created = await metadataService.CreateFieldSetAsync(tenant, apiName, body.Label);
                return Results.Created($"/api/objects/{apiName}/field-sets/{created.Id}", ToFieldSetJson(created));
            }));

        metadata.MapGet("/objects/{apiName}/field-sets", async (HttpRequest request, string apiName, IMetadataService metadataService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var sets = await metadataService.ListFieldSetsAsync(tenant, apiName);
                return Results.Ok(sets.Select(ToFieldSetJson));
            }));

        metadata.MapPost("/objects/{apiName}/field-sets/{fieldSetId:guid}/members", async (HttpRequest request, string apiName, Guid fieldSetId, AddFieldSetMemberRequest body, IMetadataService metadataService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsMetadataAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage objects." }, statusCode: StatusCodes.Status403Forbidden);
                }
                if (body is null || body.FieldId == Guid.Empty)
                {
                    return Results.BadRequest(new { error = "FieldId is required." });
                }
                await metadataService.AddFieldToFieldSetAsync(tenant, apiName, fieldSetId, body.FieldId, body.Position);
                return Results.Ok(new { added = true });
            }));

        metadata.MapDelete("/objects/{apiName}/field-sets/{fieldSetId:guid}/members/{fieldId:guid}", async (HttpRequest request, string apiName, Guid fieldSetId, Guid fieldId, IMetadataService metadataService, IPermissionService permissions, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                if (!await IsMetadataAdminAsync(tenant, permissions))
                {
                    return Results.Json(new { error = "You do not have permission to manage objects." }, statusCode: StatusCodes.Status403Forbidden);
                }
                await metadataService.RemoveFieldFromFieldSetAsync(tenant, apiName, fieldSetId, fieldId);
                return Results.Ok(new { deleted = true });
            }));

        // The automatic REST API every object gets for its records.
        metadata.MapPost("/objects/{apiName}/records", async (HttpRequest request, string apiName, JsonElement body, IMetadataService metadataService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var values = ReadValues(body);
                var created = await metadataService.CreateRecordAsync(tenant, apiName, values);
                return Results.Created($"/api/objects/{apiName}/records/{created.Id}", ToRecordJson(created));
            }));

        metadata.MapGet("/objects/{apiName}/records", async (HttpRequest request, string apiName, IMetadataService metadataService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var page = ParseInt(request.Query["page"], 1);
                var pageSize = ParseInt(request.Query["pageSize"], 20);
                var sort = request.Query["sort"].ToString();
                var sortDescending = string.Equals(request.Query["sortDesc"].ToString(), "true", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(request.Query["sortDir"].ToString(), "desc", StringComparison.OrdinalIgnoreCase);
                var filters = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var query in request.Query)
                {
                    if (query.Key is "page" or "pageSize" or "sort" or "sortDesc" or "sortDir")
                    {
                        continue;
                    }
                    filters[query.Key] = query.Value.ToString();
                }
                var result = await metadataService.ListRecordsAsync(tenant, apiName, filters,
                    string.IsNullOrWhiteSpace(sort) ? null : sort, sortDescending, page, pageSize);
                return Results.Ok(new
                {
                    total = result.TotalCount,
                    page = result.Page,
                    pageSize = result.PageSize,
                    records = result.Records.Select(ToRecordJson),
                });
            }));

        metadata.MapGet("/objects/{apiName}/records/{recordId:guid}", async (HttpRequest request, string apiName, Guid recordId, IMetadataService metadataService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var record = await metadataService.GetRecordAsync(tenant, apiName, recordId);
                return Results.Ok(ToRecordJson(record));
            }));

        metadata.MapPut("/objects/{apiName}/records/{recordId:guid}", async (HttpRequest request, string apiName, Guid recordId, JsonElement body, IMetadataService metadataService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var values = ReadValues(body);
                var updated = await metadataService.UpdateRecordAsync(tenant, apiName, recordId, values);
                return Results.Ok(ToRecordJson(updated));
            }));

        metadata.MapDelete("/objects/{apiName}/records/{recordId:guid}", async (HttpRequest request, string apiName, Guid recordId, IMetadataService metadataService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                await metadataService.DeleteRecordAsync(tenant, apiName, recordId);
                return Results.Ok(new { deleted = true });
            }));

        return endpoints;
    }

    private static Dictionary<string, JsonElement> ReadValues(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("The record body must be a JSON object of field names to values.");
        }
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in body.EnumerateObject())
        {
            values[property.Name] = property.Value.Clone();
        }
        return values;
    }

    private static int ParseInt(string? raw, int fallback) =>
        int.TryParse(raw, out var value) ? value : fallback;

    /// <summary>
    /// Runs a handler with the tenant from the platform token, and
    /// turns the service's errors into the right HTTP status: 401 for
    /// no token, 403 for no permission, 404 for a missing object or
    /// record, 409 when something is in use or already exists, 400 for
    /// anything else the caller did wrong.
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
        catch (FieldInUseException ex)
        {
            return Results.Json(new
            {
                error = ex.Message,
                usedBy = ex.UsedBy.Select(d => new
                {
                    consumerType = d.ConsumerType,
                    consumerId = d.ConsumerId,
                    consumerVersion = d.ConsumerVersion,
                    consumerLabel = d.ConsumerLabel,
                    field = d.TargetFieldApiName,
                }),
            }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (ObjectInUseException ex)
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

    /// <summary>
    /// Metadata admin gate: the caller needs manage_objects — unless
    /// nobody in the tenant holds manage_objects yet and the caller
    /// is the tenant superadmin (first-admin bootstrap: the tenant
    /// superadmin sets up objects, because nobody could hold the
    /// permission yet). Any other signed-in user is refused even
    /// while nobody holds it. As soon as someone holds it, only
    /// holders get through. This matches the Module 4 security
    /// bootstrap (manage_users), and it means creating an ordinary
    /// permission set for record access cannot lock object
    /// management out.
    /// </summary>
    private static async Task<bool> IsMetadataAdminAsync(TenantContext tenant, IPermissionService permissions)
    {
        var effective = await permissions.GetEffectivePermissionsAsync(tenant);
        if (effective.HasSystemPermission("manage_objects"))
        {
            return true;
        }

        return !await permissions.HasAnyManageObjectsHolderAsync(tenant)
            && await permissions.IsTenantSuperadminAsync(tenant);
    }

    private static object ToObjectJson(ObjectDefinition definition) => new
    {
        id = definition.Id,
        apiName = definition.ApiName,
        label = definition.Label,
        isSystem = definition.IsSystem,
        isDeletable = definition.IsDeletable,
        nameFieldId = definition.NameFieldId,
    };

    private static object ToFieldJson(FieldDefinition field) => new
    {
        id = field.Id,
        apiName = field.ApiName,
        label = field.Label,
        type = field.Type,
        storageKey = field.StorageKey,
        required = field.Required,
        unique = field.IsUnique,
        indexed = field.Indexed,
        lookupObjectId = field.LookupObjectId,
        picklistValues = field.PicklistValues,
        secret = field.IsSecret,
    };

    private static object ToFieldSetJson(FieldSet fieldSet) => new
    {
        id = fieldSet.Id,
        apiName = fieldSet.ApiName,
        label = fieldSet.Label,
        fields = fieldSet.Fields.Select(ToFieldJson),
    };

    private static object ToRecordJson(RecordData record) => new
    {
        id = record.Id,
        objectApiName = record.ObjectApiName,
        name = record.Name,
        ownerId = record.OwnerId,
        values = record.Values,
        createdAt = record.CreatedAt,
        updatedAt = record.UpdatedAt,
    };

    public sealed record CreateObjectRequest(string? Label);
    public sealed record CreateFieldRequest(string? Label, string? Type, bool Required, bool Unique, bool Indexed, string? LookupObject, IReadOnlyList<string>? PicklistValues, bool Secret);
    public sealed record UpdateFieldRequest(string? Label, string? ApiName);
    public sealed record CreateFieldSetRequest(string? Label);
    public sealed record AddFieldSetMemberRequest(Guid FieldId, int Position);
}
