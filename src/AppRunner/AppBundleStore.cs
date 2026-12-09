using System.Text.Json;

namespace AppRunner;

/// <summary>
/// Reads published app bundles from disk: the version folders the Publish
/// Worker writes, each with an app.json manifest. Returns null when a
/// folder is not a bundle, instead of throwing — a half-written folder
/// is skipped, never served.
/// </summary>
public sealed class AppBundleStore
{
    /// <summary>Reads one version folder. Null when it is not a bundle.</summary>
    public PublishedAppBundle? LoadFromDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        var manifestPath = Path.Combine(directory, "app.json");
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = document.RootElement;

            var tokenLifetimeHours = root.TryGetProperty("tokenLifetimeHours", out var tokenElement) &&
                tokenElement.ValueKind == JsonValueKind.Number
                ? tokenElement.GetInt32()
                : (int?)null;

            var files = root.TryGetProperty("files", out var filesElement) &&
                filesElement.ValueKind == JsonValueKind.Array
                ? filesElement.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .ToList()
                : new List<string>();

            return new PublishedAppBundle(
                root.GetProperty("appId").GetString() ?? string.Empty,
                root.GetProperty("slug").GetString() ?? string.Empty,
                root.GetProperty("appName").GetString() ?? string.Empty,
                root.GetProperty("version").GetInt32(),
                root.GetProperty("landingPage").GetString() ?? string.Empty,
                tokenLifetimeHours,
                directory,
                files);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Reads the live version of an app (from live.json), or null when nothing is live.</summary>
    public PublishedAppBundle? LoadLiveVersion(string bundlesRoot, string slug)
    {
        var livePath = Path.Combine(bundlesRoot, slug, "live.json");
        if (!File.Exists(livePath))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(livePath));
            var version = document.RootElement.GetProperty("liveVersion").GetInt32();
            return LoadFromDirectory(Path.Combine(bundlesRoot, slug, $"v{version}"));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Every app folder under the bundles root that has a live version.</summary>
    public IReadOnlyList<PublishedAppBundle> LoadAllLive(string bundlesRoot)
    {
        var bundles = new List<PublishedAppBundle>();
        if (!Directory.Exists(bundlesRoot))
        {
            return bundles;
        }

        foreach (var slugDirectory in Directory.GetDirectories(bundlesRoot))
        {
            var bundle = LoadLiveVersion(bundlesRoot, Path.GetFileName(slugDirectory));
            if (bundle is not null)
            {
                bundles.Add(bundle);
            }
        }

        return bundles;
    }
}
