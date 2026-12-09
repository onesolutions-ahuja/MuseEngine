using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PublishWorker;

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

/// <summary>Result of a build step.</summary>
public sealed record BuildResult(bool Success, string? Detail);

/// <summary>Builds a published app folder. The live pointer is flipped only when this succeeds.</summary>
public interface IAppBuilder
{
    Task<BuildResult> BuildAsync(string versionDirectory, CancellationToken cancellationToken = default);
}

/// <summary>
/// Structural build check: the app folder must hold a manifest, at least
/// one file, no empty files, and every .cs file must have balanced
/// brackets (ignoring strings and comments). This is the check that runs
/// where dotnet is not installed; a build host should use DotNetAppBuilder.
/// </summary>
public sealed class StructuralAppBuilder : IAppBuilder
{
    public Task<BuildResult> BuildAsync(string versionDirectory, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(Path.Combine(versionDirectory, "app.json")))
        {
            return Task.FromResult(new BuildResult(false, "app.json is missing from the app folder."));
        }

        var files = Directory.GetFiles(versionDirectory, "*", SearchOption.AllDirectories);
        if (files.Length == 0)
        {
            return Task.FromResult(new BuildResult(false, "The app folder is empty."));
        }

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (new FileInfo(file).Length == 0)
            {
                return Task.FromResult(new BuildResult(false, $"File '{Path.GetFileName(file)}' is empty."));
            }

            if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                !HasBalancedBrackets(File.ReadAllText(file), out var problem))
            {
                return Task.FromResult(new BuildResult(false, $"File '{Path.GetFileName(file)}' has a problem: {problem}."));
            }
        }

        return Task.FromResult(new BuildResult(true, $"{files.Length} file(s) checked."));
    }

    internal static bool HasBalancedBrackets(string source, out string? problem)
    {
        var stack = new Stack<char>();
        var inString = false;
        var inChar = false;
        var inLineComment = false;
        var inBlockComment = false;
        var escaped = false;

        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            var next = i + 1 < source.Length ? source[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n')
                {
                    inLineComment = false;
                }

                continue;
            }

            if (inBlockComment)
            {
                if (c == '*' && next == '/')
                {
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (inChar)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '\'')
                {
                    inChar = false;
                }

                continue;
            }

            if (c == '/' && next == '/')
            {
                inLineComment = true;
                i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            if (c == '"')
            {
                inString = true;
                continue;
            }

            if (c == '\'')
            {
                inChar = true;
                continue;
            }

            if (c is '(' or '{' or '[')
            {
                stack.Push(c);
                continue;
            }

            if (c is ')' or '}' or ']')
            {
                var expected = c switch { ')' => '(', '}' => '{', _ => '[' };
                if (stack.Count == 0 || stack.Pop() != expected)
                {
                    problem = $"unmatched '{c}'";
                    return false;
                }
            }
        }

        if (inString || inChar)
        {
            problem = "a string or character literal is not closed";
            return false;
        }

        if (inBlockComment)
        {
            problem = "a block comment is not closed";
            return false;
        }

        if (stack.Count > 0)
        {
            problem = $"an opening '{stack.Peek()}' is never closed";
            return false;
        }

        problem = null;
        return true;
    }
}

/// <summary>
/// Real build with dotnet: runs 'dotnet build' on the .csproj in the app
/// folder. The generated app tree needs a .csproj for this to run; without
/// one the build fails with a clear message instead of pretending to pass.
/// </summary>
public sealed class DotNetAppBuilder : IAppBuilder
{
    public async Task<BuildResult> BuildAsync(string versionDirectory, CancellationToken cancellationToken = default)
    {
        var project = Directory.GetFiles(versionDirectory, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (project is null)
        {
            return new BuildResult(false, "No .csproj in the app folder, so 'dotnet build' cannot run.");
        }

        var start = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            ArgumentList = { "build", project, "-c", "Release", "--nologo", "-v", "q" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = System.Diagnostics.Process.Start(start);
        if (process is null)
        {
            return new BuildResult(false, "Could not start 'dotnet build'.");
        }

        var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = await process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);

        return process.ExitCode == 0
            ? new BuildResult(true, "dotnet build passed.")
            : new BuildResult(false, $"dotnet build failed (exit {process.ExitCode}): {error}{output}");
    }
}

/// <summary>
/// The publish pipeline: validate -> write files -> build -> flip live.
/// The live pointer is flipped ONLY after the build finishes. A failed
/// validation or a failed build leaves the live pointer exactly as it was.
/// Version 0 is protected and is never published; versions run 1 to 10.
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

    public async Task<PublishResult> PublishAsync(PublishJob job, string rootPath, CancellationToken cancellationToken = default)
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
        _logger?.LogInformation("Published {Slug} v{Version}. Live version is now v{Version}.", job.Slug, job.Version);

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
    private static string? Validate(PublishJob job)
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
