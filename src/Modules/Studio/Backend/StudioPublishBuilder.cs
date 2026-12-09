using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Platform.Modules.Studio.Converter.CSharp;
using Platform.Modules.Studio.Converter.Css;
using Platform.Modules.Studio.Converter.TypeScript;

namespace Platform.Modules.Studio;

/// <summary>
/// Turns a saved App Studio design into the files of a published app.
/// One place, so the in-process publisher in Platform.Api and the
/// standalone Publish Worker build exactly the same bundle:
/// <list type="bullet">
/// <item>CSS: one <c>styles/&lt;Page&gt;.css</c> per page (CssConverter), plus <c>styles.css</c> (all pages together) for the runtime.</item>
/// <item>TypeScript: one <c>handlers/&lt;Component&gt;.ts</c> per component (TypeScriptConverter), hand-written looking.</item>
/// <item>C#: AppConfig.cs, the app class, one file per page and one per component (CSharpConverter).</item>
/// <item>Runtime: <c>index.html</c>, <c>app.js</c> and <c>design.json</c> — a plain static web app the Platform API serves at /apps/&lt;slug&gt;. It renders the design, resolves @ bindings through POST /api/studio/resolve with the platform token, navigates menubar/button clicks, shows "No data" for empty lists, and runs the converted event handlers (the TypeScript converter's output, stripped to plain JavaScript — the only TypeScript-only bits it emits are <c>let x: string =</c> and <c>: Promise&lt;…&gt;</c> on function headers).</item>
/// </list>
/// Images are never copied into the bundle: an image src is an
/// assets-library URL or an @ field, resolved at runtime. When any
/// converter reports a problem, Success is false and nothing is
/// published — the job fails and the live version stays as it was.
/// </summary>
public sealed class StudioPublishBuilder
{
    public sealed record BuiltFile(string RelativePath, string Content);

    public sealed record BuildDiagnostic(
        string Code,
        string Message,
        string? PageName,
        string? ComponentName,
        string Kind);

    public sealed record BuildResult(
        bool Success,
        IReadOnlyList<BuiltFile> Files,
        IReadOnlyList<BuildDiagnostic> Diagnostics);

    private readonly CSharpConverter csharpConverter;

    public StudioPublishBuilder(CSharpConverter csharpConverter)
    {
        ArgumentNullException.ThrowIfNull(csharpConverter);
        this.csharpConverter = csharpConverter;
    }

    public BuildResult Build(JsonElement design, string appName, string slug)
    {
        var files = new List<BuiltFile>();
        var diagnostics = new List<BuildDiagnostic>();

        StudioDesignParser.ParsedDesign parsed;
        try
        {
            parsed = StudioDesignParser.Parse(design);
        }
        catch (InvalidOperationException ex)
        {
            return new BuildResult(false, files,
                [new BuildDiagnostic("DESIGN_UNREADABLE", ex.Message, null, null, "error")]);
        }

        // --- CSS: one file per page, plus one combined file for the runtime.
        var cssConverter = new CssConverter();
        var cssFiles = cssConverter.Convert(parsed.CssApp);
        var combinedCss = new StringBuilder();
        foreach (var css in cssFiles)
        {
            files.Add(new BuiltFile($"styles/{css.FileName}", css.Contents));
            combinedCss.Append(css.Contents).AppendLine();
        }
        files.Add(new BuiltFile("styles.css", combinedCss.ToString()));

        // --- TypeScript: one handler file per component.
        var tsConverter = new TypeScriptConverter();
        var tsByComponent = new Dictionary<string, string>(StringComparer.Ordinal);
        var usedHandlerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pageName, input) in parsed.TypeScriptComponents)
        {
            var result = tsConverter.ConvertComponent(input);
            if (!result.Success)
            {
                foreach (var d in result.Diagnostics)
                {
                    diagnostics.Add(new BuildDiagnostic(
                        d.Code, d.Message, pageName, input.Name,
                        d.Code == "TS_BAD_BINDING" ? "incomplete-formula" : "error"));
                }

                continue;
            }

            var fileName = UniqueHandlerName(input.Name, usedHandlerNames);
            // A component with no events and no bindings converts to
            // empty TypeScript. No file: the build step refuses empty
            // files, and an empty handler would fail every plain design.
            if (!string.IsNullOrWhiteSpace(result.TypeScript))
            {
                files.Add(new BuiltFile($"handlers/{fileName}", result.TypeScript));
                tsByComponent[pageName + "|" + input.Name] = result.TypeScript;
            }
        }

        // --- Page code: one handler file per page that has code, plus
        // the page's declarations shared by its handlers. Page events
        // run in the published app through the same converter as
        // component events, with a synthetic "page" input named
        // "<Page>Page"; its handlers live under pageName|__page__.
        var pageDeclarations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var page in parsed.CSharpApp.Pages)
        {
            var pageKey = page.Name + "|__page__";
            var pageEvents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (page.Events is not null)
            {
                foreach (var (kind, code) in page.Events)
                {
                    pageEvents[kind.ToString()] = code;
                }
            }

            var pageResult = tsConverter.ConvertComponent(new TsComponentInput(
                "page", page.Name + "Page",
                new Dictionary<string, string>(), new Dictionary<string, string>(), pageEvents));
            if (!pageResult.Success)
            {
                foreach (var d in pageResult.Diagnostics)
                {
                    diagnostics.Add(new BuildDiagnostic(
                        d.Code, d.Message, page.Name, null,
                        d.Code == "TS_BAD_BINDING" ? "incomplete-formula" : "error"));
                }
            }
            else if (!string.IsNullOrWhiteSpace(pageResult.TypeScript))
            {
                var pageFileName = UniqueHandlerName(page.Name + "Page", usedHandlerNames);
                files.Add(new BuiltFile($"handlers/{pageFileName}", pageResult.TypeScript));
                tsByComponent[pageKey] = pageResult.TypeScript;
            }

            // Page declarations: simple Dim/Const lines become `let` /
            // `const` lines at the top of the page handler IIFE, so
            // every handler on the page shares them. A line that cannot
            // be converted is never dropped silently: it is reported
            // and Publish blocks.
            if (!string.IsNullOrWhiteSpace(page.Declarations))
            {
                var jsLines = new StringBuilder();
                foreach (var rawLine in page.Declarations.Split('\n'))
                {
                    var line = rawLine.TrimEnd('\r');
                    if (VbDeclarationTranslator.IsBlankOrComment(line))
                    {
                        continue;
                    }

                    if (VbDeclarationTranslator.TryTranslateToJavaScript(line, out var js, out var error))
                    {
                        jsLines.AppendLine("  " + js);
                    }
                    else
                    {
                        diagnostics.Add(new BuildDiagnostic(
                            "PAGE_DECLARATION_ERROR",
                            $"The declaration '{line.Trim()}' on page '{page.Name}' could not be converted: {error ?? "unknown error"}.",
                            page.Name, null, "error"));
                    }
                }

                if (jsLines.Length > 0)
                {
                    pageDeclarations[pageKey] = jsLines.ToString();
                    // Declarations with no page events still need a
                    // handler wrapper to live in, or they would vanish.
                    if (!tsByComponent.ContainsKey(pageKey))
                    {
                        tsByComponent[pageKey] = string.Empty;
                    }
                }
            }
        }

        // --- C#: AppConfig, app class, one file per page, one per component.
        var csharp = csharpConverter.Convert(parsed.CSharpApp, StudioCodeTranslator.Translate, StudioCodeTranslator.TranslatePageEvent);
        foreach (var file in csharp.Files)
        {
            files.Add(new BuiltFile(file.RelativePath, file.Content));
        }

        foreach (var d in csharp.Diagnostics)
        {
            diagnostics.Add(new BuildDiagnostic(d.Code, d.Message, d.PageName, d.ComponentName, d.Kind));
        }

        if (diagnostics.Count > 0 || !csharp.Success)
        {
            return new BuildResult(false, files, diagnostics);
        }

        // --- Runtime: the runnable web app (design.json + app.js + index.html).
        files.Add(new BuiltFile("design.json", design.GetRawText()));
        files.Add(new BuiltFile("app.js", EmitRuntimeJs(tsByComponent, pageDeclarations)));
        files.Add(new BuiltFile("index.html", EmitIndexHtml(appName, parsed.LandingPageName)));

        return new BuildResult(true, files, diagnostics);
    }

    // ------------------------------------------------------------------
    // Runtime emitter (plain JavaScript, no build step)
    // ------------------------------------------------------------------

    private static string EmitIndexHtml(string appName, string landingPageName)
    {
        var safeName = appName.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        return
            "<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n" +
            "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n" +
            $"<title>{safeName}</title>\n" +
            "<link rel=\"stylesheet\" href=\"styles.css\">\n" +
            "<style>body{margin:0;font-family:-apple-system,BlinkMacSystemFont,\"Segoe UI\",sans-serif;background:#f5f5f7;}#app{min-height:100vh;}</style>\n" +
            "</head>\n<body>\n<div id=\"app\"></div>\n" +
            "<script src=\"app.js\"></script>\n</body>\n</html>\n";
    }

    /// <summary>
    /// The published app's JavaScript. It fetches design.json, renders
    /// the landing page, resolves @ bindings through the platform API
    /// with the platform token (the app is launched from the App
    /// Switcher using the main login), runs OnLoad handlers, navigates
    /// on menu/button clicks, and shows "No data" for empty lists.
    /// Page handlers (pageName|__page__) run around the page change:
    /// the old page's OnUnload before leaving it, the new page's
    /// OnLoad then OnActivate after it is shown, and the page's
    /// OnClick when its background itself is clicked.
    /// </summary>
    private static string EmitRuntimeJs(
        IReadOnlyDictionary<string, string> tsByComponent,
        IReadOnlyDictionary<string, string> pageDeclarations)
    {
        var js = new StringBuilder();
        js.AppendLine("// Published app runtime — generated by App Studio (Module 3).");
        js.AppendLine("// Renders design.json with styles.css. Data comes from the");
        js.AppendLine("// platform API (POST /api/studio/resolve) with the platform token.");
        js.AppendLine("'use strict';");
        js.AppendLine();
        js.AppendLine("const token = () => localStorage.getItem('museengine_token');");
        js.AppendLine("async function resolveData(path) {");
        js.AppendLine("  const res = await fetch('/api/studio/resolve', { method: 'POST',");
        js.AppendLine("    headers: { 'Content-Type': 'application/json', 'Authorization': 'Bearer ' + (token() || '') },");
        js.AppendLine("    body: JSON.stringify({ path }) });");
        js.AppendLine("  if (!res.ok) throw new Error('Could not resolve ' + path + ' (' + res.status + ')');");
        js.AppendLine("  const data = await res.json();");
        js.AppendLine("  return data.value;");
        js.AppendLine("}");
        js.AppendLine("function showMessage(message) { window.alert(message); }");
        js.AppendLine();
        js.AppendLine("// Converted event handlers, one namespace per component (by page|name).");
        js.AppendLine("const HANDLERS = {};");
        foreach (var (key, ts) in tsByComponent)
        {
            var jsCode = StripTypeScript(ts);
            js.AppendLine($"HANDLERS[{JsonString(key)}] = (() => {{");
            if (pageDeclarations.TryGetValue(key, out var declarations) && !string.IsNullOrWhiteSpace(declarations))
            {
                js.AppendLine("  // Page declarations — shared by every handler on this page.");
                js.Append(declarations);
            }
            js.Append(jsCode);
            js.AppendLine("  return {");
            foreach (var eventName in new[] { "OnClick", "OnLoad", "OnChange", "OnSubmit", "OnFocus", "OnBlur", "OnActivate", "OnUnload" })
            {
                var handlerName = HandlerNameFor(key, eventName);
                if (handlerName is not null)
                {
                    js.AppendLine($"    {eventName}: typeof {handlerName} === 'function' ? {handlerName} : null,");
                }
            }
            js.AppendLine("  };");
            js.AppendLine("})();");
        }
        js.AppendLine();
        js.AppendLine("let design = null;");
        js.AppendLine("let currentPage = null;");
        js.AppendLine("function slug(s) { return String(s).toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '') || 'component'; }");
        js.AppendLine("function classFor(page, comp) {");
        js.AppendLine("  const names = {}; const counts = {};");
        js.AppendLine("  for (const c of page.components) { const base = 'cmp-' + slug(c.name); counts[base] = (counts[base] || 0) + 1; names[c.id] = counts[base] === 1 ? base : base + '-' + counts[base]; }");
        js.AppendLine("  const chain = [names[comp.id]]; let p = comp.parentId;");
        js.AppendLine("  while (p) { const parent = page.components.find(c => c.id === p); if (!parent) break; chain.unshift(names[parent.id]); p = parent.parentId; }");
        js.AppendLine("  return chain.join(' ');");
        js.AppendLine("}");
        js.AppendLine("async function showPage(name) {");
        js.AppendLine("  const page = design.pages.find(p => p.name === name);");
        js.AppendLine("  if (!page) return;");
        js.AppendLine("  // Leaving the old page: run its OnUnload first, before anything changes.");
        js.AppendLine("  if (currentPage && currentPage.name !== name) { const prev = HANDLERS[currentPage.name + '|__page__']; if (prev && prev.OnUnload) { try { await prev.OnUnload(); } catch (e) { console.warn('OnUnload failed for ' + currentPage.name, e); } } }");
        js.AppendLine("  currentPage = page;");
        js.AppendLine("  const root = document.getElementById('app'); root.innerHTML = '';");
        js.AppendLine("  const wrap = document.createElement('div'); wrap.className = 'page-' + slug(page.name);");
        js.AppendLine("  const size = pageSize(page); wrap.style.width = size.width + 'px'; wrap.style.height = size.height + 'px';");
        js.AppendLine("  wrap.style.margin = '0 auto'; wrap.style.background = '#fff'; wrap.style.position = 'relative';");
        js.AppendLine("  root.appendChild(wrap);");
        js.AppendLine("  for (const comp of page.components.filter(c => !c.parentId)) await renderComponent(wrap, page, comp);");
        js.AppendLine("  for (const comp of page.components) { const h = HANDLERS[page.name + '|' + comp.name]; if (h && h.OnLoad) { try { await h.OnLoad(); } catch (e) { console.warn('OnLoad failed for ' + comp.name, e); } } }");
        js.AppendLine("  // Then the page's own handlers: OnLoad, then OnActivate once the page is shown.");
        js.AppendLine("  const ph = HANDLERS[page.name + '|__page__'];");
        js.AppendLine("  if (ph && ph.OnLoad) { try { await ph.OnLoad(); } catch (e) { console.warn('OnLoad failed for page ' + page.name, e); } }");
        js.AppendLine("  if (ph && ph.OnActivate) { try { await ph.OnActivate(); } catch (e) { console.warn('OnActivate failed for page ' + page.name, e); } }");
        js.AppendLine("  // Clicking the page background itself (not a component on it) runs the page's OnClick.");
        js.AppendLine("  wrap.addEventListener('click', async (e) => { if (e.target !== wrap) return; const h = HANDLERS[page.name + '|__page__']; if (h && h.OnClick) { try { await h.OnClick(); } catch (err) { console.warn('OnClick failed for page ' + page.name, err); } } });");
        js.AppendLine("}");
        js.AppendLine("function pageSize(page) {");
        js.AppendLine("  if (page.layout === 'mobile') return { width: 390, height: 844 };");
        js.AppendLine("  if (page.layout === 'tablet') return { width: 820, height: 1180 };");
        js.AppendLine("  if (page.layout === 'custom') return { width: page.width, height: page.height };");
        js.AppendLine("  return { width: 1280, height: 800 };");
        js.AppendLine("}");
        js.AppendLine("async function renderComponent(parentEl, page, comp) {");
        js.AppendLine("  const el = document.createElement('div'); el.className = classFor(page, comp);");
        js.AppendLine("  el.style.position = 'absolute'; el.style.left = comp.x + 'px'; el.style.top = comp.y + 'px';");
        js.AppendLine("  el.style.width = comp.width + 'px'; el.style.height = comp.height + 'px';");
        js.AppendLine("  parentEl.appendChild(el);");
        js.AppendLine("  const h = HANDLERS[page.name + '|' + comp.name];");
        js.AppendLine("  const target = comp.props && comp.props.targetPage ? String(comp.props.targetPage) : ''; ");
        js.AppendLine("  const activate = async () => { if (h && h.OnClick) { try { await h.OnClick(); } catch (e) { showMessage('Something went wrong: ' + e.message); return; } } if (target) showPage(target); };");
        js.AppendLine("  if (comp.type === 'button' || comp.type === 'menuitem') el.addEventListener('click', activate);");
        js.AppendLine("  if (comp.type === 'button' || comp.type === 'text' || comp.type === 'menuitem') {");
        js.AppendLine("    const label = comp.props.label || comp.props.text || comp.name;");
        js.AppendLine("    el.textContent = comp.bindings && comp.bindings.text ? await safeResolve(comp.bindings.text) : label;");
        js.AppendLine("  } else if (comp.type === 'input') {");
        js.AppendLine("    const input = document.createElement('input'); input.placeholder = comp.props.placeholder || ''; input.style.width = '100%'; input.style.height = '100%'; input.style.boxSizing = 'border-box';");
        js.AppendLine("    if (comp.bindings && comp.bindings.text) input.value = await safeResolve(comp.bindings.text) || ''; ");
        js.AppendLine("    input.addEventListener('change', async () => { if (h && h.OnChange) { try { await h.OnChange(); } catch (e) { console.warn(e); } } });");
        js.AppendLine("    el.appendChild(input);");
        js.AppendLine("  } else if (comp.type === 'list' || comp.type === 'table') {");
        js.AppendLine("    const path = comp.bindings && comp.bindings.items ? comp.bindings.items : null;");
        js.AppendLine("    let rows = []; if (path) { try { const v = await resolveData(path); rows = Array.isArray(v) ? v : []; } catch (e) { rows = []; } }");
        js.AppendLine("    if (rows.length === 0) { el.textContent = 'No data'; } else { for (const row of rows) { const r = document.createElement('div'); r.textContent = typeof row === 'object' ? JSON.stringify(row) : String(row); el.appendChild(r); } }");
        js.AppendLine("  } else if (comp.type === 'image') {");
        js.AppendLine("    const src = comp.bindings && comp.bindings.src ? await safeResolve(comp.bindings.src) : (comp.props.src || '');");
        js.AppendLine("    if (src) { const img = document.createElement('img'); img.src = src; img.style.maxWidth = '100%'; img.style.maxHeight = '100%'; el.appendChild(img); }");
        js.AppendLine("  }");
        js.AppendLine("  for (const child of page.components.filter(c => c.parentId === comp.id)) await renderComponent(el, page, child);");
        js.AppendLine("}");
        js.AppendLine("async function safeResolve(path) { try { const v = await resolveData(path); return v === null || v === undefined ? '' : String(v); } catch (e) { return path; } }");
        js.AppendLine("fetch('design.json').then(r => r.json()).then(d => { design = d; const landing = d.pages.find(p => p.isLandingPage) || d.pages[0]; if (landing) showPage(landing.name); }).catch(e => { document.getElementById('app').textContent = 'This app could not be opened: ' + e.message; });");
        return js.ToString();
    }

    /// <summary>
    /// Finds the handler function name the TypeScript converter emitted
    /// for one event of one component, so the runtime can call it.
    /// Handler names are handle&lt;Name&gt;&lt;Event&gt; (see
    /// TypeScriptConverter); the component key is "page|name".
    /// </summary>
    private static string? HandlerNameFor(string key, string eventName)
    {
        // The emitted handler name comes from the component name only,
        // so it is rebuilt here from the key's name part. For a page
        // handler the key is "page|__page__", and the name comes from
        // the page name ("<Page>Page"), not from "__page__".
        var name = key.Contains('|') ? key[(key.IndexOf('|') + 1)..] : key;
        string baseName;
        if (name == "__page__")
        {
            var pageName = key.Contains('|') ? key[..key.IndexOf('|')] : key;
            baseName = TypeScriptConverter.HandlerBaseName(pageName + "Page");
        }
        else
        {
            baseName = TypeScriptConverter.HandlerBaseName(name);
        }

        var suffix = eventName switch
        {
            "OnClick" => "Click",
            "OnLoad" => "Load",
            "OnChange" => "Change",
            "OnSubmit" => "Submit",
            "OnFocus" => "Focus",
            "OnBlur" => "Blur",
            "OnActivate" => "Activate",
            "OnUnload" => "Unload",
            _ => null,
        };
        return suffix is null ? null : $"handle{baseName}{suffix}";
    }

    /// <summary>
    /// Strips the only TypeScript-only syntax the converter emits, so
    /// the handlers run as plain JavaScript in the published app:
    /// <c>export</c> prefixes, <c>: Promise&lt;…&gt;</c> on async
    /// function headers, and <c>let name: Type =</c> annotations.
    /// </summary>
    internal static string StripTypeScript(string typeScript)
    {
        var lines = typeScript.Split('\n');
        var output = new StringBuilder();
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');
            line = Regex.Replace(line, @"^\s*export\s+", "");
            line = Regex.Replace(line, @"^(\s*async function [A-Za-z0-9_]+\([^)]*\))\s*:\s*Promise<.+>\s*\{", "$1 {");
            line = Regex.Replace(line, @"\blet ([A-Za-z0-9_]+): [A-Za-z0-9_]+ =", "let $1 =");
            output.AppendLine(line);
        }

        return output.ToString();
    }

    private static string UniqueHandlerName(string componentName, HashSet<string> used)
    {
        var baseName = ToPascalCase(componentName);
        var fileName = baseName + ".ts";
        var count = 2;
        while (!used.Add(fileName))
        {
            fileName = baseName + count + ".ts";
            count++;
        }

        return fileName;
    }

    private static string ToPascalCase(string name)
    {
        var parts = name.Split(new[] { ' ', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries);
        var builder = new StringBuilder();
        foreach (var part in parts)
        {
            var cleaned = new string(part.Where(char.IsLetterOrDigit).ToArray());
            if (cleaned.Length == 0)
            {
                continue;
            }

            builder.Append(char.ToUpperInvariant(cleaned[0]));
            if (cleaned.Length > 1)
            {
                builder.Append(cleaned[1..]);
            }
        }

        var result = builder.ToString();
        return result.Length == 0 ? "Component" : result;
    }

    private static string JsonString(string value) =>
        JsonSerializer.Serialize(value);
}
