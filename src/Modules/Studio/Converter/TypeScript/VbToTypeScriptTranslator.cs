using System.Text;
using System.Text.RegularExpressions;

namespace Platform.Modules.Studio.Converter.TypeScript;

/// <summary>
/// Translates one VB6-style event body into the lines of a TypeScript
/// function body. The user writes C# / VB6-style code only — never
/// TypeScript — so this runs in the background at publish time.
///
/// The built-in mapping mirrors the C# table in
/// <c>Platform.CodeEngine.BuiltinMappings</c> (Today() -&gt; DateTime.Today,
/// Format() -&gt; ToString, and so on), but written the way a TypeScript
/// developer would write it by hand: Today() becomes <c>new Date()</c>,
/// Format(d, "dd/MM/yyyy") becomes
/// <c>d.toLocaleDateString('en-GB')</c>. There is no shortcut helper
/// library — every built-in is written out in full.
///
/// Supported: Dim, assignments, If / ElseIf / Else / End If, For Each /
/// For .. To / Next, MsgBox, Return, Exit Sub, string concatenation with
/// &amp;, @ paths (which become <c>await resolveData('@path')</c>), and the
/// built-ins above. Anything VB6-only — Declare, CreateObject, Shell,
/// GoTo, On Error, file I/O — is refused with a diagnostic instead of
/// being translated.
/// </summary>
internal static class VbToTypeScriptTranslator
{
    /// <summary>VB6-only constructs. Found anywhere in the code, conversion stops.</summary>
    public static readonly IReadOnlySet<string> ForbiddenWords =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Declare", "CreateObject", "Shell", "GoTo",
        };

    private static readonly Regex ForbiddenPattern = new(
        @"\b(Declare|CreateObject|Shell|GoTo)\b|On\s+Error\b|\b(Open|Print|Kill|FileCopy|FreeFile)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DimPattern = new(
        @"^Dim\s+(\w+)(?:\s+As\s+(\w+))?(?:\s*=\s*(.+))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex IfPattern = new(
        @"^If\s+(.+?)\s+Then\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ElseIfPattern = new(
        @"^ElseIf\s+(.+?)\s+Then\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ForEachPattern = new(
        @"^For\s+Each\s+(\w+)\s+In\s+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ForToPattern = new(
        @"^For\s+(\w+)\s*=\s*(.+?)\s+To\s+(.+?)(?:\s+Step\s+(.+))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MsgBoxPattern = new(
        @"^MsgBox\s+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Returns the forbidden constructs found, if any. Empty means the code is translatable.</summary>
    public static IReadOnlyList<string> FindForbidden(string vbCode)
    {
        var found = new List<string>();
        foreach (Match match in ForbiddenPattern.Matches(vbCode))
        {
            var word = match.Value.Trim();
            if (!found.Contains(word, StringComparer.OrdinalIgnoreCase))
            {
                found.Add(word);
            }
        }

        return found;
    }

    /// <summary>Translates a VB6-style body into TypeScript lines (no braces, no function header).</summary>
    public static IReadOnlyList<string> Translate(string vbCode)
    {
        var lines = JoinContinuations(vbCode);
        var output = new List<string>();
        var indent = 0;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            // Sub / Function wrappers: the handler is the function, so drop them.
            if (Regex.IsMatch(line, @"^(Public\s+|Private\s+)?(Sub|Function)\s+\w+\s*\(.*\)\s*$", RegexOptions.IgnoreCase)
                || line.Equals("End Sub", StringComparison.OrdinalIgnoreCase)
                || line.Equals("End Function", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // A comment: ' becomes //
            if (line.StartsWith("'", StringComparison.Ordinal))
            {
                output.Add(Indent(indent) + "// " + line[1..].Trim());
                continue;
            }

            // Block closers come first so the indent drops before the line.
            if (line.Equals("End If", StringComparison.OrdinalIgnoreCase)
                || line.Equals("Next", StringComparison.OrdinalIgnoreCase)
                || line.Equals("End For", StringComparison.OrdinalIgnoreCase))
            {
                indent = Math.Max(0, indent - 1);
                output.Add(Indent(indent) + "}");
                continue;
            }

            if (line.Equals("Else", StringComparison.OrdinalIgnoreCase))
            {
                indent = Math.Max(0, indent - 1);
                output.Add(Indent(indent) + "} else {");
                indent++;
                continue;
            }

            var elseIf = ElseIfPattern.Match(line);
            if (elseIf.Success)
            {
                indent = Math.Max(0, indent - 1);
                output.Add(Indent(indent) + "} else if (" + TranslateCondition(elseIf.Groups[1].Value) + ") {");
                indent++;
                continue;
            }

            var ifMatch = IfPattern.Match(line);
            if (ifMatch.Success)
            {
                output.Add(Indent(indent) + "if (" + TranslateCondition(ifMatch.Groups[1].Value) + ") {");
                indent++;
                continue;
            }

            var forEach = ForEachPattern.Match(line);
            if (forEach.Success)
            {
                output.Add(Indent(indent) + $"for (const {forEach.Groups[1].Value} of {TranslateExpression(forEach.Groups[2].Value)}) {{");
                indent++;
                continue;
            }

            var forTo = ForToPattern.Match(line);
            if (forTo.Success)
            {
                var loopVar = forTo.Groups[1].Value;
                var step = forTo.Groups[4].Success ? TranslateExpression(forTo.Groups[4].Value) : null;
                var increment = step is null ? $"{loopVar}++" : $"{loopVar} += {step}";
                output.Add(Indent(indent) + $"for (let {loopVar} = {TranslateExpression(forTo.Groups[2].Value)}; {loopVar} <= {TranslateExpression(forTo.Groups[3].Value)}; {increment}) {{");
                indent++;
                continue;
            }

            var dim = DimPattern.Match(line);
            if (dim.Success)
            {
                var name = dim.Groups[1].Value;
                var tsType = MapType(dim.Groups[2].Value);
                var value = dim.Groups[3].Success
                    ? TranslateExpression(dim.Groups[3].Value)
                    : DefaultValue(tsType);
                output.Add(Indent(indent) + $"let {name}: {tsType} = {value};");
                continue;
            }

            var msgBox = MsgBoxPattern.Match(line);
            if (msgBox.Success)
            {
                output.Add(Indent(indent) + $"showMessage({TranslateExpression(msgBox.Groups[1].Value)});");
                continue;
            }

            if (line.Equals("Exit Sub", StringComparison.OrdinalIgnoreCase)
                || line.Equals("Exit Function", StringComparison.OrdinalIgnoreCase))
            {
                output.Add(Indent(indent) + "return;");
                continue;
            }

            if (line.StartsWith("Return ", StringComparison.OrdinalIgnoreCase))
            {
                output.Add(Indent(indent) + "return " + TranslateExpression(line["Return ".Length..]) + ";");
                continue;
            }

            if (line.StartsWith("Call ", StringComparison.OrdinalIgnoreCase))
            {
                output.Add(Indent(indent) + TranslateExpression(line["Call ".Length..]) + ";");
                continue;
            }

            // Anything else is an assignment or a call: translate and end with ;
            output.Add(Indent(indent) + TranslateExpression(line) + ";");
        }

        // A block left open is a user mistake, but never emit broken code.
        while (indent > 0)
        {
            indent--;
            output.Add(Indent(indent) + "}");
        }

        return output;
    }

    /// <summary>VB6 line continuation: a line ending in " _" joins with the next line.</summary>
    private static IReadOnlyList<string> JoinContinuations(string vbCode)
    {
        var joined = new List<string>();
        var current = new StringBuilder();
        foreach (var raw in vbCode.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.TrimEnd().EndsWith(" _", StringComparison.Ordinal))
            {
                current.Append(line.TrimEnd()[..^2]);
                current.Append(' ');
            }
            else
            {
                current.Append(line);
                joined.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            joined.Add(current.ToString());
        }

        return joined;
    }

    private static string Indent(int level) => new(' ', level * 2);

    /// <summary>A condition: same as an expression, but a bare = is a comparison (===), not an assignment.</summary>
    private static string TranslateCondition(string condition) =>
        TranslateExpression(condition, isCondition: true);

    /// <summary>Translates one VB6 expression to TypeScript. String literals are left untouched.</summary>
    internal static string TranslateExpression(string expression, bool isCondition = false)
    {
        // Function calls first, on the whole expression: a call such as
        // Format(Today(), "dd/MM/yyyy") has its format string as an
        // argument, so splitting into literals first would break the call
        // across segments and the pattern would never match.
        var replaced = ReplaceFunctionCalls(expression);

        var result = new StringBuilder();
        foreach (var (text, isLiteral) in SplitLiterals(replaced))
        {
            result.Append(isLiteral ? text : TranslateCodeSegment(text, isCondition));
        }

        return result.ToString();
    }

    /// <summary>VB6 built-ins, written the way a TypeScript developer would write them.</summary>
    private static string ReplaceFunctionCalls(string code)
    {
        var result = code;
        result = Regex.Replace(result, @"\bToday\s*\(\s*\)", "new Date()", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\bNow\s*\(\s*\)", "new Date()", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\bLen\s*\(\s*([^()]+)\)", "$1.length", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\bUCase\s*\(\s*([^()]+)\)", "$1.toUpperCase()", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\bLCase\s*\(\s*([^()]+)\)", "$1.toLowerCase()", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\bCInt\s*\(\s*([^()]+)\)", "Number($1)", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\bMid\s*\(\s*([^,()]+),\s*([^,()]+),\s*([^()]+)\)", "$1.substring($2 - 1, $2 - 1 + $3)", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\bInStr\s*\(\s*([^,()]+),\s*([^()]+)\)", "$1.indexOf($2) + 1", RegexOptions.IgnoreCase);
        result = ReplaceFormat(result);
        return result;
    }

    /// <summary>Splits an expression into (text, isStringLiteral) parts. VB6 strings use double quotes.</summary>
    private static IEnumerable<(string Text, bool IsLiteral)> SplitLiterals(string expression)
    {
        var current = new StringBuilder();
        var inString = false;
        foreach (var ch in expression)
        {
            if (ch == '"')
            {
                current.Append(ch);
                if (inString)
                {
                    yield return (current.ToString(), true);
                    current.Clear();
                }
                else
                {
                    if (current.Length > 1)
                    {
                        yield return (current.ToString()[..^1], false);
                        current.Clear();
                        current.Append(ch);
                    }
                }

                inString = !inString;
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
        {
            yield return (current.ToString(), inString);
        }
    }

    private static string TranslateCodeSegment(string code, bool isCondition = false)
    {
        var result = code;

        // @ paths become data-resolver calls. Handlers are async, so await them.
        // (Done here, after literal-splitting, so an @ inside a message stays text.)
        result = Regex.Replace(result, @"@[\w]+(?:\.[\w]+)+", m => $"await resolveData('{m.Value}')");

        // In a condition a bare = compares; everywhere else it assigns.
        // Only code segments are touched, so an = inside a message is safe.
        if (isCondition)
        {
            result = Regex.Replace(result, @"(?<![=!<>])=(?!=)", "===");
        }

        // Operators and keywords.
        result = result.Replace("&", "+");
        result = result.Replace("<>", "!==");
        result = Regex.Replace(result, @"\bTrue\b", "true", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\bFalse\b", "false", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\bNothing\b", "null", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\bAnd\b", "&&", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\bOr\b", "||", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\bNot\s+", "!", RegexOptions.IgnoreCase);

        return result;
    }

    /// <summary>
    /// Format(value, "dd/MM/yyyy") -&gt; the date written out the way a
    /// TypeScript developer would write it. Known .NET formats map to an
    /// Intl date style; anything else falls back to String(value).
    /// </summary>
    private static string ReplaceFormat(string code)
    {
        return Regex.Replace(
            code,
            @"\bFormat\s*\(\s*(.+?),\s*""([^""]*)""\s*\)",
            match =>
            {
                var value = match.Groups[1].Value.Trim();
                return match.Groups[2].Value switch
                {
                    "dd/MM/yyyy" => $"{value}.toLocaleDateString('en-GB')",
                    "MM/dd/yyyy" => $"{value}.toLocaleDateString('en-US')",
                    "yyyy-MM-dd" => $"{value}.toISOString().slice(0, 10)",
                    _ => $"String({value})",
                };
            },
            RegexOptions.IgnoreCase);
    }

    private static string MapType(string vbType) =>
        vbType.ToLowerInvariant() switch
        {
            "string" => "string",
            "integer" or "long" or "single" or "double" or "decimal" => "number",
            "boolean" => "boolean",
            "date" => "Date",
            "" => "unknown",
            _ => "unknown",
        };

    private static string DefaultValue(string tsType) =>
        tsType switch
        {
            "string" => "''",
            "number" => "0",
            "boolean" => "false",
            "Date" => "new Date()",
            _ => "undefined",
        };
}
