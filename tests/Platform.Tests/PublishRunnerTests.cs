using PublishWorker;

namespace Platform.Tests;

/// <summary>
/// The publish runner: validate -> write files -> build -> flip live.
/// The live pointer moves ONLY after the build finishes, and Publish
/// blocks broken links and incomplete formulas.
/// NOTE: these tests need a ProjectReference from Platform.Tests to
/// PublishWorker (see MERGE-NOTES.md) — the reference is merge wiring,
/// not a code change.
/// </summary>
public sealed class PublishRunnerTests
{
    private static PublishJob Job(
        int version = 1,
        IReadOnlyList<PublishDiagnostic>? diagnostics = null,
        int? tokenLifetimeHours = 24) => new(
        AppId: "app-id",
        Slug: "till",
        AppName: "Till",
        Version: version,
        LandingPage: "Home",
        TokenLifetimeHours: tokenLifetimeHours,
        Files:
        [
            new PublishFile("AppConfig.cs", "public static class TillAppConfig\n{\n    public const string LandingPage = \"Home\";\n}\n"),
            new PublishFile("Pages/HomePage.cs", "public sealed class HomePage\n{\n    public string Name => \"Home\";\n}\n"),
        ],
        Diagnostics: diagnostics ?? []);

    private static string TempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "museengine-publish-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Publish_Writes_Files_And_Flips_Live_Only_After_Build()
    {
        var root = TempRoot();
        try
        {
            var live = new InMemoryLivePointerStore();
            var pipeline = new PublishPipeline(live, new StructuralAppBuilder());

            var result = await pipeline.PublishAsync(Job(), root);

            Assert.True(result.Success);
            Assert.Equal(1, result.LiveVersion);
            Assert.True(File.Exists(Path.Combine(root, "till", "v1", "AppConfig.cs")));
            Assert.True(File.Exists(Path.Combine(root, "till", "v1", "Pages", "HomePage.cs")));
            Assert.True(File.Exists(Path.Combine(root, "till", "v1", "app.json")));
            Assert.Equal(1, (await live.GetLiveAsync("till"))?.LiveVersion);
            Assert.Contains(result.Steps, s => s.Step == "build" && s.Success);
            Assert.Contains(result.Steps, s => s.Step == "flip-live" && s.Success);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task Publish_Blocked_By_Broken_Link_Writes_Nothing()
    {
        var root = TempRoot();
        try
        {
            var live = new InMemoryLivePointerStore();
            var pipeline = new PublishPipeline(live, new StructuralAppBuilder());
            var diagnostics = new[]
            {
                new PublishDiagnostic("BROKEN_LINK", "Links to a missing page.", "Home", "Back Button", "broken-link"),
            };

            var result = await pipeline.PublishAsync(Job(diagnostics: diagnostics), root);

            Assert.False(result.Success);
            Assert.Null(await live.GetLiveAsync("till"));
            Assert.False(Directory.Exists(Path.Combine(root, "till", "v1")));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task Publish_Blocked_By_Incomplete_Formula()
    {
        var root = TempRoot();
        try
        {
            var live = new InMemoryLivePointerStore();
            var pipeline = new PublishPipeline(live, new StructuralAppBuilder());
            var diagnostics = new[]
            {
                new PublishDiagnostic("INCOMPLETE_FORMULA", "Binding is not a complete @ path.", "Home", "Total Text", "incomplete-formula"),
            };

            var result = await pipeline.PublishAsync(Job(diagnostics: diagnostics), root);

            Assert.False(result.Success);
            Assert.Null(await live.GetLiveAsync("till"));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task Publish_Refuses_Protected_Version_Zero()
    {
        var root = TempRoot();
        try
        {
            var pipeline = new PublishPipeline(new InMemoryLivePointerStore(), new StructuralAppBuilder());

            var result = await pipeline.PublishAsync(Job(version: 0), root);

            Assert.False(result.Success);
            Assert.Contains(result.Steps, s => s.Step == "validate" && !s.Success);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task Failed_Build_Does_Not_Flip_Live()
    {
        var root = TempRoot();
        try
        {
            var live = new InMemoryLivePointerStore();
            var goodPipeline = new PublishPipeline(live, new StructuralAppBuilder());
            var first = await goodPipeline.PublishAsync(Job(version: 1), root);
            Assert.True(first.Success);

            var badPipeline = new PublishPipeline(live, new FailingBuilder());
            var second = await badPipeline.PublishAsync(Job(version: 2), root);

            Assert.False(second.Success);
            Assert.Equal(1, (await live.GetLiveAsync("till"))?.LiveVersion);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task Rollback_Restores_Previous_Live_Version()
    {
        var root = TempRoot();
        try
        {
            var live = new InMemoryLivePointerStore();
            var pipeline = new PublishPipeline(live, new StructuralAppBuilder());
            Assert.True((await pipeline.PublishAsync(Job(version: 1), root)).Success);
            Assert.True((await pipeline.PublishAsync(Job(version: 2), root)).Success);

            var rollback = await pipeline.RollbackAsync("till", root);

            Assert.True(rollback.Success);
            Assert.Equal(1, (await live.GetLiveAsync("till"))?.LiveVersion);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task File_Live_Pointer_Round_Trip()
    {
        var root = TempRoot();
        try
        {
            var store = new FileLivePointerStore(root);
            Assert.Null(await store.GetLiveAsync("till"));

            var previous = await store.FlipLiveAsync("till", 1);
            Assert.Null(previous);
            Assert.Equal(1, (await store.GetLiveAsync("till"))?.LiveVersion);

            previous = await store.FlipLiveAsync("till", 2);
            Assert.Equal(1, previous?.LiveVersion);
            Assert.Equal(1, (await store.GetLiveAsync("till"))?.PreviousVersion);
            Assert.True(File.Exists(Path.Combine(root, "till", "live.json")));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public void Structural_Builder_Rejects_Unbalanced_Braces()
    {
        var root = TempRoot();
        try
        {
            var versionDirectory = Path.Combine(root, "till", "v1");
            Directory.CreateDirectory(versionDirectory);
            File.WriteAllText(Path.Combine(versionDirectory, "app.json"), "{}");
            File.WriteAllText(Path.Combine(versionDirectory, "Bad.cs"), "public sealed class Bad\n{\n");

            var result = new StructuralAppBuilder().BuildAsync(versionDirectory).GetAwaiter().GetResult();

            Assert.False(result.Success);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private sealed class FailingBuilder : IAppBuilder
    {
        public Task<BuildResult> BuildAsync(string versionDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult(new BuildResult(false, "Simulated build failure."));
    }
}
