using System.Text.RegularExpressions;

namespace Platform.Modules.Studio.Converter.CSharp;

/// <summary>
/// Translates one page-declaration line — the (General)/(Declarations)
/// section of a page, VB6 style — into C# or JavaScript. Only the simple
/// forms are translated, exactly as a developer would write them:
/// <list type="bullet">
/// <item><c>Dim X As Integer</c> — a module-level variable.</item>
/// <item><c>Dim X As String</c> — a module-level string.</item>
/// <item><c>Const X = 1</c> — a fixed value.</item>
/// </list>
/// Anything else (an array, several names on one Dim, an initialiser,
/// an expression for a Const, a misspelled type) is NOT translated:
/// <see cref="TryTranslateToCSharp"/> and
/// <see cref="TryTranslateToJavaScript"/> return false with a plain
/// error, so the caller can say so and block Publish instead of
/// silently dropping the user's line. Blank lines and ' comments are
/// not declarations and are skipped, not errors.
/// </summary>
internal static class VbDeclarationTranslator
{
    private static readonly Regex DimPattern = new(
        @"^\s*Dim\s+(\w+)(?:\s+As\s+(\w+))?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ConstPattern = new(
        @"^\s*Const\s+(\w+)\s*=\s*(.+?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StringLiteralPattern = new(
        "^\"(.*)\"$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex IntLiteralPattern = new(
        @"^[+-]?\d+$",
        RegexOptions.Compiled);

    private static readonly Regex NumberLiteralPattern = new(
        @"^[+-]?(\d+\.\d*|\.\d+|\d+)([eE][+-]?\d+)?$",
        RegexOptions.Compiled);

    /// <summary>
    /// Parses a whole (General)/(Declarations) section into name -> VB6
    /// type, so a page handler can be compiled knowing those variables
    /// (VB6 module-level variables). False with an error when a line
    /// cannot be parsed — the caller reports it and blocks Publish
    /// instead of silently dropping the line. Blank lines and ' comments
    /// are skipped.
    /// </summary>
    public static bool TryParseVariables(
        string? declarations,
        out Dictionary<string, string> variables,
        out string? error)
    {
        variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        error = null;
        if (string.IsNullOrWhiteSpace(declarations))
        {
            return true;
        }

        foreach (var rawLine in declarations.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (IsBlankOrComment(line))
            {
                continue;
            }

            var dim = DimPattern.Match(line);
            if (dim.Success)
            {
                variables[dim.Groups[1].Value] = dim.Groups[2].Success ? dim.Groups[2].Value : "Variant";
                continue;
            }

            var constant = ConstPattern.Match(line);
            if (constant.Success)
            {
                var value = constant.Groups[2].Value.Trim();
                if (!TryTranslateLiteral(value, out var csharpType, out _))
                {
                    error = $"Const '{constant.Groups[1].Value}' must be a plain value such as 1, \"text\" or True.";
                    return false;
                }

                variables[constant.Groups[1].Value] = csharpType switch
                {
                    "string" => "String",
                    "int" => "Integer",
                    "double" => "Double",
                    "bool" => "Boolean",
                    _ => "Variant",
                };
                continue;
            }

            error = $"The declaration '{line.Trim()}' is not a simple Dim or Const, for example 'Dim Total As Integer' or 'Const Max = 10'.";
            return false;
        }

        return true;
    }

    /// <summary>True when the line is blank or a ' comment: not a declaration, not an error.</summary>
    public static bool IsBlankOrComment(string line)
    {
        var trimmed = line.Trim();
        return trimmed.Length == 0 || trimmed.StartsWith("'", StringComparison.Ordinal);
    }

    /// <summary>Translates one declaration line to a C# field. False means it cannot be translated; error says why.</summary>
    public static bool TryTranslateToCSharp(string line, out string csharp, out string? error)
    {
        csharp = string.Empty;
        error = null;

        var dim = DimPattern.Match(line);
        if (dim.Success)
        {
            var name = dim.Groups[1].Value;
            var vbType = dim.Groups[2].Success ? dim.Groups[2].Value : "Variant";
            if (!IsKnownVbType(vbType))
            {
                error = $"'{vbType}' is not a known type. Use String, Integer, Long, Double, Boolean, Date, Decimal or Object.";
                return false;
            }

            var type = MapVbType(vbType);
            csharp = type == "string"
                ? $"private string {name} = string.Empty;"
                : $"private {type} {name};";
            return true;
        }

        var constant = ConstPattern.Match(line);
        if (constant.Success)
        {
            var name = constant.Groups[1].Value;
            var value = constant.Groups[2].Value.Trim();
            if (!TryTranslateLiteral(value, out var csharpType, out var csharpValue))
            {
                error = $"Const '{name}' must be a plain value such as 1, \"text\" or True. An expression cannot be a Const here.";
                return false;
            }

            csharp = $"private const {csharpType} {name} = {csharpValue};";
            return true;
        }

        error = "Only a simple Dim or Const can be converted here, for example 'Dim Total As Integer' or 'Const Max = 10'.";
        return false;
    }

    /// <summary>Translates one declaration line to a JavaScript declaration. False means it cannot be translated; error says why.</summary>
    public static bool TryTranslateToJavaScript(string line, out string javascript, out string? error)
    {
        javascript = string.Empty;
        error = null;

        var dim = DimPattern.Match(line);
        if (dim.Success)
        {
            var name = dim.Groups[1].Value;
            var vbType = dim.Groups[2].Success ? dim.Groups[2].Value : "Variant";
            if (!IsKnownVbType(vbType))
            {
                error = $"'{vbType}' is not a known type. Use String, Integer, Long, Double, Boolean, Date, Decimal or Object.";
                return false;
            }

            javascript = $"let {name} = {DefaultJavaScriptValue(vbType)};";
            return true;
        }

        var constant = ConstPattern.Match(line);
        if (constant.Success)
        {
            var name = constant.Groups[1].Value;
            var value = constant.Groups[2].Value.Trim();
            if (!TryTranslateLiteral(value, out _, out var jsValue))
            {
                error = $"Const '{name}' must be a plain value such as 1, \"text\" or True. An expression cannot be a Const here.";
                return false;
            }

            javascript = $"const {name} = {jsValue};";
            return true;
        }

        error = "Only a simple Dim or Const can be converted here, for example 'Dim Total As Integer' or 'Const Max = 10'.";
        return false;
    }

    /// <summary>The VB6 types the compiler knows, same list as VbTypeChecker.IsKnownVbType.</summary>
    private static bool IsKnownVbType(string vbType) =>
        vbType.ToLowerInvariant() is "string" or "integer" or "long" or "single" or "double"
            or "boolean" or "date" or "variant" or "object" or "decimal" or "currency" or "byte";

    /// <summary>VB6 type to the C# a developer would write, same mapping as VbTypeChecker.MapVbType.</summary>
    private static string MapVbType(string vbType) =>
        vbType.ToLowerInvariant() switch
        {
            "string" => "string",
            "integer" => "int",
            "long" => "long",
            "single" => "float",
            "double" => "double",
            "boolean" => "bool",
            "date" => "DateTime",
            "variant" or "object" => "object",
            "decimal" or "currency" => "decimal",
            "byte" => "byte",
            _ => "object",
        };

    private static string DefaultJavaScriptValue(string vbType) =>
        vbType.ToLowerInvariant() switch
        {
            "string" => "''",
            "integer" or "long" or "single" or "double" or "decimal" or "currency" or "byte" => "0",
            "boolean" => "false",
            "date" => "new Date()",
            _ => "undefined",
        };

    /// <summary>
    /// A plain Const value — a whole number, a decimal, a "text" string or
    /// True/False — to its C# type and value. Anything else is not a
    /// plain value and returns false.
    /// </summary>
    private static bool TryTranslateLiteral(string value, out string csharpType, out string csharpValue)
    {
        csharpType = string.Empty;
        csharpValue = string.Empty;

        var stringMatch = StringLiteralPattern.Match(value);
        if (stringMatch.Success)
        {
            // VB6 doubles a quote inside a string ("say ""hi"""); C# escapes it.
            var inner = stringMatch.Groups[1].Value.Replace("\"\"", "\"");
            var escaped = inner.Replace("\\", "\\\\").Replace("\"", "\\\"");
            csharpType = "string";
            csharpValue = $"\"{escaped}\"";
            return true;
        }

        if (IntLiteralPattern.IsMatch(value))
        {
            csharpType = "int";
            csharpValue = value;
            return true;
        }

        if (NumberLiteralPattern.IsMatch(value))
        {
            csharpType = "double";
            csharpValue = value;
            return true;
        }

        if (value.Equals("True", StringComparison.OrdinalIgnoreCase))
        {
            csharpType = "bool";
            csharpValue = "true";
            return true;
        }

        if (value.Equals("False", StringComparison.OrdinalIgnoreCase))
        {
            csharpType = "bool";
            csharpValue = "false";
            return true;
        }

        return false;
    }
}
