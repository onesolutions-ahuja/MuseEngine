using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Platform.Modules.Studio.Converter.CSharp;
using Platform.Modules.Studio.Converter.Css;
using Platform.Modules.Studio.Converter.TypeScript;

namespace Platform.Modules.Studio;

/// <summary>
/// Turns a saved App Studio design into the files of a published app.
/// One place, so the in-process publisher in Platform.Api builds
/// exactly the same bundle every time:
/// <list type="bullet">
/// <item>CSS: one <c>styles/&lt;Page&gt;.css</c> per page (CssConverter), plus <c>styles.css</c> (all pages together) for the runtime — and one <c>src/components/&lt;Component&gt;.css</c> per component in the React tree, the same rule the per-page file writes.</item>
/// <item>TypeScript: one <c>handlers/&lt;Component&gt;.ts</c> per component (TypeScriptConverter), hand-written looking.</item>
/// <item>C#: AppConfig.cs, the app class, one file per page and one per component (CSharpConverter), plus a <c>&lt;App&gt;.csproj</c> so the folder is a real buildable project (net10.0, no external packages) and an <c>app.json</c> manifest (slug, version, landing page, per-app token lifetime).</item>
/// <item>React: a real Vite + React + TypeScript project under <c>react/</c> (package.json, vite.config.ts, index.html, src/main.tsx, src/App.tsx, one src/pages/&lt;Page&gt;.tsx per page, one src/components/&lt;Component&gt;.tsx per component). An output artefact for now — the static runtime keeps serving the app, and `npm run build` is not wired into publish.</item>
/// <item>Runtime: <c>index.html</c>, <c>app.js</c> and <c>design.json</c> — a plain static web app the Platform API serves at /apps/&lt;slug&gt;. It renders the design, resolves @ bindings through POST /api/studio/resolve, navigates menubar/button clicks, shows "No data" for empty lists, and runs the converted event handlers (the TypeScript converter's output, stripped to plain JavaScript — the only TypeScript-only bits it emits are <c>let x: string =</c> and <c>: Promise&lt;…&gt;</c> on function headers). Before it renders, it fetches a per-app token (POST /api/apps/&lt;slug&gt;/token) and sends it as Bearer on resolve, callout and run calls; when that fetch fails it keeps working with the platform token and logs a warning.</item>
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

    /// <summary>
    /// Converts a saved design to the published app's files.
    /// <paramref name="version"/> is the version number being
    /// published (from the publish job); it is recorded in app.json.
    /// When it is not known the builder leaves it out — the publish
    /// pipeline writes the final app.json with the version anyway.
    /// </summary>
    public BuildResult Build(JsonElement design, string appName, string slug, int? version = null)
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
        var handlerFileByKey = new Dictionary<string, string>(StringComparer.Ordinal);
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
                handlerFileByKey[pageName + "|" + input.Name] = fileName;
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
                handlerFileByKey[pageKey] = pageFileName;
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

        // --- C# project: the folder must be a real buildable project,
        // so `dotnet build` can run on it. One .csproj, net10.0, no
        // external packages — the generated code only uses the framework.
        // The SDK default glob compiles every .cs file under the folder
        // (AppConfig.cs, the app class, Pages/*.cs, Components/*.cs).
        var assemblyName = ToPascalCase(appName) + "App";
        files.Add(new BuiltFile($"{assemblyName}.csproj", EmitProjectFile(assemblyName)));

        // --- Manifest: slug, version, landing page and the per-app
        // token lifetime, the same shape AppBundleStore reads
        // (tokenLifetimeHours). The publish pipeline writes the final
        // app.json with the app id, file list and publish time; this
        // one means a folder built by the builder alone is still a
        // bundle the App Runner can load.
        var manifest = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["slug"] = slug,
            ["landingPage"] = parsed.LandingPageName,
            ["tokenLifetimeHours"] = parsed.CSharpApp.TokenLifetimeHours,
        };
        if (version is not null)
        {
            manifest["version"] = version.Value;
        }

        files.Add(new BuiltFile("app.json", JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }) + "\n"));

        // --- React project tree, under react/ (see ReactProjectEmitter).
        // Per-component CSS: one file per component, the same rule the
        // per-page CSS writes for it.
        var componentCss = cssConverter.ConvertComponents(parsed.CssApp);
        files.AddRange(ReactProjectEmitter.Emit(parsed, appName, slug, handlerFileByKey, componentCss));

        // --- Runtime: the runnable web app (design.json + app.js + index.html).
        files.Add(new BuiltFile("design.json", design.GetRawText()));
        files.Add(new BuiltFile("app.js", EmitRuntimeJs(slug, tsByComponent, pageDeclarations)));
        files.Add(new BuiltFile("index.html", EmitIndexHtml(appName, parsed.LandingPageName)));

        return new BuildResult(true, files, diagnostics);
    }

    private static string EmitProjectFile(string assemblyName) =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
        "\n" +
        "  <!-- Generated from the App Studio design. A real project:\n" +
        "       `dotnet build` compiles the generated C# into\n" +
        "       bin/Release/net10.0/<AssemblyName>.dll, which the App\n" +
        "       Runner loads and runs. No external packages. -->\n" +
        "  <PropertyGroup>\n" +
        "    <TargetFramework>net10.0</TargetFramework>\n" +
        $"    <AssemblyName>{assemblyName}</AssemblyName>\n" +
        "    <Nullable>enable</Nullable>\n" +
        "    <ImplicitUsings>enable</ImplicitUsings>\n" +
        "  </PropertyGroup>\n" +
        "\n" +
        "</Project>\n";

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
    /// the landing page, resolves @ bindings through the platform API,
    /// runs OnLoad handlers, navigates on menu/button clicks, and shows
    /// "No data" for empty lists.
    /// Page handlers (pageName|__page__) run around the page change:
    /// the old page's OnUnload before leaving it, the new page's
    /// OnLoad then OnActivate after it is shown, and the page's
    /// OnClick when its background itself is clicked.
    ///
    /// Tokens: before rendering, the app fetches a per-app token
    /// (POST /api/apps/&lt;slug&gt;/token, with the platform token) and
    /// sends it as Bearer on resolve, callout and run calls. When that
    /// fetch fails — the endpoint is new, or the app token cannot be
    /// issued — the app keeps working with the platform token and logs
    /// a clear console warning, so existing apps do not break.
    ///
    /// Named Credentials: a VB6 callout (CallCredential in user code —
    /// the TypeScript translator passes the call through unchanged)
    /// calls POST /api/apps/&lt;slug&gt;/callout with the credential's
    /// API name, the operation and the payload. The server runs the
    /// HTTP callout with the stored secret; secrets never reach the
    /// browser.
    /// </summary>
    private static string EmitRuntimeJs(
        string slug,
        IReadOnlyDictionary<string, string> tsByComponent,
        IReadOnlyDictionary<string, string> pageDeclarations)
    {
        var js = new StringBuilder();
        js.AppendLine("// Published app runtime — generated by App Studio (Module 3).");
        js.AppendLine("// Renders design.json with styles.css. Data comes from the");
        js.AppendLine("// platform API (POST /api/studio/resolve). Before rendering,");
        js.AppendLine("// the app fetches a per-app token (POST /api/apps/<slug>/token)");
        js.AppendLine("// and sends it as Bearer on resolve, callout and run calls;");
        js.AppendLine("// when that fetch fails it falls back to the platform token");
        js.AppendLine("// and logs a warning, so existing apps keep working.");
        js.AppendLine("'use strict';");
        js.AppendLine();
        js.AppendLine($"const APP_SLUG = {JsonString(slug)};");
        js.AppendLine("const token = () => localStorage.getItem('museengine_token');");
        js.AppendLine("let appToken = null;");
        js.AppendLine("const authToken = () => appToken || token();");
        js.AppendLine("async function initAppToken() {");
        js.AppendLine("  try {");
        js.AppendLine("    const res = await fetch('/api/apps/' + APP_SLUG + '/token', { method: 'POST',");
        js.AppendLine("      headers: { 'Authorization': 'Bearer ' + (token() || '') } });");
        js.AppendLine("    if (!res.ok) throw new Error('per-app token fetch failed (' + res.status + ')');");
        js.AppendLine("    const data = await res.json();");
        js.AppendLine("    if (data && typeof data.token === 'string' && data.token) appToken = data.token;");
        js.AppendLine("  } catch (e) {");
        js.AppendLine("    console.warn('Could not fetch a per-app token for ' + APP_SLUG + '; using the platform token.', e);");
        js.AppendLine("  }");
        js.AppendLine("}");
        js.AppendLine("async function resolveData(path) {");
        js.AppendLine("  const res = await fetch('/api/studio/resolve', { method: 'POST',");
        js.AppendLine("    headers: { 'Content-Type': 'application/json', 'Authorization': 'Bearer ' + (authToken() || '') },");
        js.AppendLine("    body: JSON.stringify({ path }) });");
        js.AppendLine("  if (!res.ok) throw new Error('Could not resolve ' + path + ' (' + res.status + ')');");
        js.AppendLine("  const data = await res.json();");
        js.AppendLine("  return data.value;");
        js.AppendLine("}");
        js.AppendLine("// Named Credential callout, run server-side: the browser sends");
        js.AppendLine("// only the credential's API name, the operation and the payload.");
        js.AppendLine("async function callCredential(credentialApiName, operation, payload) {");
        js.AppendLine("  const res = await fetch('/api/apps/' + APP_SLUG + '/callout', { method: 'POST',");
        js.AppendLine("    headers: { 'Content-Type': 'application/json', 'Authorization': 'Bearer ' + (authToken() || '') },");
        js.AppendLine("    body: JSON.stringify({ credentialApiName, operation, payload }) });");
        js.AppendLine("  if (!res.ok) throw new Error('Callout failed (' + res.status + ')');");
        js.AppendLine("  return res.json();");
        js.AppendLine("}");
        js.AppendLine("// VB6 spells it CallCredential; the generated handlers call it bare.");
        js.AppendLine("async function CallCredential(credentialApiName, operation, payload) { return callCredential(credentialApiName, operation, payload); }");
        js.AppendLine("// Run one generated C# handler on the server (POST /api/apps/<slug>/run).");
        js.AppendLine("async function runAppHandler(method, args) {");
        js.AppendLine("  const res = await fetch('/api/apps/' + APP_SLUG + '/run', { method: 'POST',");
        js.AppendLine("    headers: { 'Content-Type': 'application/json', 'Authorization': 'Bearer ' + (authToken() || '') },");
        js.AppendLine("    body: JSON.stringify({ method, args: args || {} }) });");
        js.AppendLine("  if (!res.ok) throw new Error('Run failed (' + res.status + ')');");
        js.AppendLine("  const data = await res.json();");
        js.AppendLine("  return data.result;");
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
        js.AppendLine("// Fetch the per-app token first (falls back to the platform token when it fails), then open the landing page.");
        js.AppendLine("initAppToken().then(() => fetch('design.json').then(r => r.json()).then(d => { design = d; const landing = d.pages.find(p => p.isLandingPage) || d.pages[0]; if (landing) showPage(landing.name); }).catch(e => { document.getElementById('app').textContent = 'This app could not be opened: ' + e.message; }));");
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
