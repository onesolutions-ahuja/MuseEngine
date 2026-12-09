using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Platform.Infrastructure;
using Platform.Modules.Identity;
using Platform.Modules.Studio;

namespace Platform.Api;

/// <summary>
/// Serves published apps at /apps/&lt;slug&gt; — the address the App
/// Switcher opens. The files live under the published-apps folder
/// (same folder the publisher writes to): published-apps/&lt;slug&gt;/live.json
/// says which version is live, and the files come from its v&lt;N&gt;
/// folder. Nothing here needs the App Runner process: the Platform
/// API serves the static bundle, and the app's data comes from the
/// API itself (POST /api/studio/resolve) with the platform token — or
/// with an app token (POST /api/apps/{slug}/token below), which lives
/// as long as the app's configured lifetime (up to 1 week) instead of
/// the platform token's 4 hours.
/// </summary>
public static class PublishedAppEndpoints
{
    /// <summary>Where published app folders live. Relative paths are resolved from the working directory (the repo root when started with scripts/run-local.ps1).</summary>
    public static string ResolveRootPath(IConfiguration configuration)
    {
        var configured = configuration["Publish:RootPath"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = "published-apps";
        }

        return Path.IsPathRooted(configured)
            ? configured
            : Path.GetFullPath(configured, Directory.GetCurrentDirectory());
    }

    public static IEndpointRouteBuilder MapPublishedApps(this IEndpointRouteBuilder endpoints, IConfiguration configuration)
    {
        var rootPath = ResolveRootPath(configuration);

        endpoints.MapGet("/apps/{slug}", (string slug) =>
            IsSafeSlug(slug)
                ? Results.Redirect($"/apps/{slug}/", permanent: false)
                : Results.NotFound("No such app."));
        endpoints.MapGet("/apps/{slug}/{**path}", (string slug, string path) => ServeAsync(rootPath, slug, path));

        // POST /api/apps/{slug}/token — the per-app token. A signed-in
        // user with a valid platform token asks for a token for one of
        // their own tenant's published apps, and gets a token that
        // lives as long as the app's configured lifetime (1 hour to 1
        // week, 4 hours when nothing is set). The published app then
        // uses that token for its data calls instead of the 4-hour
        // platform token, so a till that stays signed in for a day
        // does not stop working after 4 hours. 401 without a platform
        // token; 404 for an unknown slug or an app of another tenant
        // (the two are answered identically, so slugs cannot be
        // probed). The app token is tied to the platform token it was
        // issued from: logging out revokes both.
        endpoints.MapPost("/api/apps/{slug}/token", async (
            HttpRequest request,
            string slug,
            ILoginService login,
            IPlatformTokenService tokens,
            IStudioStore studioStore,
            ITenantConnectionFactory connectionFactory) =>
        {
            var platform = await AuthenticatePlatformAsync(request, login);
            if (platform is null)
            {
                return Results.Unauthorized();
            }

            try
            {
                StudioApp app;
                await using (var connection = await connectionFactory.CreateTenantConnectionAsync(
                    new TenantContext(platform.TenantId, platform.UserId, TenantContext.PlatformAudience)))
                {
                    app = await studioStore.GetAppBySlugAsync(connection, platform.TenantId, slug)
                        ?? throw new InvalidOperationException($"App '{slug}' was not found in this tenant.");
                    await connection.CommitAsync();
                }

                var hours = StudioVersioning.TokenLifetimeHoursOrDefault(app.TokenLifetimeHours);
                var lifetime = TimeSpan.FromHours(hours);
                var token = tokens.IssueAppToken(
                    platform.TenantId, platform.UserId, app.Slug, lifetime, parentTokenId: platform.TokenId);
                return Results.Ok(new
                {
                    token,
                    expiresAtUtc = DateTimeOffset.UtcNow.Add(lifetime),
                    slug = app.Slug,
                });
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("was not found", StringComparison.Ordinal))
            {
                // Unknown slug and another tenant's app are answered
                // identically (404), so slugs cannot be probed.
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status404NotFound);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        return endpoints;
    }

    /// <summary>Platform-token auth for the token endpoint: 401 unless a valid, unrevoked platform token is presented.</summary>
    private static async Task<PlatformTokenClaims?> AuthenticatePlatformAsync(HttpRequest request, ILoginService login)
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

        return await login.ValidateTokenAsync(header[prefix.Length..].Trim());
    }

    private static async Task<IResult> ServeAsync(string rootPath, string slug, string? path)
    {
        if (!IsSafeSlug(slug))
        {
            return Results.NotFound("No such app.");
        }

        var liveVersion = ReadLiveVersion(rootPath, slug);
        if (liveVersion is null)
        {
            return Results.NotFound("This app has not been published yet.");
        }

        var relative = string.IsNullOrWhiteSpace(path) ? "index.html" : path.Replace('/', Path.DirectorySeparatorChar);
        if (relative.Split(Path.DirectorySeparatorChar).Contains(".."))
        {
            return Results.NotFound("No such file.");
        }

        var versionDirectory = Path.GetFullPath(Path.Combine(rootPath, slug, $"v{liveVersion.Value}"));
        var filePath = Path.GetFullPath(Path.Combine(versionDirectory, relative));
        if (!filePath.StartsWith(versionDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && filePath != versionDirectory)
        {
            return Results.NotFound("No such file.");
        }

        if (!File.Exists(filePath))
        {
            return Results.NotFound("No such file.");
        }

        var contentType = Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".ts" => "text/plain; charset=utf-8",
            ".cs" => "text/plain; charset=utf-8",
            _ => "application/octet-stream",
        };

        var bytes = await File.ReadAllBytesAsync(filePath);
        return Results.File(bytes, contentType);
    }

    private static int? ReadLiveVersion(string rootPath, string slug)
    {
        var livePath = Path.Combine(rootPath, slug, "live.json");
        if (!File.Exists(livePath))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(livePath));
            if (document.RootElement.TryGetProperty("liveVersion", out var version)
                && version.ValueKind == JsonValueKind.Number
                && version.TryGetInt32(out var live))
            {
                return live;
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private static bool IsSafeSlug(string slug) =>
        slug.Length is > 0 and <= 64
        && slug.All(c => char.IsLower(c) || char.IsDigit(c) || c == '-')
        && (char.IsLower(slug[0]) || char.IsDigit(slug[0]));
}
