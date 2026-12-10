using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using AppRunner;

namespace Platform.Tests;

/// <summary>
/// The App Runner: loads a published bundle into its own load context,
/// serves it, applies the app's token lifetime, and unloads the old
/// version after a switch.
/// NOTE: these tests need a ProjectReference from Platform.Tests to
/// AppRunner (see MERGE-NOTES.md) — the reference is merge wiring,
/// not a code change.
/// </summary>
public sealed class AppRunnerTests
{
    private static string WriteBundle(string root, string slug, int version, int? tokenLifetimeHours)
    {
        var directory = Path.Combine(root, slug, $"v{version}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, "app.json"),
            "{\n" +
            $"  \"appId\": \"app-id\",\n  \"slug\": \"{slug}\",\n  \"appName\": \"Till\",\n  \"version\": {version},\n" +
            $"  \"landingPage\": \"Home\",\n  \"tokenLifetimeHours\": {(tokenLifetimeHours is null ? "null" : tokenLifetimeHours.Value.ToString())},\n" +
            "  \"files\": [\"AppConfig.cs\"]\n}");
        File.WriteAllText(Path.Combine(directory, "AppConfig.cs"), "public static class TillAppConfig\n{\n}\n");
        return directory;
    }

    private static string TempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "museengine-apprunner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>
    /// Checks whether an unloaded load context is still alive. This
    /// must be a separate non-inlined method: calling
    /// <c>weak.TryGetTarget(out _)</c> directly in the test keeps the
    /// returned strong reference alive in the test method's frame, so
    /// the context can never be collected while the test is running
    /// and the unload check always fails.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAlive(WeakReference<AssemblyLoadContext> weak) => weak.TryGetTarget(out _);

    [Fact]
    public void Load_Then_Switch_Unloads_The_Old_Version()
    {
        var root = TempRoot();
        try
        {
            var store = new AppBundleStore();
            var registry = new AppBundleRegistry();

            var first = store.LoadFromDirectory(WriteBundle(root, "till", 1, 24));
            var second = store.LoadFromDirectory(WriteBundle(root, "till", 2, 24));
            Assert.NotNull(first);
            Assert.NotNull(second);

            registry.Load(first!);
            var loaded = registry.Load(second!);

            Assert.Equal(2, loaded.Bundle.Version);
            Assert.Single(registry.Loaded);
            Assert.Contains("app-till-v1", registry.UnloadedContextNames);

            var weak = registry.LastUnloadedContext;
            Assert.NotNull(weak);
            for (var i = 0; i < 10 && IsAlive(weak); i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Assert.False(IsAlive(weak));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Per_App_Token_Lifetime_Beats_The_Main_Token()
    {
        var root = TempRoot();
        try
        {
            var store = new AppBundleStore();
            var registry = new AppBundleRegistry();
            var bundle = store.LoadFromDirectory(WriteBundle(root, "till", 1, 24));
            Assert.NotNull(bundle);
            registry.Load(bundle!);

            var issued = DateTimeOffset.UtcNow;
            Assert.Equal(TimeSpan.FromHours(24), registry.TokenLifetimeFor("till"));
            Assert.False(registry.IsTokenExpired("till", issued.AddHours(-23), issued));
            Assert.True(registry.IsTokenExpired("till", issued.AddHours(-25), issued));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void No_Per_App_Lifetime_Means_The_Main_Four_Hour_Token()
    {
        var root = TempRoot();
        try
        {
            var store = new AppBundleStore();
            var registry = new AppBundleRegistry();
            var bundle = store.LoadFromDirectory(WriteBundle(root, "till", 1, null));
            Assert.NotNull(bundle);
            registry.Load(bundle!);

            var issued = DateTimeOffset.UtcNow;
            Assert.Equal(TimeSpan.FromHours(4), registry.TokenLifetimeFor("till"));
            Assert.False(registry.IsTokenExpired("till", issued.AddHours(-3), issued));
            Assert.True(registry.IsTokenExpired("till", issued.AddHours(-5), issued));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Unknown_App_Token_Is_Treated_As_Expired()
    {
        var registry = new AppBundleRegistry();

        Assert.Null(registry.TokenLifetimeFor("missing"));
        Assert.True(registry.IsTokenExpired("missing", DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Store_Returns_Null_For_A_Folder_That_Is_Not_A_Bundle()
    {
        var root = TempRoot();
        try
        {
            var store = new AppBundleStore();
            Assert.Null(store.LoadFromDirectory(root));
            Assert.Null(store.LoadLiveVersion(root, "till"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RunHandler_Unknown_App()
    {
        var registry = new AppBundleRegistry();

        var result = await registry.RunHandlerAsync("missing", "HomePage.OnLoad", null);

        Assert.False(result.Success);
        Assert.Equal(AppBundleRegistry.RunHandlerError.UnknownApp, result.ErrorKind);
    }

    [Fact]
    public async Task RunHandler_Bundle_Without_An_Assembly_Cannot_Run()
    {
        var root = TempRoot();
        try
        {
            var store = new AppBundleStore();
            var registry = new AppBundleRegistry();
            var bundle = store.LoadFromDirectory(WriteBundle(root, "till", 1, 24));
            Assert.NotNull(bundle);
            var loaded = registry.Load(bundle!);

            // No bin/Release/net10.0 folder: published before the
            // .csproj existed, or with only the structural check.
            Assert.Null(loaded.Assembly);
            Assert.Empty(loaded.AllowedHandlers);

            var result = await registry.RunHandlerAsync("till", "HomePage.OnLoad", null);

            Assert.False(result.Success);
            Assert.Equal(AppBundleRegistry.RunHandlerError.NoAssembly, result.ErrorKind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RunHandler_Unknown_Method_Is_Refused()
    {
        var root = TempRoot();
        try
        {
            // Load a real assembly that holds no generated handlers:
            // the test assembly itself. The allowlist is empty, so
            // every method is unknown — the registry never invokes an
            // arbitrary method name from a request.
            var directory = Path.Combine(root, "till", "v1", "bin", "Release", "net10.0");
            Directory.CreateDirectory(directory);
            var testAssembly = typeof(AppRunnerTests).Assembly.Location;
            File.Copy(testAssembly, Path.Combine(directory, "Platform.Tests.dll"), overwrite: true);
            File.WriteAllText(
                Path.Combine(root, "till", "v1", "app.json"),
                "{\n" +
                "  \"appId\": \"app-id\",\n  \"slug\": \"till\",\n  \"appName\": \"Till\",\n  \"version\": 1,\n" +
                "  \"landingPage\": \"Home\",\n  \"tokenLifetimeHours\": 24,\n" +
                "  \"files\": [\"AppConfig.cs\", \"bin/Release/net10.0/Platform.Tests.dll\"]\n}");
            File.WriteAllText(Path.Combine(root, "till", "v1", "AppConfig.cs"), "public static class TillAppConfig\n{\n}\n");

            var store = new AppBundleStore();
            var registry = new AppBundleRegistry();
            var bundle = store.LoadFromDirectory(Path.Combine(root, "till", "v1"));
            Assert.NotNull(bundle);
            var loaded = registry.Load(bundle!);

            Assert.NotNull(loaded.Assembly);
            Assert.Empty(loaded.AllowedHandlers);

            var result = await registry.RunHandlerAsync("till", "HomePage.OnLoad", null);

            Assert.False(result.Success);
            Assert.Equal(AppBundleRegistry.RunHandlerError.UnknownMethod, result.ErrorKind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RunHandler_Runs_A_Generated_Handler_End_To_End()
    {
        if (!await Platform.Modules.Studio.DotNetAppBuilder.IsAvailableAsync())
        {
            // No dotnet on this machine: the generated app cannot be
            // compiled here, so there is no assembly to run. CI (and a
            // developer PC) has dotnet, so this runs there.
            return;
        }

        var root = TempRoot();
        try
        {
            // A design with real code: a page OnLoad that uses a page
            // declaration, and a button OnClick with its own Dim.
            var design = JsonSerializer.Deserialize<JsonElement>("""
                {
                    "id": "app-1", "name": "Till", "slug": "till",
                    "landingPageId": "home", "tokenLifetimeHours": 24,
                    "pages": [
                        {
                            "id": "home", "name": "Home", "isLandingPage": true,
                            "layout": "desktop", "width": 1280, "height": 800,
                            "events": { "OnLoad": "Total = Total + 1" },
                            "declarations": "Dim Total As Integer",
                            "components": [
                                {
                                    "id": "pay", "type": "button", "parentId": null, "name": "Pay",
                                    "x": 10, "y": 10, "width": 120, "height": 40,
                                    "style": {}, "props": { "label": "Pay" },
                                    "bindings": {}, "events": { "OnClick": "Dim X As Integer\nX = 2" }
                                }
                            ]
                        }
                    ]
                }
                """);
            var built = new Platform.Modules.Studio.StudioPublishBuilder(
                new Platform.Modules.Studio.Converter.CSharp.CSharpConverter()).Build(design, "Till", "till", 1);
            Assert.True(built.Success, string.Join("; ", built.Diagnostics.Select(d => d.Message)));

            // Write the version folder the way the pipeline does, then
            // run the real build on it.
            var versionDirectory = Path.Combine(root, "till", "v1");
            Directory.CreateDirectory(versionDirectory);
            foreach (var file in built.Files)
            {
                var target = Path.Combine(versionDirectory, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllTextAsync(target, file.Content);
            }

            // The pipeline writes the final app.json with the file list.
            var manifest = JsonSerializer.Serialize(new
            {
                appId = "app-id",
                slug = "till",
                appName = "Till",
                version = 1,
                landingPage = "Home",
                tokenLifetimeHours = 24,
                files = built.Files.Select(f => f.RelativePath).ToList(),
                publishedAtUtc = DateTimeOffset.UtcNow,
            });
            await File.WriteAllTextAsync(Path.Combine(versionDirectory, "app.json"), manifest);

            var build = await new Platform.Modules.Studio.DotNetAppBuilder().BuildAsync(versionDirectory);
            Assert.True(build.Success, build.Detail);
            Assert.True(File.Exists(Path.Combine(versionDirectory, "bin", "Release", "net10.0", "TillApp.dll")));

            var store = new AppBundleStore();
            var registry = new AppBundleRegistry();
            var bundle = store.LoadFromDirectory(versionDirectory);
            Assert.NotNull(bundle);
            var loaded = registry.Load(bundle!);

            Assert.NotNull(loaded.Assembly);
            Assert.Contains("HomePage.OnLoad", loaded.AllowedHandlers);
            Assert.Contains("PayComponent.OnClick", loaded.AllowedHandlers);

            var pageRun = await registry.RunHandlerAsync("till", "HomePage.OnLoad", null);
            Assert.True(pageRun.Success, pageRun.Error);
            Assert.Equal(AppBundleRegistry.RunHandlerError.None, pageRun.ErrorKind);

            var buttonRun = await registry.RunHandlerAsync("till", "PayComponent.OnClick", null);
            Assert.True(buttonRun.Success, buttonRun.Error);

            // A method the converter never emitted is refused, even
            // though the class exists.
            var unknown = await registry.RunHandlerAsync("till", "HomePage.OnUnload", null);
            Assert.False(unknown.Success);
            Assert.Equal(AppBundleRegistry.RunHandlerError.UnknownMethod, unknown.ErrorKind);

            // Handlers take no arguments.
            var withArgs = await registry.RunHandlerAsync(
                "till",
                "HomePage.OnLoad",
                new Dictionary<string, JsonElement> { ["x"] = JsonSerializer.SerializeToElement(1) });
            Assert.False(withArgs.Success);
            Assert.Equal(AppBundleRegistry.RunHandlerError.BadArguments, withArgs.ErrorKind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
