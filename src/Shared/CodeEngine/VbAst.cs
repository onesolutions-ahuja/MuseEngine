namespace Platform.CodeEngine;

// ---------------------------------------------------------------------------
// VB6-style abstract syntax tree. Internal: only the compiler's public
// surface (VbCodeCompiler, BuiltinMappings, CompilationResult,
// CodeDiagnostic) is visible outside this project.
// ---------------------------------------------------------------------------

/// <summary>Base of every AST node. Line is the 1-based source line.</summary>
internal abstract record VbNode(int Line);

/// <summary>A whole VB6-style file: procedures plus, optionally, bare
/// top-level statements (an event handler written as a snippet, with no
/// Sub wrapper — the compiler wraps it in a method).</summary>
internal sealed record VbProgram(
    IReadOnlyList<VbProcedure> Procedures,
    IReadOnlyList<VbStatement> TopLevelStatements,
    int Line) : VbNode(Line);

internal sealed record VbParameter(string Name, string VbType, int Line) : VbNode(Line);

internal sealed record VbProcedure(
    bool IsFunction,
    string Name,
    IReadOnlyList<VbParameter> Parameters,
    string? ReturnVbType,
    IReadOnlyList<VbStatement> Body,
    int Line) : VbNode(Line);

internal abstract record VbStatement(int Line) : VbNode(Line);

internal sealed record VbDimStatement(string Name, string VbType, int Line) : VbStatement(Line);

internal sealed record VbConstStatement(string Name, VbExpression Value, int Line) : VbStatement(Line);

internal sealed record VbAssignStatement(VbExpression Target, VbExpression Value, int Line) : VbStatement(Line);

internal sealed record VbCallStatement(VbExpression Call, int Line) : VbStatement(Line);

internal sealed record VbIfStatement(
    VbExpression Condition,
    IReadOnlyList<VbStatement> ThenBody,
    IReadOnlyList<VbElseIfBranch> ElseIfs,
    IReadOnlyList<VbStatement>? ElseBody,
    int Line) : VbStatement(Line);

internal sealed record VbElseIfBranch(VbExpression Condition, IReadOnlyList<VbStatement> Body, int Line)
    : VbNode(Line);

internal sealed record VbForStatement(
    string Variable,
    VbExpression From,
    VbExpression To,
    VbExpression? Step,
    IReadOnlyList<VbStatement> Body,
    int Line) : VbStatement(Line);

internal sealed record VbWhileStatement(VbExpression Condition, IReadOnlyList<VbStatement> Body, int Line)
    : VbStatement(Line);

internal sealed record VbDoStatement(
    VbExpression Condition,
    bool IsUntil,
    bool ConditionAtLoop,
    IReadOnlyList<VbStatement> Body,
    int Line) : VbStatement(Line);

internal sealed record VbSelectStatement(
    VbExpression Value,
    IReadOnlyList<VbCaseBranch> Cases,
    IReadOnlyList<VbStatement>? ElseBody,
    int Line) : VbStatement(Line);

internal sealed record VbCaseBranch(IReadOnlyList<VbExpression> Labels, IReadOnlyList<VbStatement> Body, int Line)
    : VbNode(Line);

/// <summary>Exit Sub, Exit Function, Exit For or Exit Do.</summary>
internal sealed record VbExitStatement(string Kind, int Line) : VbStatement(Line);

internal abstract record VbExpression(int Line) : VbNode(Line);

/// <summary>A literal. LiteralKind is String, Number, Boolean or Null.
/// Value is the parsed value (string, long/double text kept as string for
/// numbers is avoided: numbers keep their raw text in Value).</summary>
internal sealed record VbLiteralExpression(object? Value, string LiteralKind, int Line) : VbExpression(Line);

internal sealed record VbVariableExpression(string Name, int Line) : VbExpression(Line);

/// <summary>An @ data path, for example @sale.item.categoryname.</summary>
internal sealed record VbAtPathExpression(string Raw, IReadOnlyList<string> Segments, int Line)
    : VbExpression(Line);

internal sealed record VbCallExpression(string Name, IReadOnlyList<VbExpression> Arguments, int Line)
    : VbExpression(Line);

internal sealed record VbMemberExpression(
    VbExpression Target,
    string Member,
    IReadOnlyList<VbExpression>? Arguments,
    int Line) : VbExpression(Line);

internal sealed record VbBinaryExpression(string Operator, VbExpression Left, VbExpression Right, int Line)
    : VbExpression(Line);

internal sealed record VbUnaryExpression(string Operator, VbExpression Operand, int Line)
    : VbExpression(Line);

/// <summary>A Select Case range label: Case 1 To 5.</summary>
internal sealed record VbRangeExpression(VbExpression From, VbExpression To, int Line) : VbExpression(Line);

/// <summary>A Select Case comparison label: Case Is &gt; 5.</summary>
internal sealed record VbIsPatternExpression(string Operator, VbExpression Value, int Line) : VbExpression(Line);
