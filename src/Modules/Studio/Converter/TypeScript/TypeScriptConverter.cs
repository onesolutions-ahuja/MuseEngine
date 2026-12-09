using System.Text;

namespace Platform.Modules.Studio.Converter.TypeScript;

/// <summary>
/// VB6-style UI code and events to TypeScript, for the published React
/// app. Pure: no I/O, no database, no HTTP — it only turns the design
/// the user made in App Studio into readable TypeScript.
///
/// The user writes C# / VB6-style code only. This converter does the
/// translation in the background at publish time, and the output is
/// meant to look hand-written: real handler names
/// (<c>handlePayButtonClick</c>), real React prop names
/// (<c>onClick</c>, <c>onLoad</c>), no generated-looking prefixes.
///
/// Three runtime helpers are expected in the published app (see
/// MERGE-NOTES.md for their exact shape — this converter does not
/// invent any others):
/// <list type="bullet">
/// <item><c>resolveData('@path')</c> — the data resolver, for @ bindings and lists.</item>
/// <item><c>navigateTo('PageName')</c> — go to another page of the app.</item>
/// <item><c>showMessage('...')</c> — show a message, the browser form of MsgBox.</item>
/// </list>
/// </summary>
public sealed class TypeScriptConverter
{
    /// <summary>Design-model event name -&gt; the React prop the published app uses.</summary>
    public static readonly IReadOnlyDictionary<string, string> EventToReactProp =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OnClick"] = "onClick",
            ["OnLoad"] = "onLoad",
            ["OnChange"] = "onChange",
            ["OnSubmit"] = "onSubmit",
            ["OnFocus"] = "onFocus",
            ["OnBlur"] = "onBlur",
            // Page events (VB6 form style): a page also runs code when
            // it is shown (OnActivate) and when it is left (OnUnload).
            ["OnActivate"] = "onActivate",
            ["OnUnload"] = "onUnload",
        };

    /// <summary>Converts one component's events, navigation and bindings to TypeScript.</summary>
    public TsConversionResult ConvertComponent(TsComponentInput component)
    {
        ArgumentNullException.ThrowIfNull(component);

        var diagnostics = new List<TsDiagnostic>();
        var code = new StringBuilder();
        var handlerName = HandlerBaseName(component.Name);

        // A list or table loads its rows through the data resolver.
        // The published list shows "No data" when the array comes back empty.
        if (component.IsList && component.ItemsBinding is { } itemsPath)
        {
            if (!IsBinding(itemsPath))
            {
                diagnostics.Add(new TsDiagnostic(
                    "TS_BAD_BINDING",
                    $"List '{component.Name}' has items binding '{itemsPath}', which is not an @ path. Example: @sale.items.",
                    Event: null));
            }
            else
            {
                code.AppendLine($"async function load{handlerName}Items(): Promise<unknown[]> {{");
                code.AppendLine($"  const rows = await resolveData('{itemsPath}');");
                code.AppendLine("  return Array.isArray(rows) ? rows : [];");
                code.AppendLine("}");
                code.AppendLine();
            }
        }

        // Any other @ binding becomes one loader that resolves each value
        // by name, so the published page reads them the same way.
        var otherBindings = component.Bindings
            .Where(b => !(component.IsList && b.Key == "items"))
            .ToList();
        if (otherBindings.Count > 0)
        {
            var bad = otherBindings.FirstOrDefault(b => !IsBinding(b.Value));
            if (bad.Key is not null)
            {
                diagnostics.Add(new TsDiagnostic(
                    "TS_BAD_BINDING",
                    $"Component '{component.Name}' has binding '{bad.Value}' for '{bad.Key}', which is not an @ path. Example: @sale.item.categoryname.",
                    Event: null));
            }
            else
            {
                code.AppendLine($"async function load{handlerName}Data(): Promise<{{ {string.Join("; ", otherBindings.Select(b => $"{b.Key}: unknown"))} }}> {{");
                code.AppendLine("  return {");
                foreach (var binding in otherBindings)
                {
                    code.AppendLine($"    {binding.Key}: await resolveData('{binding.Value}'),");
                }

                code.AppendLine("  };");
                code.AppendLine("}");
                code.AppendLine();
            }
        }

        // Events, in the order the design model lists them.
        var eventOrder = new[] { "OnClick", "OnLoad", "OnChange", "OnSubmit", "OnFocus", "OnBlur", "OnActivate", "OnUnload" };
        foreach (var eventName in eventOrder)
        {
            if (!component.Events.TryGetValue(eventName, out var vbCode))
            {
                continue;
            }

            var forbidden = VbToTypeScriptTranslator.FindForbidden(vbCode);
            if (forbidden.Count > 0)
            {
                diagnostics.Add(new TsDiagnostic(
                    "TS_FORBIDDEN",
                    $"Component '{component.Name}' uses {string.Join(", ", forbidden)} in {eventName}. " +
                    "Those VB6 constructs are not allowed in user code.",
                    Event: eventName));
                continue;
            }

            var reactProp = EventToReactProp[eventName];
            var functionName = $"handle{handlerName}{reactProp[2..]}";
            code.AppendLine($"// {component.Name} — {reactProp}");
            code.AppendLine($"export async function {functionName}(): Promise<void> {{");
            foreach (var line in VbToTypeScriptTranslator.Translate(vbCode))
            {
                code.AppendLine("  " + line);
            }

            // Navigation runs after the user's own code: check, then go.
            if (eventName == "OnClick" && component.TargetPage is { } targetPage)
            {
                code.AppendLine($"  navigateTo('{targetPage}');");
            }

            code.AppendLine("}");
            code.AppendLine();
        }

        // Navigation with no OnClick code still needs a click handler,
        // or the menubar item / button would do nothing.
        if (!component.Events.ContainsKey("OnClick") && component.TargetPage is { } page)
        {
            code.AppendLine($"// {component.Name} — onClick");
            code.AppendLine($"export async function handle{handlerName}Click(): Promise<void> {{");
            code.AppendLine($"  navigateTo('{page}');");
            code.AppendLine("}");
            code.AppendLine();
        }

        if (diagnostics.Count > 0)
        {
            return new TsConversionResult(Success: false, TypeScript: string.Empty, Diagnostics: diagnostics);
        }

        return new TsConversionResult(Success: true, TypeScript: code.ToString().TrimEnd() + (code.Length > 0 ? "\n" : string.Empty), Diagnostics: []);
    }

    /// <summary>True when a value is a well-formed @ path (same rule as the design model).</summary>
    public static bool IsBinding(string value) =>
        value.StartsWith("@", StringComparison.Ordinal)
        && value.Length > 1
        && !value.Contains(' ', StringComparison.Ordinal);

    /// <summary>Turns a component name into a safe PascalCase word for handler names.</summary>
    internal static string HandlerBaseName(string name)
    {
        var cleaned = new StringBuilder();
        var nextUpper = true;
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch))
            {
                cleaned.Append(nextUpper ? char.ToUpperInvariant(ch) : ch);
                nextUpper = false;
            }
            else
            {
                nextUpper = true;
            }
        }

        var result = cleaned.ToString();
        if (result.Length == 0)
        {
            return "Component";
        }

        if (char.IsDigit(result[0]))
        {
            result = "Component" + result;
        }

        return result;
    }
}
