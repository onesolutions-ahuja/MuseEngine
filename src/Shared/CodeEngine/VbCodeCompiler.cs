namespace Platform.CodeEngine;

/// <summary>
/// Built-in function mapping (from the plan). Each VB6 built-in maps to
/// the C# a developer would write by hand. VB6 behaviour differences are
/// handled in the mapping, not hidden in a helper library — there is no
/// shortcut Today()/Format() library. The compiler uses this table when
/// it emits C#.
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
            // LCase(s) -> s.ToLowerInvariant()
            ["lcase"] = ".ToLowerInvariant()",
            // Trim(s) -> s.Trim()
            ["trim"] = ".Trim()",
            // Mid(s, 2, 3) -> s.Substring(1, 3) — VB6 is 1-based, C# is 0-based
            ["mid"] = ".Substring(<start> - 1, <length>)",
            // InStr(s, "x") -> s.IndexOf("x", StringComparison.OrdinalIgnoreCase) + 1
            ["instr"] = ".IndexOf(<value>, StringComparison.OrdinalIgnoreCase) + 1",
            // Left(s, 3) -> s.Substring(0, 3)
            ["left"] = ".Substring(0, <length>)",
            // Right(s, 3) -> s.Substring(s.Length - 3)
            ["right"] = ".Substring(<target>.Length - <length>)",
            // Replace(s, "a", "b") -> s.Replace("a", "b")
            ["replace"] = ".Replace(<old>, <new>)",
            // CInt(x) -> Convert.ToInt32(x) — VB6 rounds half to even; so does .NET
            ["cint"] = "Convert.ToInt32(<value>)",
            // CLng(x) -> Convert.ToInt64(x)
            ["clng"] = "Convert.ToInt64(<value>)",
            // CDbl(x) -> Convert.ToDouble(x)
            ["cdbl"] = "Convert.ToDouble(<value>)",
            // CStr(x) -> Convert.ToString(x)
            ["cstr"] = "Convert.ToString(<value>)",
            // CBool(x) -> Convert.ToBoolean(x)
            ["cbool"] = "Convert.ToBoolean(<value>)",
            // CDate(x) -> DateTime.Parse(x, CultureInfo.InvariantCulture)
            ["cdate"] = "DateTime.Parse(<value>, CultureInfo.InvariantCulture)",
            // Abs(x) -> Math.Abs(x)
            ["abs"] = "Math.Abs(<value>)",
            // Round(x) -> Math.Round(x) — VB6 rounds half to even; so does .NET
            ["round"] = "Math.Round(<value>)",
            // Int(x) -> Math.Floor(x) — VB6 Int rounds down, like Floor
            ["int"] = "Math.Floor(<value>)",
            // IsNumeric(x) -> double.TryParse(Convert.ToString(x), ..., out _)
            ["isnumeric"] = "double.TryParse(<value>, out _)",
            // MsgBox "Saved" -> showMessage("Saved") in the browser (a UI action)
            ["msgbox"] = "showMessage(<message>)",
        };

    /// <summary>Returns the hand-written C# for a VB6 built-in, or null if it is not a known built-in.</summary>
    public static string? MapBuiltin(string vbName) =>
        VbToCSharp.TryGetValue(vbName, out var csharp) ? csharp : null;
}

/// <summary>
/// The VB6-style code compiler. User code is never run as raw text: it is
/// lexed, parsed, checked against an allowlist, and translated to C# the
/// way a developer would write it by hand. Forbidden in the language
/// entirely: Declare, CreateObject, Shell, file I/O, GoTo, reflection,
/// raw SQL, raw HTTP.
/// </summary>
public sealed class VbCodeCompiler
{
    /// <summary>
    /// Words that may never appear as a name in user code. Checked on
    /// identifier tokens (not on member names after a dot, so a value
    /// called record.Write is not mistaken for file I/O).
    /// </summary>
    public static readonly IReadOnlySet<string> ForbiddenWords =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // Shell / automation
            "Declare", "CreateObject", "Shell", "GoTo", "CallByName",
            "SendKeys", "AppActivate", "GetObject", "Eval",
            // File I/O
            "Open", "Kill", "FileCopy", "FreeFile", "FileSystemObject",
            "Print", "Input", "Write", "Scripting",
            // Reflection
            "GetType", "InvokeMember", "Activator", "Assembly", "MethodInfo",
            // Raw HTTP / data access
            "HttpClient", "WebRequest", "WebResponse", "XmlHttp", "WinHttp",
            "URLDownloadToFile", "ADODB", "Recordset",
        };

    /// <summary>
    /// Compiles one VB6-style code file into a C# class. A bare list of
    /// statements (an event handler written as a snippet) is wrapped in
    /// an Execute method. Success is false when any diagnostic is reported.
    /// </summary>
    public CompilationResult Compile(string vbCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vbCode);

        var program = Parse(vbCode, out var diagnostics);
        if (program is null)
        {
            return new CompilationResult(false, diagnostics, null);
        }

        var csharp = new VbCSharpEmitter().EmitClass(program);
        return new CompilationResult(true, [], csharp);
    }

    /// <summary>
    /// Compiles one event handler's VB6-style code into a single C# method
    /// with the given name (for example OnClick), so the C# converter can
    /// place it inside the component class it generates. The code must hold
    /// at most one Sub/Function; a bare snippet is wrapped in the method.
    /// `knownVariables` is the page's (General)/(Declarations) section
    /// (name -> VB6 type): a page handler may use those variables
    /// without declaring them again.
    /// </summary>
    public CompilationResult CompileEventHandler(string vbCode, string methodName)
        => CompileEventHandler(vbCode, methodName, null);

    public CompilationResult CompileEventHandler(
        string vbCode, string methodName,
        IReadOnlyDictionary<string, string>? knownVariables)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vbCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(methodName);

        var program = Parse(vbCode, out var diagnostics, knownVariables);
        if (program is null)
        {
            return new CompilationResult(false, diagnostics, null);
        }

        if (program.Procedures.Count > 1)
        {
            return new CompilationResult(
                false,
                [
                    new CodeDiagnostic(
                        "TOO_MANY_PROCEDURES",
                        "One event handler holds one Sub/Function. Split the extra code into its own handler.",
                        program.Procedures[1].Line),
                ],
                null);
        }

        var csharp = new VbCSharpEmitter().EmitMethod(program, methodName);
        return new CompilationResult(true, [], csharp);
    }

    private static VbProgram? Parse(
        string vbCode, out IReadOnlyList<CodeDiagnostic> diagnostics,
        IReadOnlyDictionary<string, string>? knownVariables = null)
    {
        var lexer = new VbLexer(vbCode);
        var tokens = lexer.Tokenize();

        var all = new List<CodeDiagnostic>(lexer.Diagnostics);
        all.AddRange(CheckForbiddenWords(tokens));

        var parser = new VbParser(tokens);
        var program = parser.ParseProgram();
        all.AddRange(parser.Diagnostics);

        if (all.Count > 0)
        {
            diagnostics = all;
            return null;
        }

        var checker = new VbTypeChecker();
        checker.Check(program, knownVariables);
        all.AddRange(checker.Diagnostics);

        if (all.Count > 0)
        {
            diagnostics = all;
            return null;
        }

        diagnostics = all;
        return program;
    }

    private static IEnumerable<CodeDiagnostic> CheckForbiddenWords(IReadOnlyList<VbToken> tokens)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind != VbTokenKind.Identifier || !ForbiddenWords.Contains(token.Text))
            {
                continue;
            }

            // A member name after a dot is not the forbidden statement.
            if (i > 0 && tokens[i - 1].Kind == VbTokenKind.Symbol && tokens[i - 1].Text == ".")
            {
                continue;
            }

            yield return new CodeDiagnostic(
                "FORBIDDEN",
                $"'{token.Text}' is forbidden in user code.",
                token.Line);
        }
    }
}
