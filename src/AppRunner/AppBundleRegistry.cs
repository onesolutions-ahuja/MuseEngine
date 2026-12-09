using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace AppRunner;

/// <summary>
/// Loads published app bundles and serves them. Each app version loads
/// into its own collectible AssemblyLoadContext, so a switch can unload
/// the old version after the new one is in place. Token checks use the
/// loaded app's own lifetime: its per-app lifetime when set, otherwise
/// the main platform token (4 hours).
///
/// Loading also loads the generated C# assembly (the .dll `dotnet
/// build` produced from the published .csproj) into the same load
/// context, so <see cref="RunHandlerAsync"/> can actually run the
/// generated event handlers. A bundle with no .dll — published before
/// the .csproj existed, or built with only the structural check — still
/// loads for static serving, but no handler can run from it.
/// </summary>
public sealed class AppBundleRegistry
{
    /// <summary>One loaded app version.</summary>
    public sealed record LoadedApp(
        PublishedAppBundle Bundle,
        AssemblyLoadContext LoadContext,
        DateTimeOffset LoadedAtUtc,
        Assembly? Assembly,
        IReadOnlyList<string> AllowedHandlers);

    /// <summary>Why a handler run did not happen.</summary>
    public enum RunHandlerError
    {
        None,
        UnknownApp,
        NoAssembly,
        UnknownMethod,
        BadArguments,
        Timeout,
        HandlerError,
    }

    /// <summary>The outcome of <see cref="RunHandlerAsync"/>.</summary>
    public sealed record HandlerRunResult(
        bool Success,
        JsonElement? Result,
        string? Error,
        RunHandlerError ErrorKind);

    /// <summary>Event methods the C# converter emits (page and component handlers).</summary>
    public static readonly IReadOnlySet<string> EventMethodNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "OnClick", "OnLoad", "OnChange", "OnSubmit", "OnFocus", "OnBlur", "OnActivate", "OnUnload",
    };

    /// <summary>How long a generated handler may run before the call times out.</summary>
    public static readonly TimeSpan HandlerTimeout = TimeSpan.FromSeconds(10);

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
    ///
    /// The generated assembly is loaded too: the .dll `dotnet build`
    /// produced from the published .csproj (bin/Release/net10.0). When
    /// there is no .dll, the bundle still loads for static serving, but
    /// <see cref="RunHandlerAsync"/> cannot run anything from it — the
    /// load is logged as a warning, not an error.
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
        var (assembly, allowed) = LoadAssembly(bundle, context);
        var loaded = new LoadedApp(bundle, context, DateTimeOffset.UtcNow, assembly, allowed);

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

    /// <summary>
    /// Runs one generated event handler: <paramref name="method"/> is
    /// "<c>ClassName.Event</c>", for example "HomePage.OnLoad" or
    /// "PayButtonComponent.OnClick". The method must be on the allowlist
    /// — a public event method the C# converter actually emitted for
    /// this app (see <see cref="LoadedApp.AllowedHandlers"/>) — and the
    /// handler takes no arguments, so <paramref name="args"/> must be
    /// empty. A handler that runs longer than
    /// <see cref="HandlerTimeout"/> (10 seconds) times out; the call
    /// returns, the handler thread keeps running (a synchronous method
    /// cannot be stopped mid-run), and the timeout is logged. A handler
    /// exception is caught and returned, never thrown into the host.
    /// </summary>
    public async Task<HandlerRunResult> RunHandlerAsync(
        string slug,
        string method,
        IReadOnlyDictionary<string, JsonElement>? args,
        TimeSpan? timeout = null)
    {
        if (!_loaded.TryGetValue(slug, out var loaded))
        {
            return new HandlerRunResult(false, null, $"No app '{slug}' is loaded.", RunHandlerError.UnknownApp);
        }

        if (loaded.Assembly is null)
        {
            return new HandlerRunResult(false, null,
                $"App '{slug}' v{loaded.Bundle.Version} was published without a compiled assembly (no .dll in the version folder), so no generated handler can run from it. Republish with dotnet installed so the build runs.",
                RunHandlerError.NoAssembly);
        }

        if (args is not null && args.Count > 0)
        {
            return new HandlerRunResult(false, null,
                "Generated handlers take no arguments. Send an empty args object.",
                RunHandlerError.BadArguments);
        }

        if (string.IsNullOrWhiteSpace(method))
        {
            return new HandlerRunResult(false, null, "A method name is required, for example 'HomePage.OnLoad'.", RunHandlerError.UnknownMethod);
        }

        // The allowlist is the whole check: a method runs only when the
        // converter emitted it for this app. Never invoke an arbitrary
        // method name from a request without this check.
        var allowed = loaded.AllowedHandlers.FirstOrDefault(
            h => h.Equals(method, StringComparison.OrdinalIgnoreCase));
        if (allowed is null)
        {
            return new HandlerRunResult(false, null,
                $"Method '{method}' is not a handler this app has. Handlers are: {string.Join(", ", loaded.AllowedHandlers)}.",
                RunHandlerError.UnknownMethod);
        }

        var dot = allowed.LastIndexOf('.');
        var className = allowed[..dot];
        var eventName = allowed[(dot + 1)..];

        object? target;
        MethodInfo methodInfo;
        try
        {
            (target, methodInfo) = ResolveHandler(loaded.Assembly, className, eventName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return new HandlerRunResult(false, null, ex.Message, RunHandlerError.UnknownMethod);
        }

        var limit = timeout ?? HandlerTimeout;
        using var timeoutSource = new CancellationTokenSource(limit);
        var runTask = Task.Run(() =>
        {
            try
            {
                var value = methodInfo.Invoke(target, null);
                return new HandlerRunResult(true, ToJson(value), null, RunHandlerError.None);
            }
            catch (TargetInvocationException ex)
            {
                var inner = ex.InnerException ?? ex;
                _logger?.LogWarning(inner, "Handler {Method} in app {Slug} threw.", method, slug);
                return new HandlerRunResult(false, null, $"Handler '{method}' failed: {inner.Message}", RunHandlerError.HandlerError);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Handler {Method} in app {Slug} threw.", method, slug);
                return new HandlerRunResult(false, null, $"Handler '{method}' failed: {ex.Message}", RunHandlerError.HandlerError);
            }
        }, timeoutSource.Token);

        var finished = await Task.WhenAny(runTask, Task.Delay(limit, timeoutSource.Token));
        if (finished == runTask)
        {
            return await runTask;
        }

        // The request times out, but the handler thread keeps running:
        // a synchronous method cannot be cancelled mid-run. Log it so a
        // stuck handler is visible instead of silent.
        _ = runTask.ContinueWith(
            t => _logger?.LogWarning(t.Exception, "Handler {Method} in app {Slug} finished after its {Timeout}s timeout.", method, slug, limit.TotalSeconds),
            TaskContinuationOptions.OnlyOnFaulted);
        return new HandlerRunResult(false, null,
            $"Handler '{method}' did not finish within {limit.TotalSeconds} seconds.",
            RunHandlerError.Timeout);
    }

    /// <summary>Finds the generated class and its event method, and builds the object to call it on.</summary>
    private static (object Target, MethodInfo Method) ResolveHandler(Assembly assembly, string className, string eventName)
    {
        Type? targetType = null;
        foreach (var type in SafeGetTypes(assembly))
        {
            if (type.Name.Equals(className, StringComparison.OrdinalIgnoreCase)
                && (type.Namespace ?? string.Empty).StartsWith("GeneratedApp", StringComparison.Ordinal))
            {
                targetType = type;
                break;
            }
        }

        if (targetType is null)
        {
            throw new InvalidOperationException($"Generated class '{className}' was not found in the app assembly.");
        }

        var method = targetType.GetMethod(eventName, BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        if (method is null)
        {
            throw new InvalidOperationException($"Generated class '{className}' has no public parameterless method '{eventName}'.");
        }

        // A component handler runs on the component, which belongs to a
        // page: build the page first and take the component from it, so
        // the handler's Page is set. A page handler runs on the page.
        object target;
        if (targetType.Namespace == "GeneratedApp.Components")
        {
            target = CreateComponentTarget(assembly, targetType);
        }
        else
        {
            target = Activator.CreateInstance(targetType)
                ?? throw new InvalidOperationException($"Could not create a '{className}'.");
        }

        return (target, method);
    }

    private static object CreateComponentTarget(Assembly assembly, Type componentType)
    {
        foreach (var pageType in SafeGetTypes(assembly))
        {
            if (pageType.Namespace != "GeneratedApp.Pages")
            {
                continue;
            }

            foreach (var property in pageType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.PropertyType != componentType || !property.CanRead)
                {
                    continue;
                }

                var page = Activator.CreateInstance(pageType)
                    ?? throw new InvalidOperationException($"Could not create a '{pageType.Name}'.");
                var component = property.GetValue(page)
                    ?? throw new InvalidOperationException($"Page '{pageType.Name}' has no '{componentType.Name}'.");
                return component;
            }
        }

        // No page owns this component (it should not happen for a
        // converted design): create it bare. Its Page will be null, so
        // a handler that touches Page will fail cleanly as a handler
        // error instead of crashing the host.
        return Activator.CreateInstance(componentType)
            ?? throw new InvalidOperationException($"Could not create a '{componentType.Name}'.");
    }

    private static JsonElement? ToJson(object? value)
    {
        if (value is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.SerializeToElement(value);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return JsonSerializer.SerializeToElement(value.ToString());
        }
    }

    /// <summary>
    /// Loads the generated .dll from the version folder into the app's
    /// load context, and lists the event handlers it contains (the
    /// allowlist for <see cref="RunHandlerAsync"/>). Null assembly and
    /// an empty allowlist when there is no .dll.
    /// </summary>
    private (Assembly? Assembly, IReadOnlyList<string> AllowedHandlers) LoadAssembly(
        PublishedAppBundle bundle,
        AssemblyLoadContext context)
    {
        var outputDirectory = Path.Combine(bundle.RootPath, "bin", "Release", "net10.0");
        if (!Directory.Exists(outputDirectory))
        {
            _logger?.LogWarning(
                "App {Slug} v{Version} has no bin/Release/net10.0 folder — it was published without a dotnet build. Static serving still works; generated handlers cannot run.",
                bundle.Slug, bundle.Version);
            return (null, []);
        }

        var candidates = Directory.GetFiles(outputDirectory, "*.dll", SearchOption.TopDirectoryOnly);
        if (candidates.Length == 0)
        {
            _logger?.LogWarning(
                "App {Slug} v{Version} has no compiled .dll — it was published without a dotnet build. Static serving still works; generated handlers cannot run.",
                bundle.Slug, bundle.Version);
            return (null, []);
        }

        // The generated assembly is <PascalCase(appName)>App.dll (the
        // name the publish builder gives the .csproj). Prefer it; when
        // it is not there, take the only .dll, or the first one.
        var wanted = ToPascalCase(bundle.AppName) + "App.dll";
        var dllPath = candidates.FirstOrDefault(
                c => Path.GetFileName(c).Equals(wanted, StringComparison.OrdinalIgnoreCase))
            ?? (candidates.Length == 1 ? candidates[0] : candidates.OrderBy(c => c, StringComparer.Ordinal).First());

        Assembly assembly;
        try
        {
            assembly = context.LoadFromAssemblyPath(Path.GetFullPath(dllPath));
        }
        catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or FileNotFoundException)
        {
            _logger?.LogWarning(ex,
                "App {Slug} v{Version} has a .dll that could not be loaded ({File}). Static serving still works; generated handlers cannot run.",
                bundle.Slug, bundle.Version, Path.GetFileName(dllPath));
            return (null, []);
        }

        var allowed = new List<string>();
        foreach (var type in SafeGetTypes(assembly))
        {
            var ns = type.Namespace ?? string.Empty;
            if (!ns.StartsWith("GeneratedApp", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (method.IsSpecialName || method.GetParameters().Length != 0)
                {
                    continue;
                }

                if (EventMethodNames.Contains(method.Name))
                {
                    allowed.Add(type.Name + "." + method.Name);
                }
            }
        }

        allowed.Sort(StringComparer.Ordinal);
        _logger?.LogInformation(
            "App {Slug} v{Version} loaded assembly {Assembly} with {Count} handler(s).",
            bundle.Slug, bundle.Version, Path.GetFileName(dllPath), allowed.Count);
        return (assembly, allowed);
    }

    /// <summary>All loadable types in an assembly, skipping the ones that cannot load.</summary>
    private static IEnumerable<Type> SafeGetTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null)!;
        }
    }

    private static string ToPascalCase(string name)
    {
        var parts = name.Split(new[] { ' ', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries);
        var builder = new StringBuilder();
        foreach (var part in parts)
        {
            var cleaned = new string(part.Where(char.IsLetterOrDigit).ToArray());
            if (cleaned.Length == 0)
            {
                continue;
            }

            builder.Append(char.ToUpperInvariant(cleaned[0]));
            if (cleaned.Length > 1)
            {
                builder.Append(cleaned[1..]);
            }
        }

        var result = builder.ToString();
        return result.Length == 0 ? "App" : result;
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
