using System.Globalization;
using System.Text;

namespace Platform.CodeEngine;

/// <summary>
/// Emits C# the way a developer would write it by hand — no helper
/// library, no shortcut wrappers. Every VB6 built-in is translated
/// through the BuiltinMappings table (Today() becomes DateTime.Today,
/// Format(d, "...") becomes d.ToString("...", CultureInfo.InvariantCulture),
/// and so on). One file of user code becomes one class; one event handler
/// becomes one method.
/// </summary>
internal sealed class VbCSharpEmitter
{
    private readonly StringBuilder _output = new();
    private int _indent;
    private readonly Dictionary<string, string> _variables = new(StringComparer.OrdinalIgnoreCase);
    private string? _functionName;
    private string? _functionReturnType;

    public string EmitClass(VbProgram program)
    {
        _output.AppendLine("// ---------------------------------------------------------------------------");
        _output.AppendLine("// Generated from VB6-style user code by the Module 3 converter.");
        _output.AppendLine("// Hand-written style C#: no helper library, each built-in translated inline.");
        _output.AppendLine("// Data bindings (@sale.item.categoryname) read from Data, filled in by");
        _output.AppendLine("// App Runner from the Data Resolver at run time.");
        _output.AppendLine("// ---------------------------------------------------------------------------");
        _output.AppendLine("using System;");
        _output.AppendLine("using System.Collections.Generic;");
        _output.AppendLine("using System.Globalization;");
        _output.AppendLine();
        _output.AppendLine("namespace GeneratedApp;");
        _output.AppendLine();
        _output.AppendLine("public sealed class UserCode");
        _output.AppendLine("{");

        _indent = 1;
        WriteLine("/// <summary>Data bindings, by @ path. App Runner fills this in.</summary>");
        WriteLine("public IReadOnlyDictionary<string, object?> Data { get; set; } = new Dictionary<string, object?>();");
        _output.AppendLine();

        if (UsesMsgBox(program))
        {
            WriteLine("/// <summary>Shows a message in the browser. App Runner provides this.</summary>");
            WriteLine("private static void ShowMessage(string message) =>");
            WriteLine("    throw new NotImplementedException(\"ShowMessage is provided by App Runner.\");");
            _output.AppendLine();
        }

        foreach (var procedure in program.Procedures)
        {
            EmitMethod(procedure, null);
            _output.AppendLine();
        }

        if (program.TopLevelStatements.Count > 0)
        {
            var wrapped = new VbProcedure(false, "Execute", [], null, program.TopLevelStatements, 1);
            EmitMethod(wrapped, null);
        }

        _indent = 0;
        _output.AppendLine("}");
        return _output.ToString();
    }

    /// <summary>
    /// Emits one event handler method only (no class around it), so the
    /// C# converter can place it inside the component class it generates.
    /// The caller supplies the method name, for example OnClick.
    /// </summary>
    public string EmitMethod(VbProgram program, string methodName)
    {
        var procedure = program.Procedures.Count > 0
            ? program.Procedures[0]
            : new VbProcedure(false, methodName, [], null, program.TopLevelStatements, 1);
        EmitMethod(procedure, methodName);
        return _output.ToString();
    }

    private void EmitMethod(VbProcedure procedure, string? overrideName)
    {
        var name = overrideName ?? procedure.Name;
        _functionName = procedure.IsFunction ? procedure.Name : null;
        _functionReturnType = procedure.IsFunction
            ? VbTypeChecker.MapVbType(procedure.ReturnVbType ?? "Variant", procedure.Line)
            : null;
        _variables.Clear();
        foreach (var parameter in procedure.Parameters)
        {
            _variables[parameter.Name] = VbTypeChecker.MapVbType(parameter.VbType, parameter.Line);
        }

        if (procedure.IsFunction && _functionReturnType is not null)
        {
            _variables[procedure.Name] = _functionReturnType;
        }

        var parameters = string.Join(", ", procedure.Parameters.Select(p =>
            $"{VbTypeChecker.MapVbType(p.VbType, p.Line)} {p.Name}"));
        var returnType = procedure.IsFunction ? _functionReturnType ?? "object" : "void";

        WriteLine($"public {returnType} {name}({parameters})");
        WriteLine("{");
        _indent++;
        EmitStatements(procedure.Body);
        _indent--;
        WriteLine("}");

        _functionName = null;
        _functionReturnType = null;
    }

    private void EmitStatements(IReadOnlyList<VbStatement> statements)
    {
        foreach (var statement in statements)
        {
            EmitStatement(statement);
        }
    }

    private void EmitStatement(VbStatement statement)
    {
        switch (statement)
        {
            case VbDimStatement dim:
            {
                var type = VbTypeChecker.MapVbType(dim.VbType, dim.Line);
                _variables[dim.Name] = type;
                WriteLine($"{type} {dim.Name} = {DefaultValue(type)};");
                break;
            }

            case VbConstStatement constant:
            {
                var value = EmitExpression(constant.Value);
                var type = InferLiteralType(constant.Value);
                if (constant.Value is VbLiteralExpression)
                {
                    WriteLine($"const {type} {constant.Name} = {value};");
                }
                else
                {
                    WriteLine($"{type} {constant.Name} = {value};");
                }

                _variables[constant.Name] = type;
                break;
            }

            case VbAssignStatement assign:
                if (assign.Target is VbVariableExpression targetVariable &&
                    _functionName is not null &&
                    string.Equals(targetVariable.Name, _functionName, StringComparison.OrdinalIgnoreCase))
                {
                    WriteLine($"return {EmitExpression(assign.Value)};");
                }
                else
                {
                    WriteLine($"{EmitExpression(assign.Target)} = {EmitExpression(assign.Value)};");
                }

                break;

            case VbCallStatement call:
                WriteLine($"{EmitExpression(call.Call)};");
                break;

            case VbIfStatement ifStatement:
                WriteLine($"if ({EmitExpression(ifStatement.Condition)})");
                WriteLine("{");
                _indent++;
                EmitStatements(ifStatement.ThenBody);
                _indent--;
                foreach (var elseIf in ifStatement.ElseIfs)
                {
                    WriteLine($"else if ({EmitExpression(elseIf.Condition)})");
                    WriteLine("{");
                    _indent++;
                    EmitStatements(elseIf.Body);
                    _indent--;
                }

                if (ifStatement.ElseBody is not null)
                {
                    WriteLine("else");
                    WriteLine("{");
                    _indent++;
                    EmitStatements(ifStatement.ElseBody);
                    _indent--;
                }

                WriteLine("}");
                break;

            case VbForStatement forStatement:
            {
                var from = EmitExpression(forStatement.From);
                var to = EmitExpression(forStatement.To);
                var type = forStatement.From is VbLiteralExpression literal && literal.Value is string text && text.Contains('.')
                    ? "double"
                    : "int";
                var variable = forStatement.Variable;
                _variables[variable] = type;

                if (forStatement.Step is null)
                {
                    WriteLine($"for ({type} {variable} = {from}; {variable} <= {to}; {variable}++)");
                }
                else if (forStatement.Step is VbLiteralExpression stepLiteral &&
                         stepLiteral.Value is string stepText &&
                         TryParseWholeStep(stepText, out var stepValue))
                {
                    var comparison = stepValue < 0 ? ">=" : "<=";
                    WriteLine($"for ({type} {variable} = {from}; {variable} {comparison} {to}; {variable} += {stepValue})");
                }
                else
                {
                    var step = EmitExpression(forStatement.Step);
                    WriteLine($"for ({type} {variable} = {from}; {step} >= 0 ? {variable} <= {to} : {variable} >= {to}; {variable} += {step})");
                }

                WriteLine("{");
                _indent++;
                EmitStatements(forStatement.Body);
                _indent--;
                WriteLine("}");
                break;
            }

            case VbWhileStatement whileStatement:
                WriteLine($"while ({EmitExpression(whileStatement.Condition)})");
                WriteLine("{");
                _indent++;
                EmitStatements(whileStatement.Body);
                _indent--;
                WriteLine("}");
                break;

            case VbDoStatement doStatement:
            {
                var condition = EmitExpression(doStatement.Condition);
                if (doStatement.IsUntil)
                {
                    condition = $"!({condition})";
                }

                if (doStatement.ConditionAtLoop)
                {
                    WriteLine("do");
                    WriteLine("{");
                    _indent++;
                    EmitStatements(doStatement.Body);
                    _indent--;
                    WriteLine($"}} while ({condition});");
                }
                else
                {
                    WriteLine($"while ({condition})");
                    WriteLine("{");
                    _indent++;
                    EmitStatements(doStatement.Body);
                    _indent--;
                    WriteLine("}");
                }

                break;
            }

            case VbSelectStatement selectStatement:
                WriteLine($"switch ({EmitExpression(selectStatement.Value)})");
                WriteLine("{");
                _indent++;
                foreach (var branch in selectStatement.Cases)
                {
                    foreach (var label in branch.Labels)
                    {
                        WriteLine($"{EmitCaseLabel(label)}");
                    }

                    _indent++;
                    EmitStatements(branch.Body);
                    WriteLine("break;");
                    _indent--;
                }

                if (selectStatement.ElseBody is not null)
                {
                    WriteLine("default:");
                    _indent++;
                    EmitStatements(selectStatement.ElseBody);
                    WriteLine("break;");
                    _indent--;
                }

                _indent--;
                WriteLine("}");
                break;

            case VbExitStatement exit:
                WriteLine(exit.Kind.ToUpperInvariant() switch
                {
                    "FUNCTION" => "return default;",
                    "SUB" => "return;",
                    _ => "break;",
                });
                break;
        }
    }

    private string EmitCaseLabel(VbExpression label) =>
        label switch
        {
            VbRangeExpression range =>
                $"case >= {EmitExpression(range.From)} and <= {EmitExpression(range.To)}:",
            VbIsPatternExpression pattern => pattern.Operator switch
            {
                "=" => $"case {EmitExpression(pattern.Value)}:",
                "<>" => $"case not {EmitExpression(pattern.Value)}:",
                _ => $"case {pattern.Operator} {EmitExpression(pattern.Value)}:",
            },
            _ => $"case {EmitExpression(label)}:",
        };

    private string EmitExpression(VbExpression expression)
    {
        switch (expression)
        {
            case VbLiteralExpression literal:
                return literal.LiteralKind switch
                {
                    "String" => Quote((string)(literal.Value ?? string.Empty)),
                    "Boolean" => (bool)(literal.Value ?? false) ? "true" : "false",
                    "Null" => "null",
                    _ => (string)(literal.Value ?? "0"),
                };

            case VbVariableExpression variable:
                return string.Equals(variable.Name, "Me", StringComparison.OrdinalIgnoreCase)
                    ? "this"
                    : variable.Name;

            case VbAtPathExpression atPath:
                return $"Data[\"{atPath.Raw}\"]";

            case VbCallExpression call:
                return EmitCall(call);

            case VbMemberExpression member:
                var target = EmitExpression(member.Target);
                if (member.Target is VbVariableExpression debugTarget &&
                    string.Equals(debugTarget.Name, "Debug", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(member.Member, "Print", StringComparison.OrdinalIgnoreCase))
                {
                    var args = member.Arguments is null
                        ? string.Empty
                        : string.Join(", ", member.Arguments.Select(EmitExpression));
                    return $"Console.WriteLine({args})";
                }

                return member.Arguments is null
                    ? $"{target}.{member.Member}"
                    : $"{target}.{member.Member}({string.Join(", ", member.Arguments.Select(EmitExpression))})";

            case VbBinaryExpression binary:
                return EmitBinary(binary);

            case VbUnaryExpression unary:
                return unary.Operator == "Not"
                    ? $"!({EmitExpression(unary.Operand)})"
                    : $"-({EmitExpression(unary.Operand)})";

            case VbRangeExpression range:
                return $"{EmitExpression(range.From)}";

            case VbIsPatternExpression pattern:
                return EmitExpression(pattern.Value);

            default:
                return "null";
        }
    }

    private string EmitBinary(VbBinaryExpression binary)
    {
        var left = EmitExpression(binary.Left);
        var right = EmitExpression(binary.Right);
        return binary.Operator switch
        {
            "=" => $"{left} == {right}",
            "<>" => $"{left} != {right}",
            "And" => $"{left} && {right}",
            "Or" => $"{left} || {right}",
            "Xor" => $"{left} ^ {right}",
            "&" => $"{left} + {right}",
            "Mod" => $"{left} % {right}",
            "\\" => $"{left} / {right}",
            "^" => $"Math.Pow({left}, {right})",
            "Is" => right == "null" ? $"{left} is null" : $"{left} == {right}",
            _ => $"{left} {binary.Operator} {right}",
        };
    }

    /// <summary>Translates one built-in call the way a developer would write it by hand.</summary>
    private string EmitCall(VbCallExpression call)
    {
        var args = call.Arguments.Select(EmitExpression).ToList();
        var lower = call.Name.ToLowerInvariant();

        switch (lower)
        {
            case "today":
                return "DateTime.Today";
            case "now":
                return "DateTime.Now";
            case "format":
                return $"{args[0]}.ToString({args[1]}, CultureInfo.InvariantCulture)";
            case "len":
                return $"({args[0]} ?? \"\").Length";
            case "ucase":
                return $"{args[0]}.ToUpperInvariant()";
            case "lcase":
                return $"{args[0]}.ToLowerInvariant()";
            case "trim":
                return $"{args[0]}.Trim()";
            case "mid":
                return args.Count == 2
                    ? $"{args[0]}.Substring({args[1]} - 1)"
                    : $"{args[0]}.Substring({args[1]} - 1, {args[2]})";
            case "instr":
                return args.Count == 2
                    ? $"{args[0]}.IndexOf({args[1]}, StringComparison.OrdinalIgnoreCase) + 1"
                    : $"{args[1]}.Substring({args[0]} - 1).IndexOf({args[2]}, StringComparison.OrdinalIgnoreCase) + {args[0]}";
            case "left":
                return $"{args[0]}.Substring(0, {args[1]})";
            case "right":
                return $"{args[0]}.Substring({args[0]}.Length - {args[1]})";
            case "replace":
                return $"{args[0]}.Replace({args[1]}, {args[2]})";
            case "cint":
                return $"Convert.ToInt32({args[0]})";
            case "clng":
                return $"Convert.ToInt64({args[0]})";
            case "cdbl":
                return $"Convert.ToDouble({args[0]})";
            case "cstr":
                return $"Convert.ToString({args[0]})";
            case "cbool":
                return $"Convert.ToBoolean({args[0]})";
            case "cdate":
                return $"DateTime.Parse({args[0]}, CultureInfo.InvariantCulture)";
            case "abs":
                return $"Math.Abs({args[0]})";
            case "round":
                return args.Count == 1 ? $"Math.Round({args[0]})" : $"Math.Round({args[0]}, {args[1]})";
            case "int":
                return $"Math.Floor({args[0]})";
            case "isnumeric":
                return $"double.TryParse(Convert.ToString({args[0]}), NumberStyles.Any, CultureInfo.InvariantCulture, out _)";
            case "msgbox":
                return $"ShowMessage({args[0]})";
            default:
                return $"{call.Name}({string.Join(", ", args)})";
        }
    }

    private static bool TryParseWholeStep(string text, out long value)
    {
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var asDouble) &&
            asDouble == Math.Truncate(asDouble))
        {
            value = (long)asDouble;
            return true;
        }

        value = 0;
        return false;
    }

    private static string DefaultValue(string type) => type switch
    {
        "string" => "\"\"",
        "int" or "long" or "byte" => "0",
        "float" or "double" or "decimal" => "0",
        "bool" => "false",
        "DateTime" => "default",
        _ => "null",
    };

    private static string InferLiteralType(VbExpression expression) =>
        expression switch
        {
            VbLiteralExpression literal => literal.LiteralKind switch
            {
                "String" => "string",
                "Boolean" => "bool",
                "Null" => "object",
                _ => literal.Value is string text && text.Contains('.') ? "double" : "int",
            },
            _ => "object",
        };

    private static string Quote(string value)
    {
        var escaped = value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return $"\"{escaped}\"";
    }

    private void WriteLine(string text) =>
        _output.AppendLine(new string(' ', _indent * 4) + text);

    private static bool UsesMsgBox(VbProgram program)
    {
        var found = false;
        void CheckStatements(IReadOnlyList<VbStatement> statements)
        {
            foreach (var statement in statements)
            {
                CheckStatement(statement);
            }
        }

        void CheckStatement(VbStatement statement)
        {
            switch (statement)
            {
                case VbCallStatement call:
                    CheckExpression(call.Call);
                    break;
                case VbAssignStatement assign:
                    CheckExpression(assign.Value);
                    break;
                case VbIfStatement ifStatement:
                    CheckStatements(ifStatement.ThenBody);
                    foreach (var branch in ifStatement.ElseIfs)
                    {
                        CheckStatements(branch.Body);
                    }

                    if (ifStatement.ElseBody is not null)
                    {
                        CheckStatements(ifStatement.ElseBody);
                    }

                    break;
                case VbForStatement forStatement:
                    CheckStatements(forStatement.Body);
                    break;
                case VbWhileStatement whileStatement:
                    CheckStatements(whileStatement.Body);
                    break;
                case VbDoStatement doStatement:
                    CheckStatements(doStatement.Body);
                    break;
                case VbSelectStatement selectStatement:
                    foreach (var branch in selectStatement.Cases)
                    {
                        CheckStatements(branch.Body);
                    }

                    if (selectStatement.ElseBody is not null)
                    {
                        CheckStatements(selectStatement.ElseBody);
                    }

                    break;
            }
        }

        void CheckExpression(VbExpression expression)
        {
            switch (expression)
            {
                case VbCallExpression call:
                    if (string.Equals(call.Name, "MsgBox", StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                    }

                    foreach (var arg in call.Arguments)
                    {
                        CheckExpression(arg);
                    }

                    break;
                case VbBinaryExpression binary:
                    CheckExpression(binary.Left);
                    CheckExpression(binary.Right);
                    break;
                case VbUnaryExpression unary:
                    CheckExpression(unary.Operand);
                    break;
                case VbMemberExpression member:
                    CheckExpression(member.Target);
                    if (member.Arguments is not null)
                    {
                        foreach (var arg in member.Arguments)
                        {
                            CheckExpression(arg);
                        }
                    }

                    break;
            }
        }

        foreach (var procedure in program.Procedures)
        {
            CheckStatements(procedure.Body);
        }

        CheckStatements(program.TopLevelStatements);
        return found;
    }
}
