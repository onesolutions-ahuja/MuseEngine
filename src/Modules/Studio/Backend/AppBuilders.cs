using System.Diagnostics;

namespace Platform.Modules.Studio;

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
    // Whether `dotnet` runs on this machine, checked once and remembered
    // for the life of the process: probing on every publish would be
    // slow, and the answer does not change while the API is running.
    // Null means "not checked yet".
    private static bool? dotnetAvailable;

    /// <summary>
    /// True when the `dotnet` command starts on this machine. The result
    /// is cached after the first check. Never throws: a missing dotnet
    /// is a normal fallback case, not an error.
    /// </summary>
    public static async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (dotnetAvailable is not null)
        {
            return dotnetAvailable.Value;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo("dotnet")
            {
                ArgumentList = { "--version" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null)
            {
                dotnetAvailable = false;
                return false;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                await process.WaitForExitAsync(linked.Token);
            }
            catch (OperationCanceledException)
            {
                // `dotnet --version` hung: treat dotnet as unavailable
                // rather than blocking the publish.
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                dotnetAvailable = false;
                return false;
            }

            dotnetAvailable = process.ExitCode == 0;
            return dotnetAvailable.Value;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            // dotnet is not installed, or cannot be started here.
            dotnetAvailable = false;
            return false;
        }
    }

    public async Task<BuildResult> BuildAsync(string versionDirectory, CancellationToken cancellationToken = default)
    {
        var project = Directory.GetFiles(versionDirectory, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (project is null)
        {
            return new BuildResult(false, "No .csproj in the app folder, so 'dotnet build' cannot run.");
        }

        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "build", project, "-c", "Release", "--nologo", "-v", "q" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(start);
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
