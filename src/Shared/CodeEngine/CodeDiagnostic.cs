namespace Platform.CodeEngine;

/// <summary>
/// A single diagnostic from the code compiler: what is wrong, and where.
/// Diagnostics go back to App Studio as red marks while typing. Save
/// keeps them; Publish refuses them (see the plan).
/// </summary>
public sealed record CodeDiagnostic(string Code, string Message, int Line);

/// <summary>
/// Result of compiling one VB6-style code file. Phase 7 builds the real
/// compiler (lexer, parser, binder, type checker, emitters). Until then
/// Compile reports that the compiler is not built yet, instead of
/// pretending the code is fine.
/// </summary>
public sealed record CompilationResult(
    bool Success,
    IReadOnlyList<CodeDiagnostic> Diagnostics,
    string? GeneratedCSharp);
