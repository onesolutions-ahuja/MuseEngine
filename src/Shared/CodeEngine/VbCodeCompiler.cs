namespace Platform.CodeEngine;

/// <summary>
/// Built-in function mapping (from the plan). Each VB6 built-in maps to
/// the C# a developer would write by hand. VB6 behaviour differences are
/// handled in the mapping, not hidden in a helper library — there is no
/// shortcut Today()/Format() library. The compiler (Phase 7) uses this
/// table when it emits C#.
/// </summary>
public static class BuiltinMappings
{
    /// <summary>VB6-style name (lowercase) -> the C# a developer would write.</summary>
    public static readonly IReadOnlyDictionary<string, string> VbToCSharp =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Today() -> DateTime.Today
            ["today"] = "DateTime.Today",
            // Now() -> DateTime.Now (tenant time zone applied by the caller)
            ["now"] = "DateTime.Now",
            // Format(d, "dd/MM/yyyy") -> d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)
            ["format"] = ".ToString(<format>, CultureInfo.InvariantCulture)",
            // Len(s) -> s.Length (a null string becomes 0)
            ["len"] = ".Length",
            // UCase(s) -> s.ToUpperInvariant()
            ["ucase"] = ".ToUpperInvariant()",
            // Mid(s, 2, 3) -> s.Substring(1, 3) — VB6 is 1-based, C# is 0-based
            ["mid"] = ".Substring(<start> - 1, <length>)",
            // InStr(s, "x") -> s.IndexOf("x", StringComparison.OrdinalIgnoreCase) + 1
            ["instr"] = ".IndexOf(<value>, StringComparison.OrdinalIgnoreCase) + 1",
            // CInt(x) -> Convert.ToInt32(x) — VB6 rounds half to even; so does .NET
            ["cint"] = "Convert.ToInt32(<value>)",
            // MsgBox "Saved" -> showMessage("Saved") in the browser (a UI action)
            ["msgbox"] = "showMessage(<message>)",
        };

    /// <summary>Returns the hand-written C# for a VB6 built-in, or null if it is not a known built-in.</summary>
    public static string? MapBuiltin(string vbName) =>
        VbToCSharp.TryGetValue(vbName, out var csharp) ? csharp : null;
}

/// <summary>
/// The VB6-style code compiler (Phase 7 in the plan). User code is never
/// run as raw text: it is parsed, checked against an allowlist, translated
/// to C#, compiled and run inside App Runner with time, memory and data
/// limits. Forbidden in the language entirely: Declare, CreateObject,
/// Shell, file I/O, GoTo, reflection, raw SQL, raw HTTP.
/// </summary>
public sealed class VbCodeCompiler
{
    public static readonly IReadOnlySet<string> ForbiddenWords =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Declare", "CreateObject", "Shell", "GoTo",
        };

    public CompilationResult Compile(string vbCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vbCode);

        // Phase 7 builds the lexer, parser, binder, type checker and
        // emitters. Until then, say so plainly.
        return new CompilationResult(
            Success: false,
            Diagnostics:
            [
                new CodeDiagnostic(
                    "COMPILER_NOT_BUILT",
                    "The VB6-style code compiler is built in Phase 7. " +
                    "This code was not compiled.",
                    Line: 1),
            ],
            GeneratedCSharp: null);
    }
}
