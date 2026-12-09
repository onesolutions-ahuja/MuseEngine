using Platform.CodeEngine;

namespace Platform.Tests;

/// <summary>
/// The VB6-style code compiler: lexer, parser, binder, type checker and
/// emitters. Every test pins the C# a developer would write by hand —
/// no helper library, each built-in translated inline.
/// </summary>
public sealed class VbCompilerTests
{
    [Fact]
    public void Sub_With_Dim_If_And_For_Compiles_To_HandWritten_CSharp()
    {
        var result = new VbCodeCompiler().Compile(
            "Sub SaveButton_Click()\n" +
            "    Dim count As Integer\n" +
            "    Dim total As Double\n" +
            "    total = 0\n" +
            "    For count = 1 To 3\n" +
            "        total = total + count\n" +
            "    Next\n" +
            "    If total > 5 Then\n" +
            "        MsgBox \"Big\"\n" +
            "    End If\n" +
            "End Sub\n");

        Assert.True(result.Success);
        Assert.Empty(result.Diagnostics);
        Assert.NotNull(result.GeneratedCSharp);
        Assert.Contains("public void SaveButton_Click()", result.GeneratedCSharp);
        Assert.Contains("int count = 0;", result.GeneratedCSharp);
        Assert.Contains("double total = 0;", result.GeneratedCSharp);
        Assert.Contains("for (int count = 1; count <= 3; count++)", result.GeneratedCSharp);
        Assert.Contains("if (total > 5)", result.GeneratedCSharp);
        Assert.Contains("ShowMessage(\"Big\");", result.GeneratedCSharp);
    }

    [Fact]
    public void Bare_Snippet_Wraps_In_An_Execute_Method()
    {
        var result = new VbCodeCompiler().Compile("MsgBox \"Saved\"");

        Assert.True(result.Success);
        Assert.Contains("public void Execute()", result.GeneratedCSharp);
        Assert.Contains("ShowMessage(\"Saved\");", result.GeneratedCSharp);
    }

    [Fact]
    public void Today_And_Format_Become_DateTime_Today_And_ToString()
    {
        var result = new VbCodeCompiler().Compile(
            "Sub ShowDate()\n" +
            "    Dim label As String\n" +
            "    label = Format(Today(), \"dd/MM/yyyy\")\n" +
            "End Sub\n");

        Assert.True(result.Success);
        Assert.Contains(
            "DateTime.Today.ToString(\"dd/MM/yyyy\", CultureInfo.InvariantCulture)",
            result.GeneratedCSharp);
    }

    [Fact]
    public void String_Builtins_Become_HandWritten_CSharp()
    {
        var result = new VbCodeCompiler().Compile(
            "Sub Work()\n" +
            "    Dim name As String\n" +
            "    Dim size As Integer\n" +
            "    Dim part As String\n" +
            "    Dim found As Integer\n" +
            "    name = \"Hello\"\n" +
            "    size = Len(name)\n" +
            "    part = Mid(name, 2, 3)\n" +
            "    found = InStr(name, \"l\")\n" +
            "    name = UCase(name)\n" +
            "End Sub\n");

        Assert.True(result.Success);
        Assert.Contains("(name ?? \"\").Length", result.GeneratedCSharp);
        Assert.Contains("name.Substring(2 - 1, 3)", result.GeneratedCSharp);
        Assert.Contains("name.IndexOf(\"l\", StringComparison.OrdinalIgnoreCase) + 1", result.GeneratedCSharp);
        Assert.Contains("name.ToUpperInvariant()", result.GeneratedCSharp);
    }

    [Fact]
    public void Conversion_Builtins_Become_Convert_Calls()
    {
        var result = new VbCodeCompiler().Compile(
            "Sub Work()\n" +
            "    Dim age As Integer\n" +
            "    Dim price As Double\n" +
            "    age = CInt(\"42\")\n" +
            "    price = CDbl(\"9.99\")\n" +
            "End Sub\n");

        Assert.True(result.Success);
        Assert.Contains("Convert.ToInt32(\"42\")", result.GeneratedCSharp);
        Assert.Contains("Convert.ToDouble(\"9.99\")", result.GeneratedCSharp);
    }

    [Fact]
    public void Function_Returns_With_A_Return_Statement()
    {
        var result = new VbCodeCompiler().Compile(
            "Function Total(price As Double, qty As Integer) As Double\n" +
            "    Total = price * qty\n" +
            "End Function\n");

        Assert.True(result.Success);
        Assert.Contains("public double Total(double price, int qty)", result.GeneratedCSharp);
        Assert.Contains("return price * qty;", result.GeneratedCSharp);
    }

    [Fact]
    public void At_Path_Becomes_A_Data_Lookup()
    {
        var result = new VbCodeCompiler().Compile(
            "Sub ShowTotal()\n" +
            "    Dim total As Double\n" +
            "    total = @sale.total\n" +
            "End Sub\n");

        Assert.True(result.Success);
        Assert.Contains("Data[\"@sale.total\"]", result.GeneratedCSharp);
    }

    [Fact]
    public void NavigateTo_Is_A_Known_App_Call()
    {
        var result = new VbCodeCompiler().Compile(
            "Sub MenuHome_Click()\n" +
            "    NavigateTo \"Home\"\n" +
            "End Sub\n");

        Assert.True(result.Success);
        Assert.Contains("NavigateTo(\"Home\");", result.GeneratedCSharp);
    }

    [Fact]
    public void Select_Case_With_Range_And_Comparison_Labels()
    {
        var result = new VbCodeCompiler().Compile(
            "Sub Grade()\n" +
            "    Dim grade As String\n" +
            "    Dim score As Integer\n" +
            "    score = 85\n" +
            "    Select Case score\n" +
            "        Case 1 To 50\n" +
            "            grade = \"Low\"\n" +
            "        Case Is > 80\n" +
            "            grade = \"High\"\n" +
            "        Case Else\n" +
            "            grade = \"Mid\"\n" +
            "    End Select\n" +
            "End Sub\n");

        Assert.True(result.Success);
        Assert.Contains("switch (score)", result.GeneratedCSharp);
        Assert.Contains("case >= 1 and <= 50:", result.GeneratedCSharp);
        Assert.Contains("case > 80:", result.GeneratedCSharp);
        Assert.Contains("default:", result.GeneratedCSharp);
    }

    [Fact]
    public void Do_While_And_While_Loops_Compile()
    {
        var result = new VbCodeCompiler().Compile(
            "Sub CountUp()\n" +
            "    Dim i As Integer\n" +
            "    i = 0\n" +
            "    Do While i < 3\n" +
            "        i = i + 1\n" +
            "    Loop\n" +
            "    While i < 5\n" +
            "        i = i + 1\n" +
            "    Wend\n" +
            "End Sub\n");

        Assert.True(result.Success);
        Assert.Contains("while (i < 3)", result.GeneratedCSharp);
        Assert.Contains("while (i < 5)", result.GeneratedCSharp);
    }

    [Fact]
    public void Shell_Is_Forbidden()
    {
        var result = new VbCodeCompiler().Compile("Sub Bad()\n    Shell(\"notepad.exe\")\nEnd Sub\n");

        Assert.False(result.Success);
        Assert.Null(result.GeneratedCSharp);
        Assert.Contains(result.Diagnostics, d => d.Code == "FORBIDDEN");
    }

    [Fact]
    public void Declare_CreateObject_And_GoTo_Are_Forbidden()
    {
        Assert.Contains(new VbCodeCompiler().Compile("Declare Sub Foo Lib \"x\" ()").Diagnostics, d => d.Code == "FORBIDDEN");
        Assert.Contains(new VbCodeCompiler().Compile("Sub Bad()\n    Dim x As Object\n    x = CreateObject(\"Scripting.FileSystemObject\")\nEnd Sub\n").Diagnostics, d => d.Code == "FORBIDDEN");
        Assert.Contains(new VbCodeCompiler().Compile("Sub Bad()\n    GoTo Done\nDone:\nEnd Sub\n").Diagnostics, d => d.Code == "FORBIDDEN");
    }

    [Fact]
    public void File_IO_And_Raw_SQL_Are_Forbidden()
    {
        var fileResult = new VbCodeCompiler().Compile("Sub Bad()\n    Open \"data.txt\" For Input As #1\nEnd Sub\n");
        Assert.False(fileResult.Success);
        Assert.Contains(fileResult.Diagnostics, d => d.Code == "FORBIDDEN");

        var sqlResult = new VbCodeCompiler().Compile("SELECT * FROM sale");
        Assert.False(sqlResult.Success);
        Assert.Contains(sqlResult.Diagnostics, d => d.Code == "FORBIDDEN_RAW_SQL");
    }

    [Fact]
    public void Undeclared_Variable_Is_An_Error()
    {
        var result = new VbCodeCompiler().Compile("Sub Bad()\n    count = count + 1\nEnd Sub\n");

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "UNDECLARED_VARIABLE");
    }

    [Fact]
    public void Type_Mismatch_Is_An_Error()
    {
        var result = new VbCodeCompiler().Compile(
            "Sub Bad()\n" +
            "    Dim age As Integer\n" +
            "    age = \"old\"\n" +
            "End Sub\n");

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "TYPE_MISMATCH");
    }

    [Fact]
    public void Unknown_Function_Is_An_Error()
    {
        var result = new VbCodeCompiler().Compile("Sub Bad()\n    DoSomethingDangerous()\nEnd Sub\n");

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "UNKNOWN_FUNCTION");
    }

    [Fact]
    public void Wrong_Argument_Count_Is_An_Error()
    {
        var none = new VbCodeCompiler().Compile("Sub Bad()\n    Dim n As Integer\n    n = Len()\nEnd Sub\n");
        Assert.Contains(none.Diagnostics, d => d.Code == "WRONG_ARGUMENT_COUNT");

        var two = new VbCodeCompiler().Compile("Sub Bad()\n    Dim n As Integer\n    n = Len(\"a\", \"b\")\nEnd Sub\n");
        Assert.Contains(two.Diagnostics, d => d.Code == "WRONG_ARGUMENT_COUNT");
    }

    [Fact]
    public void Malformed_At_Path_Is_An_Error()
    {
        var result = new VbCodeCompiler().Compile(
            "Sub Bad()\n" +
            "    Dim total As Double\n" +
            "    total = @sale..total\n" +
            "End Sub\n");

        Assert.False(result.Success);
    }

    [Fact]
    public void CompileEventHandler_Emits_One_Method_Only()
    {
        var result = new VbCodeCompiler().CompileEventHandler("MsgBox \"Saved\"", "OnClick");

        Assert.True(result.Success);
        Assert.Contains("public void OnClick()", result.GeneratedCSharp);
        Assert.Contains("ShowMessage(\"Saved\");", result.GeneratedCSharp);
        Assert.DoesNotContain("class UserCode", result.GeneratedCSharp);
    }

    [Fact]
    public void CompileEventHandler_Refuses_Two_Procedures()
    {
        var result = new VbCodeCompiler().CompileEventHandler(
            "Sub One()\nEnd Sub\nSub Two()\nEnd Sub\n",
            "OnClick");

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "TOO_MANY_PROCEDURES");
    }

    [Fact]
    public void CompileEventHandler_With_Known_Variables_Accepts_Declared_Page_Variable()
    {
        // VB6 (General)/(Declarations): Dim Total As Integer on the page,
        // then a page OnLoad that uses Total without a Dim of its own.
        // Without the known-variables scope this fails as undeclared.
        var known = new Dictionary<string, string> { ["Total"] = "Integer" };
        var result = new VbCodeCompiler().CompileEventHandler("Total = Total + 1", "OnLoad", known);

        Assert.True(result.Success);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void CompileEventHandler_Without_Known_Variables_Still_Rejects_Undeclared_Variable()
    {
        var result = new VbCodeCompiler().CompileEventHandler("Total = Total + 1", "OnLoad");

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Total"));
    }

    [Fact]
    public void Empty_Code_Throws()
    {
        Assert.Throws<ArgumentException>(() => new VbCodeCompiler().Compile("  "));
    }
}
