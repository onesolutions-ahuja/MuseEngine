using Platform.CodeEngine;

namespace Platform.Tests;

/// <summary>
/// The built-in mapping table is the rule "no shortcut helper library":
/// each VB6 built-in must map to the C# a developer would write by hand.
/// These tests pin the mapping down so a later change cannot silently
/// turn it into a wrapper library.
/// </summary>
public sealed class BuiltinMappingTests
{
    [Fact]
    public void Today_Maps_To_DateTime_Today()
    {
        Assert.Equal("DateTime.Today", BuiltinMappings.MapBuiltin("Today"));
    }

    [Fact]
    public void Now_Maps_To_DateTime_Now()
    {
        Assert.Equal("DateTime.Now", BuiltinMappings.MapBuiltin("Now"));
    }

    [Fact]
    public void CInt_Maps_To_Convert_ToInt32()
    {
        Assert.Equal("Convert.ToInt32(<value>)", BuiltinMappings.MapBuiltin("CInt"));
    }

    [Fact]
    public void Len_Maps_To_Length()
    {
        Assert.Equal(".Length", BuiltinMappings.MapBuiltin("Len"));
    }

    [Fact]
    public void Unknown_Builtin_Maps_To_Nothing()
    {
        Assert.Null(BuiltinMappings.MapBuiltin("DoSomethingDangerous"));
    }

    [Fact]
    public void Compiler_Compiles_A_Simple_Sub()
    {
        // The compiler is built now (Module 3): a simple Sub compiles
        // to hand-written-style C# instead of reporting NOT_BUILT.
        var result = new VbCodeCompiler().Compile("Sub SaveButton_Click()\nEnd Sub");

        Assert.True(result.Success);
        Assert.NotNull(result.GeneratedCSharp);
        Assert.Empty(result.Diagnostics);
    }
}
