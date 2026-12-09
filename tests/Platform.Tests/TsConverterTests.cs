using Platform.Modules.Studio.Converter.TypeScript;

namespace Platform.Tests;

/// <summary>
/// The TypeScript converter: VB6-style UI code and events become
/// hand-written-looking TypeScript for the published React app.
/// NOTE: this file cannot compile until the merge adds one line to
/// Platform.Tests.csproj (see MERGE-NOTES.md):
///   &lt;ProjectReference Include="..\..\src\Modules\Studio\Platform.Modules.Studio.csproj" /&gt;
/// </summary>
public sealed class TsConverterTests
{
    private static TsComponentInput Button(
        string name,
        IReadOnlyDictionary<string, string>? props = null,
        IReadOnlyDictionary<string, string>? bindings = null,
        IReadOnlyDictionary<string, string>? events = null) =>
        new("button", name,
            props ?? new Dictionary<string, string>(),
            bindings ?? new Dictionary<string, string>(),
            events ?? new Dictionary<string, string>());

    [Fact]
    public void OnClick_MsgBox_Becomes_ShowMessage_Handler()
    {
        var result = new TypeScriptConverter().ConvertComponent(Button(
            "Pay button",
            events: new Dictionary<string, string>
            {
                ["OnClick"] = "MsgBox \"Payment saved\"",
            }));

        Assert.True(result.Success);
        Assert.Contains("export async function handlePayButtonClick(): Promise<void>", result.TypeScript);
        Assert.Contains("showMessage(\"Payment saved\");", result.TypeScript);
        Assert.DoesNotContain("MsgBox", result.TypeScript);
    }

    [Fact]
    public void OnLoad_Emits_OnLoad_Handler()
    {
        var result = new TypeScriptConverter().ConvertComponent(Button(
            "Home",
            events: new Dictionary<string, string>
            {
                ["OnLoad"] = "Dim today As Date\ntoday = Today()",
            }));

        Assert.True(result.Success);
        Assert.Contains("export async function handleHomeLoad(): Promise<void>", result.TypeScript);
        Assert.Contains("let today: Date = new Date();", result.TypeScript);
        Assert.Contains("today = new Date();", result.TypeScript);
        Assert.DoesNotContain("Dim ", result.TypeScript);
    }

    [Fact]
    public void Navigation_Click_Emits_NavigateTo_TargetPage()
    {
        var result = new TypeScriptConverter().ConvertComponent(Button(
            "Checkout",
            props: new Dictionary<string, string> { ["targetPage"] = "Checkout" }));

        Assert.True(result.Success);
        Assert.Contains("export async function handleCheckoutClick(): Promise<void>", result.TypeScript);
        Assert.Contains("navigateTo('Checkout');", result.TypeScript);
    }

    [Fact]
    public void Navigation_Runs_After_User_Code()
    {
        var result = new TypeScriptConverter().ConvertComponent(Button(
            "Pay",
            props: new Dictionary<string, string> { ["targetPage"] = "Checkout" },
            events: new Dictionary<string, string>
            {
                ["OnClick"] = "MsgBox \"Going to checkout\"",
            }));

        Assert.True(result.Success);
        var messageAt = result.TypeScript.IndexOf("showMessage", StringComparison.Ordinal);
        var navigateAt = result.TypeScript.IndexOf("navigateTo('Checkout')", StringComparison.Ordinal);
        Assert.True(messageAt >= 0 && navigateAt > messageAt);
    }

    [Fact]
    public void List_Binding_Emits_Data_Resolver_Loader()
    {
        var result = new TypeScriptConverter().ConvertComponent(new TsComponentInput(
            "list", "Product list",
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["items"] = "@sale.items" },
            new Dictionary<string, string>()));

        Assert.True(result.Success);
        Assert.Contains("async function loadProductListItems(): Promise<unknown[]>", result.TypeScript);
        Assert.Contains("await resolveData('@sale.items')", result.TypeScript);
        Assert.Contains("return Array.isArray(rows) ? rows : [];", result.TypeScript);
    }

    [Fact]
    public void Text_Binding_Emits_Data_Loader()
    {
        var result = new TypeScriptConverter().ConvertComponent(Button(
            "Category label",
            bindings: new Dictionary<string, string> { ["text"] = "@sale.item.categoryname" }));

        Assert.True(result.Success);
        Assert.Contains("async function loadCategoryLabelData()", result.TypeScript);
        Assert.Contains("text: await resolveData('@sale.item.categoryname')", result.TypeScript);
    }

    [Fact]
    public void At_Path_In_Code_Becomes_ResolveData()
    {
        var result = new TypeScriptConverter().ConvertComponent(Button(
            "Total",
            events: new Dictionary<string, string>
            {
                ["OnClick"] = "Dim total As Integer\ntotal = @sale.total",
            }));

        Assert.True(result.Success);
        Assert.Contains("total = await resolveData('@sale.total');", result.TypeScript);
    }

    [Fact]
    public void If_And_Builtins_Translate_To_TypeScript()
    {
        var result = new TypeScriptConverter().ConvertComponent(Button(
            "Save",
            events: new Dictionary<string, string>
            {
                ["OnClick"] =
                    "If Len(name) > 0 Then\n" +
                    "  MsgBox Format(Today(), \"dd/MM/yyyy\")\n" +
                    "Else\n" +
                    "  MsgBox \"No name\"\n" +
                    "End If",
            }));

        Assert.True(result.Success);
        Assert.Contains("if (name.length > 0) {", result.TypeScript);
        Assert.Contains("showMessage(new Date().toLocaleDateString('en-GB'));", result.TypeScript);
        Assert.Contains("} else {", result.TypeScript);
        Assert.Contains("showMessage(\"No name\");", result.TypeScript);
    }

    [Fact]
    public void Emitted_Code_Has_No_VB6_Only_Constructs()
    {
        var result = new TypeScriptConverter().ConvertComponent(Button(
            "Save",
            events: new Dictionary<string, string>
            {
                ["OnClick"] =
                    "Sub SaveButton_Click()\n" +
                    "Dim count As Integer\n" +
                    "count = CInt(\"3\")\n" +
                    "If count > 0 And count < 10 Then\n" +
                    "  MsgBox \"Count is \" & count\n" +
                    "End If\n" +
                    "End Sub",
            }));

        Assert.True(result.Success);
        foreach (var vbOnly in new[] { "Dim ", "End If", "End Sub", "Sub ", "MsgBox", "CInt", "Then", " & " })
        {
            Assert.DoesNotContain(vbOnly, result.TypeScript);
        }

        Assert.Contains("let count: number = Number(\"3\");", result.TypeScript);
        Assert.Contains("if (count > 0 && count < 10) {", result.TypeScript);
        Assert.Contains("showMessage(\"Count is \" + count);", result.TypeScript);
    }

    [Fact]
    public void Forbidden_Construct_Stops_Conversion_With_Diagnostic()
    {
        var result = new TypeScriptConverter().ConvertComponent(Button(
            "Bad button",
            events: new Dictionary<string, string>
            {
                ["OnClick"] = "GoTo Done\nDone:\nMsgBox \"Hi\"",
            }));

        Assert.False(result.Success);
        Assert.Empty(result.TypeScript);
        Assert.Contains(result.Diagnostics, d => d.Code == "TS_FORBIDDEN" && d.Event == "OnClick");
    }

    [Fact]
    public void Bad_Binding_Is_A_Diagnostic_Not_Silent_Empty_Value()
    {
        var result = new TypeScriptConverter().ConvertComponent(Button(
            "Label",
            bindings: new Dictionary<string, string> { ["text"] = "sale.item" }));

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "TS_BAD_BINDING");
    }

    [Fact]
    public void Component_With_No_Events_Emits_Nothing()
    {
        var result = new TypeScriptConverter().ConvertComponent(Button("Plain label"));

        Assert.True(result.Success);
        Assert.Equal(string.Empty, result.TypeScript);
    }
}
