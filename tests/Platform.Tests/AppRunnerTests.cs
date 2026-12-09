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
            for (var i = 0; i < 10 && weak.TryGetTarget(out _); i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Assert.False(weak.TryGetTarget(out _));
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
}
