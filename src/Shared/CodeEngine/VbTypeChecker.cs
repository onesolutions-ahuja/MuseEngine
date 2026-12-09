namespace Platform.CodeEngine;

/// <summary>
/// Binder and type checker for VB6-style code. It walks the parsed AST
/// with a scope per block and checks, in plain terms:
/// - every variable is declared with Dim (or is a For loop variable, a
///   parameter, or the function name used as its return value);
/// - no variable is declared twice in the same scope;
/// - assignments put the right kind of value in a variable;
/// - built-in functions are called with the right number of arguments;
/// - only known functions are called (member calls on an object, such as
///   TextBox.Text, are allowed — the object supplies them at run time);
/// - @ data paths are well formed;
/// - Like has no C# equivalent and is rejected.
/// A program with any diagnostic fails to compile; the diagnostics are
/// what App Studio shows as red marks while typing.
/// </summary>
internal sealed class VbTypeChecker
{
    private static readonly HashSet<string> NumericTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "int", "long", "float", "double", "decimal", "byte",
    };

    /// <summary>Built-in name (lowercase) -> (minimum args, maximum args, return type).</summary>
    private static readonly IReadOnlyDictionary<string, (int Min, int Max, string Returns)> BuiltinArity =
        new Dictionary<string, (int, int, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["today"] = (0, 0, "DateTime"),
            ["now"] = (0, 0, "DateTime"),
            ["format"] = (2, 2, "string"),
            ["len"] = (1, 1, "int"),
            ["ucase"] = (1, 1, "string"),
            ["lcase"] = (1, 1, "string"),
            ["trim"] = (1, 1, "string"),
            ["mid"] = (2, 3, "string"),
            ["instr"] = (2, 3, "int"),
            ["left"] = (2, 2, "string"),
            ["right"] = (2, 2, "string"),
            ["replace"] = (3, 3, "string"),
            ["cint"] = (1, 1, "int"),
            ["clng"] = (1, 1, "long"),
            ["cdbl"] = (1, 1, "double"),
            ["cstr"] = (1, 1, "string"),
            ["cbool"] = (1, 1, "bool"),
            ["cdate"] = (1, 1, "DateTime"),
            ["abs"] = (1, 1, "double"),
            ["round"] = (1, 2, "double"),
            ["int"] = (1, 1, "double"),
            ["isnumeric"] = (1, 1, "bool"),
            ["msgbox"] = (1, 1, "object"),
        };

    /// <summary>
    /// Calls the generated app itself provides (not VB6 built-ins):
    /// NavigateTo("Checkout") moves to another page of the same app.
    /// The generated page class has a NavigateTo method; the call is
    /// emitted as written. Name (lowercase) -> (minimum args, maximum args).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, (int Min, int Max)> AppCalls =
        new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase)
        {
            ["navigateto"] = (1, 1),
        };

    private readonly List<CodeDiagnostic> _diagnostics = new();
    private readonly List<Dictionary<string, string>> _scopes = new();
    private readonly Dictionary<string, VbProcedure> _procedures = new(StringComparer.OrdinalIgnoreCase);
    private string? _functionName;
    private string? _functionReturnType;

    public IReadOnlyList<CodeDiagnostic> Diagnostics => _diagnostics;

    /// <summary>
    /// Checks a parsed program. `knownVariables` is the page's
    /// (General)/(Declarations) section: name -> VB6 type, for example
    /// { "Total": "Integer" }. Those are module-level variables in VB6 —
    /// every handler on the page can use them without a Dim of its own —
    /// so they are declared in an outer scope before the procedures
    /// are checked. Without this, a page OnLoad using a declared
    /// variable would fail as "undeclared" at Publish time.
    /// </summary>
    public void Check(VbProgram program, IReadOnlyDictionary<string, string>? knownVariables = null)
    {
        if (knownVariables is { Count: > 0 })
        {
            PushScope();
            foreach (var (name, vbType) in knownVariables)
            {
                Declare(name, MapVbType(vbType, 1), 1);
            }
        }

        foreach (var procedure in program.Procedures)
        {
            _procedures[procedure.Name] = procedure;
        }

        foreach (var procedure in program.Procedures)
        {
            CheckProcedure(procedure);
        }

        if (program.TopLevelStatements.Count > 0)
        {
            PushScope();
            _functionName = null;
            _functionReturnType = null;
            CheckStatements(program.TopLevelStatements);
            PopScope();
        }

        if (knownVariables is { Count: > 0 })
        {
            PopScope();
        }
    }

    private void CheckProcedure(VbProcedure procedure)
    {
        PushScope();
        _functionName = procedure.IsFunction ? procedure.Name : null;
        if (procedure.IsFunction && procedure.ReturnVbType is not null)
        {
            CheckKnownType(procedure.ReturnVbType, procedure.Line);
        }

        _functionReturnType = procedure.IsFunction
            ? MapVbType(procedure.ReturnVbType ?? "Variant", procedure.Line)
            : null;

        foreach (var parameter in procedure.Parameters)
        {
            CheckKnownType(parameter.VbType, parameter.Line);
            Declare(parameter.Name, MapVbType(parameter.VbType, parameter.Line), parameter.Line);
        }

        if (procedure.IsFunction && _functionReturnType is not null)
        {
            _scopes[^1][procedure.Name.ToLowerInvariant()] = _functionReturnType;
        }

        CheckStatements(procedure.Body);
        PopScope();
        _functionName = null;
        _functionReturnType = null;
    }

    private void CheckKnownType(string vbType, int line)
    {
        if (IsKnownVbType(vbType))
        {
            return;
        }

        _diagnostics.Add(new CodeDiagnostic(
            "UNKNOWN_TYPE",
            $"'{vbType}' is not a known type. Use String, Integer, Long, Double, Boolean, Date, Decimal or Object.",
            line));
    }

    private void PushScope() => _scopes.Add(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    private void PopScope() => _scopes.RemoveAt(_scopes.Count - 1);

    private void Declare(string name, string type, int line)
    {
        var scope = _scopes[^1];
        if (scope.ContainsKey(name))
        {
            _diagnostics.Add(new CodeDiagnostic(
                "DUPLICATE_VARIABLE",
                $"Variable '{name}' is already declared in this procedure.",
                line));
            return;
        }

        scope[name] = type;
    }

    private string? Lookup(string name)
    {
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].TryGetValue(name, out var type))
            {
                return type;
            }
        }

        return null;
    }

    private void CheckStatements(IReadOnlyList<VbStatement> statements)
    {
        foreach (var statement in statements)
        {
            CheckStatement(statement);
        }
    }

    private void CheckStatement(VbStatement statement)
    {
        switch (statement)
        {
            case VbDimStatement dim:
                CheckKnownType(dim.VbType, dim.Line);
                Declare(dim.Name, MapVbType(dim.VbType, dim.Line), dim.Line);
                break;

            case VbConstStatement constant:
                var constType = InferType(constant.Value);
                Declare(constant.Name, constType, constant.Line);
                break;

            case VbAssignStatement assign:
                CheckAssign(assign);
                break;

            case VbCallStatement call:
                InferType(call.Call);
                break;

            case VbIfStatement ifStatement:
                // VB6 Dim is procedure-scoped, not block-scoped, so If
                // branches share the procedure scope — no new scope here.
                RequireBoolean(ifStatement.Condition, "If");
                CheckStatements(ifStatement.ThenBody);
                foreach (var elseIf in ifStatement.ElseIfs)
                {
                    RequireBoolean(elseIf.Condition, "ElseIf");
                    CheckStatements(elseIf.Body);
                }

                if (ifStatement.ElseBody is not null)
                {
                    CheckStatements(ifStatement.ElseBody);
                }

                break;

            case VbForStatement forStatement:
                var fromType = InferType(forStatement.From);
                _ = InferType(forStatement.To);
                if (forStatement.Step is not null)
                {
                    InferType(forStatement.Step);
                }

                if (!IsCompatible("int", fromType) && !IsCompatible("double", fromType) && fromType != "object")
                {
                    _diagnostics.Add(new CodeDiagnostic(
                        "TYPE_MISMATCH",
                        $"A For loop counts with numbers, not {DescribeType(fromType)}.",
                        forStatement.Line));
                }

                // The loop variable is the procedure's variable: Dim it
                // here when it is not declared already (VB6 allows that),
                // and reuse it when it is.
                if (Lookup(forStatement.Variable) is null)
                {
                    _scopes[^1][forStatement.Variable.ToLowerInvariant()] =
                        NumericTypes.Contains(fromType) ? fromType : "int";
                }

                CheckStatements(forStatement.Body);
                break;

            case VbWhileStatement whileStatement:
                RequireBoolean(whileStatement.Condition, "While");
                CheckStatements(whileStatement.Body);
                break;

            case VbDoStatement doStatement:
                RequireBoolean(doStatement.Condition, "Do");
                CheckStatements(doStatement.Body);
                break;

            case VbSelectStatement selectStatement:
                InferType(selectStatement.Value);
                foreach (var branch in selectStatement.Cases)
                {
                    foreach (var label in branch.Labels)
                    {
                        InferType(label);
                    }

                    CheckStatements(branch.Body);
                }

                if (selectStatement.ElseBody is not null)
                {
                    CheckStatements(selectStatement.ElseBody);
                }

                break;

            case VbExitStatement exit:
                if (exit.Kind.Equals("Function", StringComparison.OrdinalIgnoreCase) && _functionName is null)
                {
                    _diagnostics.Add(new CodeDiagnostic(
                        "TYPE_MISMATCH",
                        "Exit Function is only allowed inside a Function.",
                        exit.Line));
                }

                break;
        }
    }

    private void CheckAssign(VbAssignStatement assign)
    {
        var valueType = InferType(assign.Value);

        // Assigning to the function name is how VB6 returns a value.
        if (assign.Target is VbVariableExpression variable &&
            _functionName is not null &&
            string.Equals(variable.Name, _functionName, StringComparison.OrdinalIgnoreCase))
        {
            if (_functionReturnType is not null && !IsCompatible(_functionReturnType, valueType))
            {
                _diagnostics.Add(new CodeDiagnostic(
                    "TYPE_MISMATCH",
                    $"Function '{_functionName}' returns {_functionReturnType}, " +
                    $"but this assigns {DescribeType(valueType)}.",
                    assign.Line));
            }

            return;
        }

        var targetType = TargetType(assign.Target);
        if (targetType is null)
        {
            return;
        }

        if (!IsCompatible(targetType, valueType))
        {
            _diagnostics.Add(new CodeDiagnostic(
                "TYPE_MISMATCH",
                $"Cannot put {DescribeType(valueType)} into '{DescribeTarget(assign.Target)}' " +
                $"({DescribeType(targetType)}).",
                assign.Line));
        }
    }

    private string? TargetType(VbExpression target)
    {
        return target switch
        {
            VbVariableExpression variable => Lookup(variable.Name) ?? Undeclared(variable),
            VbMemberExpression => "object",
            _ => "object",
        };
    }

    private string? Undeclared(VbVariableExpression variable)
    {
        _diagnostics.Add(new CodeDiagnostic(
            "UNDECLARED_VARIABLE",
            $"Variable '{variable.Name}' is not declared. Add 'Dim {variable.Name} As ...' first.",
            variable.Line));
        return null;
    }

    private string DescribeTarget(VbExpression target) =>
        target switch
        {
            VbVariableExpression variable => variable.Name,
            VbMemberExpression member => member.Member,
            _ => "the target",
        };

    private void RequireBoolean(VbExpression condition, string where)
    {
        var type = InferType(condition);
        if (type is "bool" or "object")
        {
            return;
        }

        _diagnostics.Add(new CodeDiagnostic(
            "TYPE_MISMATCH",
            $"{where} needs a true/false condition, not {DescribeType(type)}.",
            condition.Line));
    }

    /// <summary>Infers the C# type of an expression, reporting problems as it goes.</summary>
    private string InferType(VbExpression expression)
    {
        switch (expression)
        {
            case VbLiteralExpression literal:
                return literal.LiteralKind switch
                {
                    "String" => "string",
                    "Boolean" => "bool",
                    "Null" => "object",
                    _ => literal.Value is string text && text.Contains('.') ? "double" : "int",
                };

            case VbVariableExpression variable:
                if (string.Equals(variable.Name, "Me", StringComparison.OrdinalIgnoreCase))
                {
                    return "object";
                }

                return Lookup(variable.Name) ?? Undeclared(variable) ?? "object";

            case VbAtPathExpression atPath:
                CheckAtPath(atPath);
                return "object";

            case VbCallExpression call:
                return InferCallType(call);

            case VbMemberExpression member:
                // Debug.Print is a real thing: write to the console.
                if (member.Target is VbVariableExpression debugTarget &&
                    string.Equals(debugTarget.Name, "Debug", StringComparison.OrdinalIgnoreCase))
                {
                    if (member.Arguments is not null)
                    {
                        foreach (var arg in member.Arguments)
                        {
                            InferType(arg);
                        }
                    }

                    return "object";
                }

                InferType(member.Target);
                if (member.Arguments is not null)
                {
                    foreach (var arg in member.Arguments)
                    {
                        InferType(arg);
                    }
                }

                return "object";

            case VbBinaryExpression binary:
                return InferBinaryType(binary);

            case VbUnaryExpression unary:
                var operandType = InferType(unary.Operand);
                if (unary.Operator == "Not")
                {
                    if (operandType is not ("bool" or "object"))
                    {
                        _diagnostics.Add(new CodeDiagnostic(
                            "TYPE_MISMATCH",
                            $"Not needs a true/false value, not {DescribeType(operandType)}.",
                            unary.Line));
                    }

                    return "bool";
                }

                return operandType;

            case VbRangeExpression range:
                InferType(range.From);
                InferType(range.To);
                return "object";

            case VbIsPatternExpression pattern:
                InferType(pattern.Value);
                return "bool";

            default:
                return "object";
        }
    }

    private string InferCallType(VbCallExpression call)
    {
        foreach (var arg in call.Arguments)
        {
            InferType(arg);
        }

        var lower = call.Name.ToLowerInvariant();
        if (AppCalls.TryGetValue(lower, out var appCall))
        {
            if (call.Arguments.Count < appCall.Min || call.Arguments.Count > appCall.Max)
            {
                _diagnostics.Add(new CodeDiagnostic(
                    "WRONG_ARGUMENT_COUNT",
                    $"'{call.Name}' takes {appCall.Min} argument(s), but {call.Arguments.Count} were given.",
                    call.Line));
            }

            return "object";
        }

        if (BuiltinArity.TryGetValue(lower, out var builtin))
        {
            if (call.Arguments.Count < builtin.Min || call.Arguments.Count > builtin.Max)
            {
                _diagnostics.Add(new CodeDiagnostic(
                    "WRONG_ARGUMENT_COUNT",
                    $"'{call.Name}' takes {(builtin.Min == builtin.Max ? builtin.Min.ToString() : $"{builtin.Min} to {builtin.Max}")} " +
                    $"argument(s), but {call.Arguments.Count} were given.",
                    call.Line));
            }

            return builtin.Returns;
        }

        if (_procedures.TryGetValue(call.Name, out var procedure))
        {
            if (call.Arguments.Count != procedure.Parameters.Count)
            {
                _diagnostics.Add(new CodeDiagnostic(
                    "WRONG_ARGUMENT_COUNT",
                    $"'{call.Name}' takes {procedure.Parameters.Count} argument(s), " +
                    $"but {call.Arguments.Count} were given.",
                    call.Line));
            }

            return procedure.IsFunction
                ? MapVbType(procedure.ReturnVbType ?? "Variant", call.Line)
                : "object";
        }

        _diagnostics.Add(new CodeDiagnostic(
            "UNKNOWN_FUNCTION",
            $"'{call.Name}' is not a known function. Check the spelling, or add it as a Sub/Function.",
            call.Line));
        return "object";
    }

    private string InferBinaryType(VbBinaryExpression binary)
    {
        var left = InferType(binary.Left);
        var right = InferType(binary.Right);

        switch (binary.Operator)
        {
            case "=":
            case "<>":
            case "<":
            case ">":
            case "<=":
            case ">=":
            case "Is":
                return "bool";

            case "Like":
                _diagnostics.Add(new CodeDiagnostic(
                    "UNSUPPORTED_OPERATOR",
                    "Like has no C# equivalent. Compare the text with InStr or an exact match instead.",
                    binary.Line));
                return "bool";

            case "And":
            case "Or":
            case "Xor":
                if (left is not ("bool" or "object") || right is not ("bool" or "object"))
                {
                    _diagnostics.Add(new CodeDiagnostic(
                        "TYPE_MISMATCH",
                        $"'{binary.Operator}' needs true/false values, not {DescribeType(left)} and {DescribeType(right)}.",
                        binary.Line));
                }

                return "bool";

            case "&":
                return "string";

            case "+":
            case "-":
            case "*":
            case "/":
            case "\\":
            case "^":
                if (left == "string" || right == "string")
                {
                    _diagnostics.Add(new CodeDiagnostic(
                        "TYPE_MISMATCH",
                        $"Cannot do maths on {DescribeType(left)} and {DescribeType(right)}. Use & to join text.",
                        binary.Line));
                }

                return left == "double" || right == "double" ? "double"
                    : left == "decimal" || right == "decimal" ? "decimal"
                    : left == "long" || right == "long" ? "long"
                    : "int";

            case "Mod":
                return "int";

            default:
                return "object";
        }
    }

    private void CheckAtPath(VbAtPathExpression atPath)
    {
        if (atPath.Segments.Count == 0)
        {
            _diagnostics.Add(new CodeDiagnostic(
                "INCOMPLETE_FORMULA",
                "An @ path needs an object name, for example @sale.item.categoryname.",
                atPath.Line));
            return;
        }

        foreach (var segment in atPath.Segments)
        {
            if (segment.Length == 0 || (!char.IsLetter(segment[0]) && segment[0] != '_') ||
                !segment.All(c => char.IsLetterOrDigit(c) || c == '_'))
            {
                _diagnostics.Add(new CodeDiagnostic(
                    "INCOMPLETE_FORMULA",
                    $"'{atPath.Raw}' is not a valid @ path. Names start with a letter and contain only letters, digits and _.",
                    atPath.Line));
                return;
            }
        }
    }

    internal static string MapVbType(string vbType, int line)
    {
        return vbType.ToLowerInvariant() switch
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
    }

    internal static bool IsKnownVbType(string vbType) =>
        vbType.ToLowerInvariant() is "string" or "integer" or "long" or "single" or "double"
            or "boolean" or "date" or "variant" or "object" or "decimal" or "currency" or "byte";

    private static bool IsCompatible(string target, string value)
    {
        if (target == value || target == "object" || value == "object")
        {
            return true;
        }

        if (NumericTypes.Contains(target) && NumericTypes.Contains(value))
        {
            return true;
        }

        return false;
    }

    private static string DescribeType(string type) => type switch
    {
        "int" => "a whole number (Integer)",
        "long" => "a whole number (Long)",
        "double" => "a number (Double)",
        "decimal" => "a number (Decimal)",
        "float" => "a number (Single)",
        "string" => "text (String)",
        "bool" => "true/false (Boolean)",
        "DateTime" => "a date (Date)",
        "object" => "a value",
        _ => type,
    };
}
