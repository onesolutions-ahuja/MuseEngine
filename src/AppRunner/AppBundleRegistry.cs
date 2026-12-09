using System.Runtime.Loader;
using Microsoft.Extensions.Logging;

namespace AppRunner;

/// <summary>
/// Loads published app bundles and serves them. Each app version loads
/// into its own collectible AssemblyLoadContext, so a switch can unload
/// the old version after the new one is in place. Token checks use the
/// loaded app's own lifetime: its per-app lifetime when set, otherwise
/// the main platform token (4 hours).
/// </summary>
public sealed class AppBundleRegistry
{
    /// <summary>One loaded app version.</summary>
    public sealed record LoadedApp(
        PublishedAppBundle Bundle,
        AssemblyLoadContext LoadContext,
        DateTimeOffset LoadedAtUtc);

    private readonly Dictionary<string, LoadedApp> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _unloadedContextNames = new();
    private readonly ILogger<AppBundleRegistry>? _logger;

    public AppBundleRegistry(ILogger<AppBundleRegistry>? logger = null)
    {
        _logger = logger;
    }

    /// <summary>Every app version currently loaded.</summary>
    public IReadOnlyCollection<LoadedApp> Loaded => _loaded.Values.ToList();

    /// <summary>Names of load contexts that have been unloaded, for diagnostics.</summary>
    public IReadOnlyList<string> UnloadedContextNames => _unloadedContextNames;

    /// <summary>The load context unloaded most recently, if any — kept as a weak reference so tests can prove it was collected.</summary>
    public WeakReference<AssemblyLoadContext>? LastUnloadedContext { get; private set; }

    public bool TryGet(string slug, out LoadedApp? app) => _loaded.TryGetValue(slug, out app);

    /// <summary>
    /// Loads a bundle. The same slug and version loaded twice returns the
    /// existing load. Loading a new version of a loaded app switches to
    /// it and unloads the old version afterwards.
    /// </summary>
    public LoadedApp Load(PublishedAppBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);

        if (_loaded.TryGetValue(bundle.Slug, out var existing) && existing.Bundle.Version == bundle.Version)
        {
            return existing;
        }

        ValidateBundle(bundle);

        var context = new AssemblyLoadContext($"app-{bundle.Slug}-v{bundle.Version}", isCollectible: true);
        var loaded = new LoadedApp(bundle, context, DateTimeOffset.UtcNow);

        var previous = _loaded.TryGetValue(bundle.Slug, out var old) ? old : null;
        _loaded[bundle.Slug] = loaded;
        _logger?.LogInformation("Loaded {Slug} v{Version} into its own load context.", bundle.Slug, bundle.Version);

        // The new version is in place first; only then is the old one unloaded.
        if (previous is not null)
        {
            UnloadContext(previous);
        }

        return loaded;
    }

    /// <summary>Switches a loaded app to a new bundle version, unloading the old version after the switch.</summary>
    public LoadedApp SwitchTo(PublishedAppBundle bundle) => Load(bundle);

    /// <summary>Unloads a loaded app. False when it was not loaded.</summary>
    public bool Unload(string slug)
    {
        if (!_loaded.TryGetValue(slug, out var loaded))
        {
            return false;
        }

        _loaded.Remove(slug);
        UnloadContext(loaded);
        return true;
    }

    private void UnloadContext(LoadedApp loaded)
    {
        var name = loaded.LoadContext.Name ?? loaded.Bundle.Slug;
        _unloadedContextNames.Add(name);
        LastUnloadedContext = new WeakReference<AssemblyLoadContext>(loaded.LoadContext);
        loaded.LoadContext.Unload();
        _logger?.LogInformation("Unloaded {Slug} v{Version}.", loaded.Bundle.Slug, loaded.Bundle.Version);
    }

    /// <summary>The token lifetime for a loaded app, or null when it is not loaded.</summary>
    public TimeSpan? TokenLifetimeFor(string slug) =>
        _loaded.TryGetValue(slug, out var loaded) ? loaded.Bundle.TokenLifetime : null;

    /// <summary>
    /// True when a token issued at issuedAtUtc has run out for this app.
    /// An app that is not loaded is treated as expired: fail closed.
    /// </summary>
    public bool IsTokenExpired(string slug, DateTimeOffset issuedAtUtc, DateTimeOffset? nowUtc = null)
    {
        if (!_loaded.TryGetValue(slug, out var loaded))
        {
            return true;
        }

        return loaded.Bundle.IsTokenExpired(issuedAtUtc, nowUtc);
    }

    private static void ValidateBundle(PublishedAppBundle bundle)
    {
        if (string.IsNullOrWhiteSpace(bundle.Slug))
        {
            throw new InvalidOperationException("A published app bundle needs a slug.");
        }

        if (!Directory.Exists(bundle.RootPath))
        {
            throw new InvalidOperationException($"App folder '{bundle.RootPath}' does not exist.");
        }

        if (!File.Exists(Path.Combine(bundle.RootPath, "app.json")))
        {
            throw new InvalidOperationException($"App folder '{bundle.RootPath}' has no app.json manifest.");
        }

        if (bundle.Files.Count == 0)
        {
            throw new InvalidOperationException($"App bundle '{bundle.Slug}' v{bundle.Version} lists no files.");
        }

        foreach (var file in bundle.Files)
        {
            var path = Path.Combine(bundle.RootPath, file.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                throw new InvalidOperationException($"App bundle '{bundle.Slug}' v{bundle.Version} lists '{file}', but the file is missing.");
            }
        }
    }
}
