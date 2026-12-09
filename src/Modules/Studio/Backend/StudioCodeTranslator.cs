using Platform.CodeEngine;
using Platform.Modules.Studio.Converter.CSharp;

namespace Platform.Modules.Studio;

/// <summary>
/// The event-code translator for the C# converter, wired to the real
/// VB6-style code compiler. This is the delegate
/// <see cref="CSharpConverter.TranslateEventCode"/> from the Module 3
/// merge notes: one event's VB6-style code becomes one C# method, or an
/// error message when the code cannot be compiled. The same compiler
/// backs POST /api/studio/compile, so the editor, the converter and
/// Publish all judge code the same way.
/// </summary>
public static class StudioCodeTranslator
{
    public static CSharpConverter.TranslateEventCode Translate { get; } = (vbCode, methodName) =>
    {
        var result = new VbCodeCompiler().CompileEventHandler(vbCode, methodName);
        return (result.GeneratedCSharp,
            result.Success ? null : result.Diagnostics.FirstOrDefault()?.Message);
    };
}
