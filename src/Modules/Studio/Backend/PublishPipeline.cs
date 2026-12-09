using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Platform.Modules.Studio;

/// <summary>One file in a published app folder, by relative path.</summary>
public sealed record PublishFile(string RelativePath, string Content);

/// <summary>
/// A problem found in a design. Kind matches the Studio contract:
/// broken-link, incomplete-formula or error. Any of these blocks Publish.
/// </summary>
public sealed record PublishDiagnostic(
    string Code,
    string Message,
    string? PageName,
    string? ComponentName,
    string Kind);

/// <summary>
/// One publish job: a saved app version, already converted to files by
/// the converters (C# from the C# converter, TypeScript from the TS
/// converter, CSS from the CSS converter), plus the diagnostics the
/// converters reported. The pipeline refuses the job when any diagnostic
/// blocks Publish.
/// </summary>
public sealed record PublishBundleJob(
    string AppId,
    string Slug,
    string AppName,
    int Version,
    string LandingPage,
    int? TokenLifetimeHours,
    IReadOnlyList<PublishFile> Files,
    IReadOnlyList<PublishDiagnostic> Diagnostics);

/// <summary>One step of a publish run, for the log and the result.</summary>
public sealed record PublishStepResult(string Step, bool Success, string? Detail);

/// <summary>
/// Result of a publish run. LiveVersion is the version now live after
/// this run (or the version that was already live when the run failed).
/// </summary>
public sealed record PublishResult(
    bool Success,
    string AppId,
    int Version,
    int? LiveVersion,
    IReadOnlyList<PublishStepResult> Steps,
    string? Error);

/// <summary>The live pointer: which version of an app is live right now.</summary>
public sealed record LivePointer(int LiveVersion, int? PreviousVersion, DateTimeOffset FlippedAtUtc);

/// <summary>
/// Stores the live pointer for each app. The pointer is flipped only
/// after the build finishes — never before.
/// </summary>
public interface ILivePointerStore
{
    Task<LivePointer?> GetLiveAsync(string slug, CancellationToken cancellationToken = default);

    /// <summary>Flips the live pointer to the version. Returns the previous pointer, if any.</summary>
    Task<LivePointer?> FlipLiveAsync(string slug, int version, CancellationToken cancellationToken = default);
}

/// <summary>Live pointer stored as live.json next to the version folders.</summary>
public sealed class FileLivePointerStore : ILivePointerStore
{
    private readonly string _rootPath;

    public FileLivePointerStore(string rootPath)
    {
        _rootPath = rootPath;
    }

    public async Task<LivePointer?> GetLiveAsync(string slug, CancellationToken cancellationToken = default)
    {
        var path = LivePath(slug);
        if (!File.Exists(path))
        {
            return null;
        }

        var json = await File.ReadAllTextAsync(path, cancellationToken);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var previous = root.TryGetProperty("previousVersion", out var previousElement) &&
            previousElement.ValueKind == JsonValueKind.Number
            ? previousElement.GetInt32()
            : (int?)null;
        return new LivePointer(
            root.GetProperty("liveVersion").GetInt32(),
            previous,
            root.GetProperty("flippedAtUtc").GetDateTimeOffset());
    }

    public async Task<LivePointer?> FlipLiveAsync(string slug, int version, CancellationToken cancellationToken = default)
    {
        var previous = await GetLiveAsync(slug, cancellationToken);
        Directory.CreateDirectory(AppDirectory(slug));

        var pointer = new LivePointer(version, previous?.LiveVersion, DateTimeOffset.UtcNow);
        var json = JsonSerializer.Serialize(new
        {
            slug,
            liveVersion = pointer.LiveVersion,
            previousVersion = pointer.PreviousVersion,
            flippedAtUtc = pointer.FlippedAtUtc,
        });

        // Write to a temp file, then move over the old pointer, so a crash
        // mid-write never leaves a half-written live.json.
        var path = LivePath(slug);
        var tempPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(tempPath, json, cancellationToken);
        File.Move(tempPath, path, overwrite: true);
        return previous;
    }

    private string AppDirectory(string slug) => Path.Combine(_rootPath, slug);

    private string LivePath(string slug) => Path.Combine(AppDirectory(slug), "live.json");
}

/// <summary>In-memory live pointer, for tests.</summary>
public sealed class InMemoryLivePointerStore : ILivePointerStore
{
    private readonly Dictionary<string, LivePointer> _live = new(StringComparer.OrdinalIgnoreCase);

    public Task<LivePointer?> GetLiveAsync(string slug, CancellationToken cancellationToken = default) =>
        Task.FromResult(_live.TryGetValue(slug, out var pointer) ? pointer : null);

    public Task<LivePointer?> FlipLiveAsync(string slug, int version, CancellationToken cancellationToken = default)
    {
        _live.TryGetValue(slug, out var previous);
        var pointer = new LivePointer(version, previous?.LiveVersion, DateTimeOffset.UtcNow);
        _live[slug] = pointer;
        return Task.FromResult<LivePointer?>(previous);
    }
}

/// <summary>
/// The publish pipeline: validate -> write files -> build -> flip live.
/// The live pointer is flipped ONLY after the build finishes. A failed
/// validation or a failed build leaves the live pointer exactly as it was.
/// Version 0 is protected and is never published; versions run 1 to 10.
///
/// This is the only publish path. It used to live in the standalone
/// PublishWorker project; that worker is gone, and the in-process
/// publisher in Platform.Api (StudioPublishService) is the only caller.
/// </summary>
public sealed class PublishPipeline
{
    /// <summary>Max versions kept per app (version 0 protected, 1 to 10 saved).</summary>
    public const int MaxVersions = 10;

    /// <summary>Version 0 is protected and is never published over.</summary>
    public const int ProtectedVersion = 0;

    private readonly ILivePointerStore _livePointer;
    private readonly IAppBuilder _builder;
    private readonly ILogger<PublishPipeline>? _logger;

    public PublishPipeline(ILivePointerStore livePointer, IAppBuilder builder, ILogger<PublishPipeline>? logger = null)
    {
        _livePointer = livePointer;
        _builder = builder;
        _logger = logger;
    }

    public async Task<PublishResult> PublishAsync(PublishBundleJob job, string rootPath, CancellationToken cancellationToken = default)
    {
        var steps = new List<PublishStepResult>();

        var liveBefore = await _livePointer.GetLiveAsync(job.Slug, cancellationToken);

        // Step 1: validate. Nothing is written when validation fails.
        var validationError = Validate(job);
        steps.Add(new PublishStepResult("validate", validationError is null, validationError));
        if (validationError is not null)
        {
            _logger?.LogWarning("Publish of {Slug} v{Version} refused: {Error}", job.Slug, job.Version, validationError);
            return new PublishResult(false, job.AppId, job.Version, liveBefore?.LiveVersion, steps, validationError);
        }

        // Step 2: write the files into the version folder.
        var versionDirectory = Path.Combine(rootPath, job.Slug, $"v{job.Version}");
        var stagingDirectory = Path.Combine(rootPath, job.Slug, $"v{job.Version}.tmp-{Guid.NewGuid():N}");
        try
        {
            if (Directory.Exists(versionDirectory))
            {
                if (liveBefore?.LiveVersion == job.Version)
                {
                    var liveError = $"Version {job.Version} of '{job.Slug}' is live. Publish a new version instead of replacing the live one.";
                    steps.Add(new PublishStepResult("write-files", false, liveError));
                    return new PublishResult(false, job.AppId, job.Version, liveBefore.LiveVersion, steps, liveError);
                }

                Directory.Delete(versionDirectory, recursive: true);
            }

            Directory.CreateDirectory(stagingDirectory);
            foreach (var file in job.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = file.RelativePath.Replace('/', Path.DirectorySeparatorChar);
                if (Path.IsPathRooted(relativePath) || relativePath.Split(Path.DirectorySeparatorChar).Contains(".."))
                {
                    throw new InvalidOperationException($"Refusing to write outside the app folder: '{file.RelativePath}'.");
                }

                var target = Path.Combine(stagingDirectory, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllTextAsync(target, file.Content, cancellationToken);
            }

            await File.WriteAllTextAsync(
                Path.Combine(stagingDirectory, "app.json"),
                JsonSerializer.Serialize(new
                {
                    appId = job.AppId,
                    slug = job.Slug,
                    appName = job.AppName,
                    version = job.Version,
                    landingPage = job.LandingPage,
                    tokenLifetimeHours = job.TokenLifetimeHours,
                    files = job.Files.Select(f => f.RelativePath).ToList(),
                    publishedAtUtc = DateTimeOffset.UtcNow,
                }),
                cancellationToken);

            Directory.Move(stagingDirectory, versionDirectory);
            steps.Add(new PublishStepResult("write-files", true, $"{job.Files.Count} file(s) written to v{job.Version}."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (Directory.Exists(stagingDirectory))
            {
                Directory.Delete(stagingDirectory, recursive: true);
            }

            steps.Add(new PublishStepResult("write-files", false, ex.Message));
            return new PublishResult(false, job.AppId, job.Version, liveBefore?.LiveVersion, steps, ex.Message);
        }

        // Step 3: build. The live pointer does not move until this passes.
        var build = await _builder.BuildAsync(versionDirectory, cancellationToken);
        steps.Add(new PublishStepResult("build", build.Success, build.Detail));
        if (!build.Success)
        {
            _logger?.LogWarning("Publish of {Slug} v{Version} failed to build: {Detail}", job.Slug, job.Version, build.Detail);
            return new PublishResult(false, job.AppId, job.Version, liveBefore?.LiveVersion, steps, build.Detail);
        }

        // Step 4: flip the live pointer — only now that the build finished.
        var previous = await _livePointer.FlipLiveAsync(job.Slug, job.Version, cancellationToken);
        steps.Add(new PublishStepResult(
            "flip-live",
            true,
            previous is null
                ? $"v{job.Version} is now live (first published version)."
                : $"v{job.Version} is now live (was v{previous.LiveVersion})."));
        _logger?.LogInformation("Published {Slug} v{Version}. Live version is now v{Version}.", job.Slug, job.Version, job.Version);

        return new PublishResult(true, job.AppId, job.Version, job.Version, steps, null);
    }

    /// <summary>Moves the live pointer back to the previous version, if the version folder still exists.</summary>
    public async Task<PublishResult> RollbackAsync(string slug, string rootPath, CancellationToken cancellationToken = default)
    {
        var live = await _livePointer.GetLiveAsync(slug, cancellationToken);
        if (live?.PreviousVersion is null)
        {
            return new PublishResult(false, slug, live?.LiveVersion ?? 0, live?.LiveVersion, [], "No previous version to roll back to.");
        }

        var previousDirectory = Path.Combine(rootPath, slug, $"v{live.PreviousVersion.Value}");
        if (!Directory.Exists(previousDirectory))
        {
            return new PublishResult(false, slug, live.LiveVersion, live.LiveVersion, [], $"Version {live.PreviousVersion.Value} folder is gone, so it cannot be made live again.");
        }

        await _livePointer.FlipLiveAsync(slug, live.PreviousVersion.Value, cancellationToken);
        return new PublishResult(true, slug, live.PreviousVersion.Value, live.PreviousVersion.Value,
            [new PublishStepResult("flip-live", true, $"Rolled back to v{live.PreviousVersion.Value}.")], null);
    }

    /// <summary>Returns the first blocking problem, or null when the job may publish.</summary>
    private static string? Validate(PublishBundleJob job)
    {
        if (string.IsNullOrWhiteSpace(job.AppId))
        {
            return "The publish job has no app id.";
        }

        if (string.IsNullOrWhiteSpace(job.Slug))
        {
            return "The publish job has no app slug.";
        }

        if (job.Version == ProtectedVersion)
        {
            return "Version 0 is protected and can never be published over.";
        }

        if (job.Version < 1 || job.Version > MaxVersions)
        {
            return $"Version must be between 1 and {MaxVersions}.";
        }

        if (job.TokenLifetimeHours is < 1)
        {
            return "The per-app token lifetime must be at least 1 hour.";
        }

        if (job.Files.Count == 0)
        {
            return "The publish job has no files.";
        }

        // Publish blocks broken links and incomplete formulas. Save never
        // blocks, but a publish with these problems must not go live.
        var blocking = job.Diagnostics.FirstOrDefault(d =>
            d.Kind is "broken-link" or "incomplete-formula" or "error");
        if (blocking is not null)
        {
            return $"Publish blocked by {blocking.Kind}: {blocking.Message}";
        }

        return null;
    }
}
