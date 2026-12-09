using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Platform.Infrastructure;
using Platform.Modules.Identity;
using Platform.Modules.Security;

namespace Platform.Modules.Assets;

/// <summary>
/// Assets library endpoints: the files the builder and published
/// apps use. Every call needs a platform token (the same token login
/// returns); the tenant always comes from that token, never from the
/// request body. The URL a page uses is /api/assets/{id} — the disk
/// path is never exposed, and another tenant's asset is answered with
/// 404, exactly like an asset that does not exist.
/// <para/>
/// - POST /api/assets: one multipart file upload (form field "file").
///   Empty files and files over 10 MB are refused with 400, as are
///   types the library does not store (images only).
/// - GET /api/assets: this tenant's files, newest first.
/// - GET /api/assets/{id}: the file bytes, with its stored mime type.
/// - DELETE /api/assets/{id}: removes the row and the file.
/// </summary>
public static class AssetsEndpoints
{
    public static IEndpointRouteBuilder MapAssetsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var assets = endpoints.MapGroup("/api/assets");

        assets.MapPost("/", async (HttpRequest request, IAssetsService assetsService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var form = await request.ReadFormAsync();
                var file = form.Files["file"] ?? form.Files.FirstOrDefault();
                if (file is null)
                {
                    throw new InvalidOperationException("Upload one file as the 'file' form field.");
                }

                var asset = await assetsService.UploadAsync(
                    tenant, file.FileName, file.ContentType,
                    file.OpenReadStream(), file.Length);
                return Results.Created($"/api/assets/{asset.Id}", ToAssetJson(asset));
            }));

        assets.MapGet("/", async (HttpRequest request, IAssetsService assetsService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var list = await assetsService.ListAsync(tenant);
                return Results.Ok(list.Select(ToAssetJson));
            }));

        assets.MapGet("/{assetId:guid}", async (HttpRequest request, Guid assetId, IAssetsService assetsService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                var opened = await assetsService.OpenAsync(tenant, assetId);
                if (opened is null)
                {
                    throw new InvalidOperationException($"Asset '{assetId}' was not found in this tenant.");
                }

                var (asset, content) = opened.Value;
                return Results.File(content, asset.MimeType, fileDownloadName: asset.Name, enableRangeProcessing: true);
            }));

        assets.MapDelete("/{assetId:guid}", async (HttpRequest request, Guid assetId, IAssetsService assetsService, ILoginService login) =>
            await RunAsync(request, login, async tenant =>
            {
                await assetsService.DeleteAsync(tenant, assetId);
                return Results.Ok(new { deleted = true, id = assetId });
            }));

        return endpoints;
    }

    /// <summary>
    /// Runs a handler with the tenant from the platform token, and
    /// turns the service's errors into the right HTTP status: 401 for
    /// no token, 403 for no permission, 404 for a missing asset in
    /// this tenant, 400 for anything else the caller did wrong. Same
    /// shape as the CompanySettingEndpoints error mapping.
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

    private static object ToAssetJson(Asset asset) => new
    {
        id = asset.Id,
        name = asset.Name,
        mimeType = asset.MimeType,
        sizeBytes = asset.SizeBytes,
        url = $"/api/assets/{asset.Id}",
        createdBy = asset.CreatedBy,
        createdAt = asset.CreatedAt,
    };
}
