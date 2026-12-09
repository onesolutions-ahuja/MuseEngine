using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Platform.CodeEngine;
using Platform.DataResolver;
using Platform.Infrastructure;
using Platform.Modules.Identity;
using Platform.Modules.Security;

namespace Platform.Modules.Studio;

/// <summary>
/// Module 3 endpoints: App Studio backend.
/// Every call needs a platform token (the same token login returns);
/// the tenant and user always come from that token, never from the
/// request body. The one exception is the data endpoint a published
/// app calls, POST /api/studio/resolve, which also accepts an app
/// token (audience "app", up to 1 week) — and answers a batch of
/// paths in one call as well as one path.
/// <para/>
/// - Creating, saving and changing settings needs manage_apps
///   (first-admin bootstrap: until anyone in the tenant holds it,
///   only the tenant superadmin may, so the first admin can be set
///   up — same shape as the Store).
/// - Publishing needs publish_apps (same bootstrap).
/// - Save never blocks: it returns the version with its diagnostics.
///   Publish blocks broken links, incomplete formulas and code errors
///   with a 409 that lists the diagnostics. Publish only starts a job
///   for the Publish Worker; it never marks a version live itself.
/// - Images are references only (assets-library URL or an @ field).
///   Studio itself never accepts image bytes — uploads go to the
///   Assets library (POST /api/assets), and the design holds the
///   /api/assets/{id} URL.
/// - The Data Resolver is exposed for preview and for the publish
///   check: POST /api/studio/resolve reads one @ value for one record,
///   POST /api/studio/check-path checks one @ path.
/// </summary>
public static class StudioEndpoints
{
    public static IEndpointRouteBuilder MapStudioEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var studio = endpoints.MapGroup("/api/studio");

        studio.MapPost("/apps", async (HttpRequest request, JsonElement body, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var name = RequiredString(body, "name");
                var label = OptionalString(body, "label");
                var design = RequiredDesign(body);
                var (app, version, diagnostics) = await studioService.CreateAppAsync(tenant, name, label, design);
                return Results.Created($"/api/studio/apps/{app.Id}", new
                {
                    app = ToAppJson(app),
                    version = ToVersionJson(version),
                    diagnostics = diagnostics.Select(ToDiagnosticJson),
                });
            }));

        studio.MapGet("/apps", async (HttpRequest request, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var apps = await studioService.ListAppsAsync(tenant);
                return Results.Ok(apps.Select(ToAppJson));
            }));

        studio.MapGet("/apps/{appId:guid}", async (HttpRequest request, Guid appId, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var app = await studioService.GetAppAsync(tenant, appId);
                return Results.Ok(ToAppJson(app));
            }));

        studio.MapPost("/apps/{appId:guid}/versions", async (HttpRequest request, Guid appId, JsonElement body, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                // Save never blocks: the version is saved and the
                // diagnostics come back with it, for the canvas to
                // show in red.
                var design = RequiredDesign(body);
                var (version, diagnostics) = await studioService.SaveVersionAsync(tenant, appId, design);
                return Results.Ok(new
                {
                    version = ToVersionJson(version),
                    diagnostics = diagnostics.Select(ToDiagnosticJson),
                });
            }));

        studio.MapGet("/apps/{appId:guid}/versions", async (HttpRequest request, Guid appId, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var versions = await studioService.ListVersionsAsync(tenant, appId);
                return Results.Ok(versions.Select(ToVersionJson));
            }));

        studio.MapGet("/apps/{appId:guid}/versions/{versionNo:int}", async (HttpRequest request, Guid appId, int versionNo, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var version = await studioService.GetVersionAsync(tenant, appId, versionNo);
                return Results.Ok(ToVersionJson(version));
            }));

        studio.MapDelete("/apps/{appId:guid}/versions/{versionNo:int}", async (HttpRequest request, Guid appId, int versionNo, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                await studioService.DeleteVersionAsync(tenant, appId, versionNo);
                return Results.Ok(new { deleted = true, versionNo });
            }));

        studio.MapPost("/apps/{appId:guid}/publish", async (HttpRequest request, Guid appId, JsonElement body, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var versionNo = RequiredInt(body, "versionNo");
                var job = await studioService.PublishAsync(tenant, appId, versionNo);
                return Results.Ok(ToJobJson(job));
            }));

        studio.MapGet("/apps/{appId:guid}/publish-jobs", async (HttpRequest request, Guid appId, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var jobs = await studioService.ListPublishJobsAsync(tenant, appId);
                return Results.Ok(jobs.Select(ToJobJson));
            }));

        studio.MapGet("/publish-jobs/{jobId:guid}", async (HttpRequest request, Guid jobId, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var job = await studioService.GetPublishJobAsync(tenant, jobId);
                return Results.Ok(ToJobJson(job));
            }));

        studio.MapPut("/apps/{appId:guid}/landing-page", async (HttpRequest request, Guid appId, JsonElement body, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var pageId = RequiredString(body, "pageId");
                var app = await studioService.SetLandingPageAsync(tenant, appId, pageId);
                return Results.Ok(ToAppJson(app));
            }));

        studio.MapPut("/apps/{appId:guid}/token-lifetime", async (HttpRequest request, Guid appId, JsonElement body, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var hours = RequiredInt(body, "hours");
                var app = await studioService.SetTokenLifetimeAsync(tenant, appId, hours);
                return Results.Ok(ToAppJson(app));
            }));

        studio.MapGet("/apps/{appId:guid}/custom-permissions", async (HttpRequest request, Guid appId, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var result = await studioService.ListCustomPermissionsAsync(tenant, appId);
                return Results.Ok(result.Select(p => new { appId = p.AppId, name = p.Name, description = p.Description }));
            }));

        studio.MapPost("/apps/{appId:guid}/custom-permissions", async (HttpRequest request, Guid appId, JsonElement body, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var name = RequiredString(body, "name");
                var description = OptionalString(body, "description") ?? "";
                await studioService.DefineCustomPermissionAsync(tenant, appId, name, description);
                return Results.Ok(new { appId, name, description });
            }));

        studio.MapDelete("/apps/{appId:guid}/custom-permissions/{name}", async (HttpRequest request, Guid appId, string name, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                await studioService.DeleteCustomPermissionAsync(tenant, appId, name);
                return Results.Ok(new { deleted = true, name });
            }));

        studio.MapPost("/apps/{appId:guid}/custom-permissions/grant", async (HttpRequest request, Guid appId, JsonElement body, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var permissionSetId = RequiredGuid(body, "permissionSetId");
                var name = RequiredString(body, "name");
                var granted = RequiredBool(body, "granted");
                await studioService.GrantCustomPermissionAsync(tenant, permissionSetId, appId, name, granted);
                return Results.Ok(new { appId, permissionSetId, name, granted });
            }));

        studio.MapGet("/apps/{appId:guid}/permissions", async (HttpRequest request, Guid appId, IStudioService studioService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                // One call: platform AND app permissions together, no
                // duplicates. Only this app's custom permissions are
                // listed here; the full object/field permissions live
                // under /api/security.
                var effective = await studioService.GetEffectivePermissionsAsync(tenant);
                return Results.Ok(new
                {
                    systemPermissions = effective.SystemPermissions.OrderBy(p => p),
                    appPermissions = effective.AppPermissions.TryGetValue(appId, out var names)
                        ? names.OrderBy(p => p)
                        : Enumerable.Empty<string>(),
                });
            }));

        studio.MapPost("/resolve", async (HttpRequest request, JsonElement body, IDataResolver dataResolver, ILoginService login) =>
            await RunAppDataAsync(request, login, body, async (tenant, _) =>
            {
                Guid? recordId = body.TryGetProperty("recordId", out var record)
                    && record.ValueKind == JsonValueKind.String
                    && Guid.TryParse(record.GetString(), out var parsed)
                    ? parsed
                    : null;

                // Batch shape: { "paths": ["@sale.total", ...] } —
                // one call for a whole page, answered as one value per
                // path, each in the same shape as the single-path
                // answer below. The single-path shape is unchanged.
                if (body.TryGetProperty("paths", out var pathsElement)
                    && pathsElement.ValueKind == JsonValueKind.Array)
                {
                    var paths = new List<string>();
                    foreach (var item in pathsElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String
                            || string.IsNullOrWhiteSpace(item.GetString()))
                        {
                            throw new InvalidOperationException("The request body 'paths' must be a list of @ path strings.");
                        }
                        paths.Add(item.GetString()!);
                    }
                    var values = await dataResolver.ResolveManyAsync(tenant, paths, recordId);
                    return Results.Ok(new
                    {
                        values = values.ToDictionary(
                            kv => kv.Key,
                            kv => (object)new { path = kv.Key, value = kv.Value }),
                    });
                }

                var path = RequiredString(body, "path");
                var value = await dataResolver.ResolveValueAsync(tenant, path, recordId);
                return Results.Ok(new { path, value });
            }));

        studio.MapPost("/check-path", async (HttpRequest request, JsonElement body, IDataResolver dataResolver, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var path = RequiredString(body, "path");
                var resolved = await dataResolver.CheckPathAsync(tenant, path);
                if (resolved.IsCredential)
                {
                    return Results.Ok(new
                    {
                        path,
                        root = "credential",
                        isCredential = true,
                        credential = new
                        {
                            apiName = resolved.Credential!.ApiName,
                            label = resolved.Credential.Label,
                            authType = resolved.Credential.AuthType,
                            endpointUrl = resolved.Credential.EndpointUrl,
                        },
                    });
                }
                return Results.Ok(new
                {
                    path,
                    root = resolved.RootObject?.ApiName,
                    isTenant = resolved.IsTenant,
                    steps = resolved.Steps.Select(s => new
                    {
                        objectApiName = s.Object.ApiName,
                        fieldApiName = s.Field.ApiName,
                        fieldType = s.Field.Type,
                        lookupTarget = s.LookupTarget?.ApiName,
                    }),
                    leafField = resolved.LeafField?.ApiName,
                    leafType = resolved.LeafField?.Type,
                });
            }));

        studio.MapPost("/compile", async (HttpRequest request, JsonElement body, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                // The code editor's server check (see the editor's
                // MERGE-NOTES): POST /api/studio/compile with
                // { appId, componentId, event, code } returns
                // { diagnostics: DesignDiagnostic[] }. appId is accepted
                // for the editor's shape; compiling one event needs only
                // the code itself. Empty code has no problems. This runs
                // the same compiler the C# converter uses (see
                // StudioCodeTranslator), so the editor and Publish judge
                // code the same way. It never blocks Save — the editor
                // calls it debounced and shows the result in red.
                _ = tenant;
                var componentId = RequiredString(body, "componentId");
                var eventName = RequiredString(body, "event");
                if (eventName is not ("OnClick" or "OnLoad" or "OnChange" or "OnSubmit" or "OnFocus" or "OnBlur" or "OnActivate" or "OnUnload"))
                {
                    throw new InvalidOperationException("The request body must have an 'event' that is one of OnClick, OnLoad, OnChange, OnSubmit, OnFocus, OnBlur, OnActivate or OnUnload.");
                }
                var code = OptionalString(body, "code");
                if (string.IsNullOrWhiteSpace(code))
                {
                    return Results.Ok(new { diagnostics = Array.Empty<object>() });
                }
                // Page events may use the page's (General)/(Declarations)
                // variables: the editor sends them, and the compiler
                // knows them, so a page OnLoad using a declared variable
                // is not flagged as undeclared here.
                var declarations = OptionalString(body, "declarations");
                var knownVariables = Platform.Modules.Studio.Converter.CSharp.VbDeclarationTranslator.TryParseVariables(
                    declarations, out var variables, out _)
                    ? variables : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var result = new VbCodeCompiler().CompileEventHandler(code, eventName, knownVariables);
                var diagnostics = result.Diagnostics.Select(d => new DesignDiagnostic(
                    PageId: null,
                    ComponentId: componentId,
                    Code: d.Code,
                    Message: d.Message,
                    Kind: "error"));
                return Results.Ok(new { diagnostics = diagnostics.Select(ToDiagnosticJson) });
            }));

        return endpoints;
    }

    private static string RequiredString(JsonElement body, string property)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty(property, out var value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new InvalidOperationException($"The request body must have a '{property}' string.");
        }
        return value.GetString()!;
    }

    private static string? OptionalString(JsonElement body, string property) =>
        body.ValueKind == JsonValueKind.Object
        && body.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int RequiredInt(JsonElement body, string property)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty(property, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var result))
        {
            throw new InvalidOperationException($"The request body must have a '{property}' number.");
        }
        return result;
    }

    private static bool RequiredBool(JsonElement body, string property)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty(property, out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new InvalidOperationException($"The request body must have a '{property}' true or false.");
        }
        return value.GetBoolean();
    }

    private static Guid RequiredGuid(JsonElement body, string property)
    {
        var text = RequiredString(body, property);
        if (!Guid.TryParse(text, out var result))
        {
            throw new InvalidOperationException($"'{property}' must be a guid.");
        }
        return result;
    }

    private static JsonElement RequiredDesign(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("design", out var design)
            || design.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("The request body must have a 'design' object with a pages list.");
        }
        return design;
    }

    /// <summary>
    /// Runs a handler with the tenant from the platform token, and
    /// turns the service's errors into the right HTTP status: 401 for
    /// no token, 403 for no permission, 404 for a missing tenant app,
    /// 409 when publish is blocked or something is protected or in
    /// use, 400 for anything else the caller did wrong. Same shape as
    /// the CompanySettingEndpoints error mapping.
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
        catch (StudioPublishBlockedException ex)
        {
            return Results.Json(new
            {
                error = ex.Message,
                diagnostics = ex.Diagnostics.Select(ToDiagnosticJson),
            }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (StudioConflictException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (DataResolverException ex)
        {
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

    /// <summary>
    /// App-data auth, for the endpoints a published app calls
    /// (/api/studio/resolve): a platform token OR an app token. An
    /// app token's own expiry is enforced by its validation (up to 1
    /// week, even though the platform token is 4 hours); a platform
    /// token still expires after 4 hours. Returns the tenant and, for
    /// an app token, the slug it was issued for — null for a platform
    /// token, which is not bound to one app.
    /// </summary>
    private static async Task<(TenantContext Tenant, string? AppSlug)?> AuthenticateAppDataAsync(HttpRequest request, ILoginService login)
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
        var platform = await login.ValidateTokenAsync(token);
        if (platform is not null)
        {
            return (new TenantContext(platform.TenantId, platform.UserId, platform.Audience), null);
        }

        var app = await login.ValidateAppTokenAsync(token);
        if (app is not null)
        {
            return (new TenantContext(app.TenantId, app.UserId, IPlatformTokenService.AppAudience), app.AppSlug);
        }

        return null;
    }

    /// <summary>
    /// Runs an app-data handler with the tenant from a platform or an
    /// app token, with the same error mapping as <see cref="RunAsync"/>.
    /// When the caller declares which app it is (body "appSlug") and
    /// authenticated with an app token, the slug must be the token's
    /// own slug: an app token for another app is refused with 401.
    /// </summary>
    private static async Task<IResult> RunAppDataAsync(HttpRequest request, ILoginService login, JsonElement body, Func<TenantContext, string?, Task<IResult>> handler)
    {
        var authenticated = await AuthenticateAppDataAsync(request, login);
        if (authenticated is null)
        {
            return Results.Unauthorized();
        }

        var (tenant, appSlug) = authenticated.Value;
        if (appSlug is not null
            && body.ValueKind == JsonValueKind.Object
            && body.TryGetProperty("appSlug", out var declared)
            && declared.ValueKind == JsonValueKind.String
            && !string.Equals(declared.GetString(), appSlug, StringComparison.Ordinal))
        {
            return Results.Unauthorized();
        }

        try
        {
            return await handler(tenant, appSlug);
        }
        catch (PermissionDeniedException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (StudioPublishBlockedException ex)
        {
            return Results.Json(new
            {
                error = ex.Message,
                diagnostics = ex.Diagnostics.Select(ToDiagnosticJson),
            }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (StudioConflictException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
        }
        catch (DataResolverException ex)
        {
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

    private static object ToAppJson(StudioApp app) => new
    {
        id = app.Id,
        name = app.Name,
        slug = app.Slug,
        label = app.Label,
        landingPageId = app.LandingPageId,
        tokenLifetimeHours = app.TokenLifetimeHours,
        isLive = app.IsLive,
        createdAt = app.CreatedAt,
    };

    private static object ToVersionJson(StudioVersion version) => new
    {
        id = version.Id,
        appId = version.AppId,
        version = version.VersionNo,
        isProtected = version.IsProtected,
        status = version.Status,
        design = version.Design,
        createdBy = version.CreatedBy,
        createdAt = version.CreatedAt,
    };

    private static object ToJobJson(PublishJob job) => new
    {
        id = job.Id,
        appId = job.AppId,
        version = job.VersionNo,
        versionId = job.VersionId,
        status = job.Status,
        error = job.Error,
        bundleUri = job.BundleUri,
        createdAt = job.CreatedAt,
        startedAt = job.StartedAt,
        finishedAt = job.FinishedAt,
    };

    private static object ToDiagnosticJson(DesignDiagnostic diagnostic) => new
    {
        pageId = diagnostic.PageId,
        componentId = diagnostic.ComponentId,
        code = diagnostic.Code,
        message = diagnostic.Message,
        kind = diagnostic.Kind,
    };
}
