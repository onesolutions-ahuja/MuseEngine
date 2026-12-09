namespace Platform.CodeEngine;

internal enum VbTokenKind
{
    Identifier,
    Keyword,
    Number,
    String,
    Symbol,
    NewLine,
    EndOfFile,
}

internal sealed record VbToken(VbTokenKind Kind, string Text, int Line);

/// <summary>
/// Lexer for VB6-style code. Turns source text into tokens, one NewLine
/// token per line break (newlines separate statements in VB). A trailing
/// underscore continues a logical line, and ' starts a comment.
/// Unknown characters are reported, not silently dropped.
/// </summary>
internal sealed class VbLexer
{
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Sub", "End", "Function", "Dim", "As", "If", "Then", "ElseIf", "Else",
        "For", "To", "Step", "Next", "While", "Wend", "Do", "Loop", "Until",
        "Select", "Case", "Exit", "Call", "Set", "Let", "Const", "Public",
        "Private", "True", "False", "Nothing", "And", "Or", "Not", "Mod",
        "Is", "Like", "New", "On", "Error", "Resume", "Me", "ByVal", "ByRef",
        "With", "Xor", "Integer", "String", "Long", "Double", "Boolean",
        "Date", "Variant", "Object", "Decimal", "Single", "Byte", "Currency",
    };

    private readonly string _source;
    private readonly List<CodeDiagnostic> _diagnostics = new();
    private int _pos;
    private int _line = 1;

    public VbLexer(string source)
    {
        _source = source;
    }

    public IReadOnlyList<CodeDiagnostic> Diagnostics => _diagnostics;

    public IReadOnlyList<VbToken> Tokenize()
    {
        var tokens = new List<VbToken>();

        while (_pos < _source.Length)
        {
            var c = _source[_pos];

            if (c == ' ' || c == '\t' || c == '\r')
            {
                _pos++;
                continue;
            }

            if (c == '\n')
            {
                tokens.Add(new VbToken(VbTokenKind.NewLine, "\n", _line));
                _pos++;
                _line++;
                continue;
            }

            // Comment: ' to end of line.
            if (c == '\'')
            {
                while (_pos < _source.Length && _source[_pos] != '\n')
                {
                    _pos++;
                }

                continue;
            }

            // Line continuation: underscore as the last thing on a line.
            if (c == '_')
            {
                var look = _pos + 1;
                while (look < _source.Length && (_source[look] == ' ' || _source[look] == '\t' || _source[look] == '\r'))
                {
                    look++;
                }

                if (look < _source.Length && _source[look] == '\n')
                {
                    _pos = look;
                    continue;
                }
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = _pos;
                while (_pos < _source.Length && (char.IsLetterOrDigit(_source[_pos]) || _source[_pos] == '_'))
                {
                    _pos++;
                }

                var text = _source[start.._pos];
                var kind = Keywords.Contains(text) ? VbTokenKind.Keyword : VbTokenKind.Identifier;
                tokens.Add(new VbToken(kind, text, _line));
                continue;
            }

            if (char.IsDigit(c))
            {
                var start = _pos;
                while (_pos < _source.Length && char.IsDigit(_source[_pos]))
                {
                    _pos++;
                }

                if (_pos < _source.Length && _source[_pos] == '.' &&
                    _pos + 1 < _source.Length && char.IsDigit(_source[_pos + 1]))
                {
                    _pos++;
                    while (_pos < _source.Length && char.IsDigit(_source[_pos]))
                    {
                        _pos++;
                    }
                }

                tokens.Add(new VbToken(VbTokenKind.Number, _source[start.._pos], _line));
                continue;
            }

            if (c == '"')
            {
                var startLine = _line;
                _pos++;
                var value = new System.Text.StringBuilder();
                var closed = false;
                while (_pos < _source.Length)
                {
                    var ch = _source[_pos];
                    if (ch == '"')
                    {
                        if (_pos + 1 < _source.Length && _source[_pos + 1] == '"')
                        {
                            value.Append('"');
                            _pos += 2;
                            continue;
                        }

                        _pos++;
                        closed = true;
                        break;
                    }

                    if (ch == '\n')
                    {
                        break;
                    }

                    value.Append(ch);
                    _pos++;
                }

                if (!closed)
                {
                    _diagnostics.Add(new CodeDiagnostic(
                        "LEX_UNTERMINATED_STRING",
                        "A string literal is missing its closing quote.",
                        startLine));
                }

                tokens.Add(new VbToken(VbTokenKind.String, value.ToString(), startLine));
                continue;
            }

            if (c == '@')
            {
                tokens.Add(new VbToken(VbTokenKind.Symbol, "@", _line));
                _pos++;
                continue;
            }

            // Two-character symbols first.
            if (_pos + 1 < _source.Length)
            {
                var two = _source.Substring(_pos, 2);
                if (two is "<=" or ">=" or "<>")
                {
                    tokens.Add(new VbToken(VbTokenKind.Symbol, two, _line));
                    _pos += 2;
                    continue;
                }
            }

            if ("(),.=<>+-*/\\&^:;#".Contains(c))
            {
                tokens.Add(new VbToken(VbTokenKind.Symbol, c.ToString(), _line));
                _pos++;
                continue;
            }

            _diagnostics.Add(new CodeDiagnostic(
                "LEX_UNKNOWN_CHARACTER",
                $"Character '{c}' is not valid in VB6-style code.",
                _line));
            _pos++;
        }

        tokens.Add(new VbToken(VbTokenKind.EndOfFile, string.Empty, _line));
        return tokens;
    }
}
