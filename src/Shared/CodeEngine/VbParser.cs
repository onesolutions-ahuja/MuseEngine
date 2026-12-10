namespace Platform.CodeEngine;

/// <summary>
/// Recursive-descent parser for VB6-style code: Sub/Function procedures,
/// Dim/Const, assignment, If, For, While, Do, Select Case, Exit, calls,
/// and expressions (including @ data paths). Anything it cannot parse is
/// a diagnostic with a line number — never a silent guess.
/// </summary>
internal sealed class VbParser
{
    private static readonly HashSet<string> RawSqlStarters = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "INSERT", "UPDATE", "DELETE", "DROP", "EXEC", "EXECUTE", "CREATE",
    };

    private readonly List<VbToken> _tokens;
    private readonly List<CodeDiagnostic> _diagnostics = new();
    private int _pos;

    public VbParser(IReadOnlyList<VbToken> tokens)
    {
        _tokens = tokens.ToList();
    }

    public IReadOnlyList<CodeDiagnostic> Diagnostics => _diagnostics;

    private VbToken Current => _tokens[_pos];
    private VbToken PeekAt(int offset) => _tokens[Math.Min(_pos + offset, _tokens.Count - 1)];
    private bool AtEnd => Current.Kind == VbTokenKind.EndOfFile;

    private VbToken Advance()
    {
        var token = Current;
        if (_pos < _tokens.Count - 1)
        {
            _pos++;
        }

        return token;
    }

    private bool AtKeyword(string word) =>
        Current.Kind == VbTokenKind.Keyword && string.Equals(Current.Text, word, StringComparison.OrdinalIgnoreCase);

    private bool AtKeywordAny(params string[] words) => words.Any(AtKeyword);

    private bool AtSymbol(string symbol) =>
        Current.Kind == VbTokenKind.Symbol && Current.Text == symbol;

    private bool AtIdentifier(string word) =>
        Current.Kind == VbTokenKind.Identifier && string.Equals(Current.Text, word, StringComparison.OrdinalIgnoreCase);

    private bool AtSeparator => Current.Kind == VbTokenKind.NewLine || AtSymbol(":") || AtEnd;

    private bool MatchKeyword(string word)
    {
        if (!AtKeyword(word))
        {
            return false;
        }

        Advance();
        return true;
    }

    private bool MatchSymbol(string symbol)
    {
        if (!AtSymbol(symbol))
        {
            return false;
        }

        Advance();
        return true;
    }

    private void SkipSeparators()
    {
        while (Current.Kind == VbTokenKind.NewLine || AtSymbol(":"))
        {
            Advance();
        }
    }

    private void SkipToNextLine()
    {
        while (!AtEnd && Current.Kind != VbTokenKind.NewLine)
        {
            Advance();
        }
    }

    private void ExpectKeyword(string word, string what)
    {
        if (!MatchKeyword(word))
        {
            _diagnostics.Add(new CodeDiagnostic(
                "PARSE_ERROR",
                $"Expected '{word}' {what}.",
                Current.Line));
        }
    }

    private void ExpectSymbol(string symbol, string what)
    {
        if (!MatchSymbol(symbol))
        {
            _diagnostics.Add(new CodeDiagnostic(
                "PARSE_ERROR",
                $"Expected '{symbol}' {what}.",
                Current.Line));
        }
    }

    private string? ExpectIdentifier(string what)
    {
        if (Current.Kind is VbTokenKind.Identifier or VbTokenKind.Keyword)
        {
            return Advance().Text;
        }

        _diagnostics.Add(new CodeDiagnostic(
            "PARSE_ERROR",
            $"Expected a name {what}.",
            Current.Line));
        return null;
    }

    public VbProgram ParseProgram()
    {
        var procedures = new List<VbProcedure>();
        var topLevel = new List<VbStatement>();
        SkipSeparators();

        while (!AtEnd)
        {
            if (AtKeyword("Sub") || AtKeyword("Function"))
            {
                var procedure = ParseProcedure();
                if (procedure is not null)
                {
                    procedures.Add(procedure);
                }
            }
            else
            {
                topLevel.AddRange(ParseStatement());
            }

            SkipSeparators();
        }

        return new VbProgram(procedures, topLevel, 1);
    }

    private VbProcedure? ParseProcedure()
    {
        var start = Current;
        var isFunction = AtKeyword("Function");
        Advance();

        var name = ExpectIdentifier("after Sub/Function") ?? "Unnamed";
        ExpectSymbol("(", "after the procedure name");

        var parameters = new List<VbParameter>();
        while (!AtEnd && !AtSymbol(")"))
        {
            MatchKeyword("ByVal");
            MatchKeyword("ByRef");
            var paramLine = Current.Line;
            var paramName = ExpectIdentifier("in the parameter list") ?? "value";
            var type = "Variant";
            if (MatchKeyword("As"))
            {
                type = ExpectIdentifier("after As") ?? "Variant";
            }

            parameters.Add(new VbParameter(paramName, type, paramLine));
            if (!MatchSymbol(","))
            {
                break;
            }
        }

        ExpectSymbol(")", "after the parameter list");

        string? returnType = null;
        if (isFunction && MatchKeyword("As"))
        {
            returnType = ExpectIdentifier("after As");
        }

        SkipSeparators();
        var body = ParseBlock("End");
        ExpectKeyword("End", "at the end of the procedure");
        ExpectKeyword(isFunction ? "Function" : "Sub", "at the end of the procedure");

        return new VbProcedure(isFunction, name, parameters, returnType, body, start.Line);
    }

    /// <summary>Parses statements until one of the terminator keywords (or end of file).</summary>
    private List<VbStatement> ParseBlock(params string[] terminators)
    {
        var statements = new List<VbStatement>();
        SkipSeparators();

        while (!AtEnd && !AtKeywordAny(terminators))
        {
            statements.AddRange(ParseStatement());

            if (!AtSeparator && !AtKeywordAny(terminators))
            {
                _diagnostics.Add(new CodeDiagnostic(
                    "PARSE_ERROR",
                    $"Expected the end of the line after '{Current.Text}'.",
                    Current.Line));
                SkipToNextLine();
            }

            SkipSeparators();
        }

        return statements;
    }

    private IReadOnlyList<VbStatement> ParseStatement()
    {
        var start = Current;

        // Rem comment.
        if (AtIdentifier("Rem"))
        {
            SkipToNextLine();
            return [];
        }

        if (Current.Kind == VbTokenKind.Keyword)
        {
            switch (Current.Text.ToUpperInvariant())
            {
                case "DIM":
                    return ParseDim();
                case "CONST":
                    return ParseConst();
                case "IF":
                    return [ParseIf()];
                case "FOR":
                    return [ParseFor()];
                case "WHILE":
                    return [ParseWhile()];
                case "DO":
                    return [ParseDo()];
                case "SELECT":
                    // "Select" is a VB keyword, so it reaches this switch
                    // before the raw-SQL check below. Only "Select Case"
                    // is a real VB statement; anything else starting with
                    // Select (for example "SELECT * FROM sale") is raw SQL.
                    if (PeekAt(1).Kind == VbTokenKind.Keyword
                        && string.Equals(PeekAt(1).Text, "Case", StringComparison.OrdinalIgnoreCase))
                    {
                        return [ParseSelect()];
                    }

                    _diagnostics.Add(new CodeDiagnostic(
                        "FORBIDDEN_RAW_SQL",
                        "Raw SQL ('Select') is forbidden in user code. Use @ data bindings instead.",
                        start.Line));
                    SkipToNextLine();
                    return [];
                case "EXIT":
                    return [ParseExit()];
                case "CALL":
                    Advance();
                    return [new VbCallStatement(ParseCallOrVariable(), start.Line)];
                case "SET":
                case "LET":
                    Advance();
                    return [ParseAssignment()];
                case "ON":
                    _diagnostics.Add(new CodeDiagnostic(
                        "UNSUPPORTED_STATEMENT",
                        "On Error is not supported. Write code that checks its values instead.",
                        start.Line));
                    SkipToNextLine();
                    return [];
                case "END":
                    _diagnostics.Add(new CodeDiagnostic(
                        "UNSUPPORTED_STATEMENT",
                        "The End statement is not supported.",
                        start.Line));
                    SkipToNextLine();
                    return [];
                case "WITH":
                case "TYPE":
                case "REDIM":
                case "ERASE":
                case "RETURN":
                case "RESUME":
                    _diagnostics.Add(new CodeDiagnostic(
                        "UNSUPPORTED_STATEMENT",
                        $"'{Current.Text}' is not supported in VB6-style code here.",
                        start.Line));
                    SkipToNextLine();
                    return [];
            }
        }

        if (Current.Kind == VbTokenKind.Identifier)
        {
            if (RawSqlStarters.Contains(Current.Text))
            {
                _diagnostics.Add(new CodeDiagnostic(
                    "FORBIDDEN_RAW_SQL",
                    $"Raw SQL ('{Current.Text}') is forbidden in user code. Use @ data bindings instead.",
                    start.Line));
                SkipToNextLine();
                return [];
            }

            // MsgBox "Saved" — a call with no parentheses.
            if (string.Equals(Current.Text, "MsgBox", StringComparison.OrdinalIgnoreCase))
            {
                Advance();
                var args = ParseArgumentList(bare: true);
                return [new VbCallStatement(new VbCallExpression("MsgBox", args, start.Line), start.Line)];
            }

            // Assignment? Try a target, then '='.
            var saved = _pos;
            var target = TryParseTarget();
            if (target is not null && AtSymbol("="))
            {
                Advance();
                var value = ParseExpression();
                return [new VbAssignStatement(target, value, start.Line)];
            }

            _pos = saved;

            // Bare call with arguments and no parentheses: DoSomething x, y.
            // Only when the next token can start an argument (a value, an
            // @ path, or a minus sign) — not an operator, and not "(":
            // "DoSomething()" is a parenthesised call with no arguments,
            // which ParseExpression handles; the bare-call path would
            // read the "(" as the start of a value and fail on ")".
            var next = PeekAt(1);
            var startsArgument = next.Kind is VbTokenKind.Number or VbTokenKind.String or VbTokenKind.Identifier
                || (next.Kind == VbTokenKind.Symbol && next.Text is "@" or "-");
            if (startsArgument)
            {
                var callName = Advance().Text;
                var args = ParseArgumentList(bare: true);
                return [new VbCallStatement(new VbCallExpression(callName, args, start.Line), start.Line)];
            }
        }

        // Any other expression used as a statement (a call, usually).
        var expression = ParseExpression();
        return [new VbCallStatement(expression, start.Line)];
    }

    private VbExpression? TryParseTarget()
    {
        if (Current.Kind != VbTokenKind.Identifier && !AtKeyword("Me"))
        {
            return null;
        }

        VbExpression target = new VbVariableExpression(Advance().Text, Current.Line);
        while (AtSymbol("."))
        {
            Advance();
            var member = ExpectIdentifier("after '.'");
            if (member is null)
            {
                return null;
            }

            target = new VbMemberExpression(target, member, null, target.Line);
        }

        return target;
    }

    private VbStatement ParseAssignment()
    {
        var start = Current;
        var target = TryParseTarget();
        if (target is null)
        {
            _diagnostics.Add(new CodeDiagnostic("PARSE_ERROR", "Expected a variable to assign to.", start.Line));
            SkipToNextLine();
            return new VbCallStatement(new VbLiteralExpression(0, "Number", start.Line), start.Line);
        }

        if (!MatchSymbol("="))
        {
            _diagnostics.Add(new CodeDiagnostic("PARSE_ERROR", "Expected '=' in an assignment.", start.Line));
        }

        return new VbAssignStatement(target, ParseExpression(), start.Line);
    }

    private IReadOnlyList<VbStatement> ParseDim()
    {
        var start = Current;
        Advance();
        var statements = new List<VbStatement>();

        while (true)
        {
            var line = Current.Line;
            var name = ExpectIdentifier("after Dim");
            if (name is null)
            {
                break;
            }

            if (AtSymbol("("))
            {
                _diagnostics.Add(new CodeDiagnostic(
                    "UNSUPPORTED_STATEMENT",
                    "Arrays (Dim with a size) are not supported yet. Use a list binding instead.",
                    line));
                SkipToNextLine();
                break;
            }

            var type = "Variant";
            if (MatchKeyword("As"))
            {
                if (MatchKeyword("New"))
                {
                    _diagnostics.Add(new CodeDiagnostic(
                        "UNSUPPORTED_STATEMENT",
                        "'Dim As New' is not supported. Create the value with an assignment instead.",
                        line));
                }

                type = ExpectIdentifier("after As") ?? "Variant";
            }

            statements.Add(new VbDimStatement(name, type, line));

            if (!MatchSymbol(","))
            {
                break;
            }
        }

        return statements;
    }

    private IReadOnlyList<VbStatement> ParseConst()
    {
        var start = Current;
        Advance();
        var name = ExpectIdentifier("after Const") ?? "Value";
        if (!MatchSymbol("="))
        {
            _diagnostics.Add(new CodeDiagnostic("PARSE_ERROR", "Expected '=' in a Const declaration.", start.Line));
        }

        return [new VbConstStatement(name, ParseExpression(), start.Line)];
    }

    private VbStatement ParseIf()
    {
        var start = Current;
        Advance();
        var condition = ParseExpression();
        ExpectKeyword("Then", "in an If statement");

        // Single-line If: code follows on the same line.
        if (!AtSeparator)
        {
            var thenBody = ParseStatement();
            IReadOnlyList<VbStatement>? elseBody = null;
            if (AtKeyword("Else"))
            {
                Advance();
                elseBody = ParseStatement();
            }

            return new VbIfStatement(condition, thenBody, [], elseBody, start.Line);
        }

        var thenBlock = ParseBlock("ElseIf", "Else", "End");
        var elseIfs = new List<VbElseIfBranch>();
        while (AtKeyword("ElseIf"))
        {
            var elseIfLine = Current.Line;
            Advance();
            var elseIfCondition = ParseExpression();
            ExpectKeyword("Then", "in an ElseIf");
            var elseIfBody = ParseBlock("ElseIf", "Else", "End");
            elseIfs.Add(new VbElseIfBranch(elseIfCondition, elseIfBody, elseIfLine));
        }

        IReadOnlyList<VbStatement>? elseBlock = null;
        if (AtKeyword("Else"))
        {
            Advance();
            elseBlock = ParseBlock("End");
        }

        ExpectKeyword("End", "at the end of the If block");
        ExpectKeyword("If", "at the end of the If block");
        return new VbIfStatement(condition, thenBlock, elseIfs, elseBlock, start.Line);
    }

    private VbStatement ParseFor()
    {
        var start = Current;
        Advance();
        var variable = ExpectIdentifier("after For") ?? "i";
        ExpectSymbol("=", "in a For statement");
        var from = ParseExpression();
        ExpectKeyword("To", "in a For statement");
        var to = ParseExpression();
        VbExpression? step = null;
        if (MatchKeyword("Step"))
        {
            step = ParseExpression();
        }

        SkipSeparators();
        var body = ParseBlock("Next", "End");
        ExpectKeyword("Next", "at the end of the For loop");
        if (Current.Kind == VbTokenKind.Identifier)
        {
            Advance();
        }

        return new VbForStatement(variable, from, to, step, body, start.Line);
    }

    private VbStatement ParseWhile()
    {
        var start = Current;
        Advance();
        var condition = ParseExpression();
        SkipSeparators();
        var body = ParseBlock("Wend", "End");
        ExpectKeyword("Wend", "at the end of the While loop");
        return new VbWhileStatement(condition, body, start.Line);
    }

    private VbStatement ParseDo()
    {
        var start = Current;
        Advance();
        VbExpression? condition = null;
        var isUntil = false;
        var conditionAtLoop = false;

        if (AtKeyword("While") || AtKeyword("Until"))
        {
            isUntil = AtKeyword("Until");
            Advance();
            condition = ParseExpression();
        }

        SkipSeparators();
        var body = ParseBlock("Loop", "End");
        ExpectKeyword("Loop", "at the end of the Do loop");

        if (condition is null && (AtKeyword("While") || AtKeyword("Until")))
        {
            isUntil = AtKeyword("Until");
            Advance();
            condition = ParseExpression();
            conditionAtLoop = true;
        }

        condition ??= new VbLiteralExpression(true, "Boolean", start.Line);
        return new VbDoStatement(condition, isUntil, conditionAtLoop, body, start.Line);
    }

    private VbStatement ParseSelect()
    {
        var start = Current;
        Advance();
        ExpectKeyword("Case", "after Select");
        var value = ParseExpression();
        SkipSeparators();

        var cases = new List<VbCaseBranch>();
        IReadOnlyList<VbStatement>? elseBody = null;

        while (!AtEnd && !AtKeyword("End"))
        {
            if (!AtKeyword("Case"))
            {
                _diagnostics.Add(new CodeDiagnostic(
                    "PARSE_ERROR",
                    "Expected 'Case' inside a Select Case block.",
                    Current.Line));
                SkipToNextLine();
                SkipSeparators();
                continue;
            }

            Advance();
            if (AtKeyword("Else"))
            {
                Advance();
                SkipSeparators();
                elseBody = ParseBlock("End");
                break;
            }

            var labels = new List<VbExpression>();
            while (true)
            {
                labels.Add(ParseCaseLabel());
                if (!MatchSymbol(","))
                {
                    break;
                }
            }

            SkipSeparators();
            var body = ParseBlock("Case", "End");
            cases.Add(new VbCaseBranch(labels, body, start.Line));
            SkipSeparators();
        }

        ExpectKeyword("End", "at the end of the Select Case block");
        ExpectKeyword("Select", "at the end of the Select Case block");
        return new VbSelectStatement(value, cases, elseBody, start.Line);
    }

    private VbExpression ParseCaseLabel()
    {
        var start = Current;
        if (MatchKeyword("Is"))
        {
            var op = "=";
            if (AtSymbol("<>") || AtSymbol("<") || AtSymbol(">") || AtSymbol("<=") || AtSymbol(">=") || AtSymbol("="))
            {
                op = Advance().Text;
            }

            return new VbIsPatternExpression(op, ParseExpression(), start.Line);
        }

        var from = ParseExpression();
        if (MatchKeyword("To"))
        {
            return new VbRangeExpression(from, ParseExpression(), start.Line);
        }

        return from;
    }

    private VbStatement ParseExit()
    {
        var start = Current;
        Advance();
        var kind = "Sub";
        if (AtKeywordAny("Sub", "Function", "For", "Do"))
        {
            kind = Advance().Text;
        }
        else
        {
            _diagnostics.Add(new CodeDiagnostic(
                "PARSE_ERROR",
                "Expected Sub, Function, For or Do after Exit.",
                start.Line));
        }

        return new VbExitStatement(kind, start.Line);
    }

    // ------------------------------------------------------------------
    // Expressions. Precedence, loosest first:
    // Or/Xor, And, Not, comparison, &, +/-, Mod, *, /, \, ^, unary, primary.
    // ------------------------------------------------------------------

    private VbExpression ParseExpression() => ParseOr();

    private VbExpression ParseOr()
    {
        var left = ParseAnd();
        while (AtKeyword("Or") || AtKeyword("Xor"))
        {
            var op = Advance().Text;
            left = new VbBinaryExpression(op, left, ParseAnd(), left.Line);
        }

        return left;
    }

    private VbExpression ParseAnd()
    {
        var left = ParseNot();
        while (AtKeyword("And"))
        {
            Advance();
            left = new VbBinaryExpression("And", left, ParseNot(), left.Line);
        }

        return left;
    }

    private VbExpression ParseNot()
    {
        if (AtKeyword("Not"))
        {
            var start = Advance();
            return new VbUnaryExpression("Not", ParseNot(), start.Line);
        }

        return ParseComparison();
    }

    private VbExpression ParseComparison()
    {
        var left = ParseConcat();
        while (true)
        {
            string? op = null;
            if (AtSymbol("=") || AtSymbol("<>") || AtSymbol("<") || AtSymbol(">") || AtSymbol("<=") || AtSymbol(">="))
            {
                op = Advance().Text;
            }
            else if (AtKeyword("Is"))
            {
                op = Advance().Text;
            }
            else if (AtKeyword("Like"))
            {
                op = Advance().Text;
            }
            else
            {
                break;
            }

            left = new VbBinaryExpression(op, left, ParseConcat(), left.Line);
        }

        return left;
    }

    private VbExpression ParseConcat()
    {
        var left = ParseAdditive();
        while (AtSymbol("&"))
        {
            Advance();
            left = new VbBinaryExpression("&", left, ParseAdditive(), left.Line);
        }

        return left;
    }

    private VbExpression ParseAdditive()
    {
        var left = ParseMod();
        while (AtSymbol("+") || AtSymbol("-"))
        {
            var op = Advance().Text;
            left = new VbBinaryExpression(op, left, ParseMod(), left.Line);
        }

        return left;
    }

    private VbExpression ParseMod()
    {
        var left = ParseMultiplicative();
        while (AtKeyword("Mod"))
        {
            Advance();
            left = new VbBinaryExpression("Mod", left, ParseMultiplicative(), left.Line);
        }

        return left;
    }

    private VbExpression ParseMultiplicative()
    {
        var left = ParsePower();
        while (AtSymbol("*") || AtSymbol("/") || AtSymbol("\\"))
        {
            var op = Advance().Text;
            left = new VbBinaryExpression(op, left, ParsePower(), left.Line);
        }

        return left;
    }

    private VbExpression ParsePower()
    {
        var left = ParseUnary();
        if (AtSymbol("^"))
        {
            Advance();
            return new VbBinaryExpression("^", left, ParsePower(), left.Line);
        }

        return left;
    }

    private VbExpression ParseUnary()
    {
        if (AtSymbol("-"))
        {
            var start = Advance();
            return new VbUnaryExpression("-", ParseUnary(), start.Line);
        }

        if (AtKeyword("Not"))
        {
            var start = Advance();
            return new VbUnaryExpression("Not", ParseUnary(), start.Line);
        }

        return ParsePrimary();
    }

    private VbExpression ParsePrimary()
    {
        var start = Current;

        if (Current.Kind == VbTokenKind.Number)
        {
            return new VbLiteralExpression(Advance().Text, "Number", start.Line);
        }

        if (Current.Kind == VbTokenKind.String)
        {
            return new VbLiteralExpression(Advance().Text, "String", start.Line);
        }

        if (AtKeyword("True"))
        {
            Advance();
            return new VbLiteralExpression(true, "Boolean", start.Line);
        }

        if (AtKeyword("False"))
        {
            Advance();
            return new VbLiteralExpression(false, "Boolean", start.Line);
        }

        if (AtKeyword("Nothing"))
        {
            Advance();
            return new VbLiteralExpression(null, "Null", start.Line);
        }

        if (AtSymbol("@"))
        {
            Advance();
            var segments = new List<string>();
            var first = ExpectIdentifier("in an @ data path");
            if (first is not null)
            {
                segments.Add(first);
            }

            while (AtSymbol("."))
            {
                Advance();
                var segment = ExpectIdentifier("in an @ data path");
                if (segment is not null)
                {
                    segments.Add(segment);
                }
            }

            return new VbAtPathExpression("@" + string.Join(".", segments), segments, start.Line);
        }

        if (AtSymbol("("))
        {
            Advance();
            var inner = ParseExpression();
            ExpectSymbol(")", "after an expression in parentheses");
            return inner;
        }

        if (Current.Kind == VbTokenKind.Identifier || AtKeyword("Me"))
        {
            var name = Advance().Text;
            VbExpression expression;

            if (AtSymbol("("))
            {
                Advance();
                var args = ParseExpressionList(")");
                expression = new VbCallExpression(name, args, start.Line);
            }
            else
            {
                expression = new VbVariableExpression(name, start.Line);
            }

            while (AtSymbol("."))
            {
                Advance();
                var member = ExpectIdentifier("after '.'") ?? "Value";
                IReadOnlyList<VbExpression>? args = null;
                if (AtSymbol("("))
                {
                    Advance();
                    args = ParseExpressionList(")");
                }

                expression = new VbMemberExpression(expression, member, args, start.Line);
            }

            return expression;
        }

        _diagnostics.Add(new CodeDiagnostic(
            "PARSE_ERROR",
            $"Expected a value but found '{Current.Text}'.",
            start.Line));
        Advance();
        return new VbLiteralExpression(0, "Number", start.Line);
    }

    private List<VbExpression> ParseExpressionList(string closingSymbol)
    {
        var args = new List<VbExpression>();
        while (!AtEnd && !AtSymbol(closingSymbol))
        {
            args.Add(ParseExpression());
            if (!MatchSymbol(","))
            {
                break;
            }
        }

        ExpectSymbol(closingSymbol, "after the argument list");
        return args;
    }

    /// <summary>Arguments for a call written without parentheses: MsgBox "Saved", or f x, y.</summary>
    private List<VbExpression> ParseArgumentList(bool bare)
    {
        if (!bare)
        {
            return ParseExpressionList(")");
        }

        var args = new List<VbExpression>();
        if (AtSeparator || AtEnd)
        {
            return args;
        }

        while (true)
        {
            args.Add(ParseExpression());
            if (!MatchSymbol(","))
            {
                break;
            }
        }

        return args;
    }

    /// <summary>A call, or a bare variable, as a statement-level expression.</summary>
    private VbExpression ParseCallOrVariable() => ParseExpression();
}
