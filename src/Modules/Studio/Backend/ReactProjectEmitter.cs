using System.Text;
using System.Text.Json;
using CSharpTypes = Platform.Modules.Studio.Converter.CSharp;
using CssTypes = Platform.Modules.Studio.Converter.Css;
using TsTypes = Platform.Modules.Studio.Converter.TypeScript;

namespace Platform.Modules.Studio;

/// <summary>
/// Emits the React project tree for a published app, under <c>react/</c>
/// in the version folder: a Vite + React + TypeScript project a
/// developer recognises (package.json, vite.config.ts, index.html,
/// src/main.tsx, src/App.tsx, one src/pages/&lt;Page&gt;.tsx per page,
/// one src/components/&lt;Component&gt;.tsx plus its own
/// src/components/&lt;Component&gt;.css per component).
///
/// This tree is an output artefact for now: the static runtime
/// (index.html + app.js + design.json at the folder root) keeps
/// serving the app, and `npm run build` is NOT wired into publish —
/// a failed npm step must not block a publish that otherwise works.
/// A developer opens react/, runs `npm install`, then `npm run dev`
/// or `npm run build`, and gets the same app in React.
///
/// The tree reuses the generated handlers (handlers/&lt;Name&gt;.ts at
/// the folder root): each component .tsx imports the handler functions
/// the TypeScript converter emitted for it. Those handlers call three
/// runtime helpers — resolveData, navigateTo, showMessage — which
/// src/runtime.ts provides and attaches to globalThis, and
/// src/runtime-globals.d.ts declares for the type checker. Per-component
/// CSS comes from the CssConverter, one file per component, exactly the
/// rule the per-page CSS writes for it.
/// </summary>
internal static class ReactProjectEmitter
{
    public static IReadOnlyList<StudioPublishBuilder.BuiltFile> Emit(
        StudioDesignParser.ParsedDesign parsed,
        string appName,
        string slug,
        IReadOnlyDictionary<string, string> handlerFileByKey,
        IReadOnlyList<CssTypes.ComponentCssFile> componentCss)
    {
        var files = new List<StudioPublishBuilder.BuiltFile>();
        var app = parsed.CssApp;

        var pageNames = UniquePageNames(app.Pages);
        var componentNames = UniqueComponentNames(app.Pages);
        var cssFileByKey = componentCss.ToDictionary(
            c => c.PageName + "|" + c.ComponentId, c => c.FileName, StringComparer.Ordinal);
        var classByKey = componentCss.ToDictionary(
            c => c.PageName + "|" + c.ComponentId, c => c.ClassName, StringComparer.Ordinal);

        files.Add(new StudioPublishBuilder.BuiltFile("react/package.json", EmitPackageJson(slug)));
        files.Add(new StudioPublishBuilder.BuiltFile("react/vite.config.ts", EmitViteConfig()));
        files.Add(new StudioPublishBuilder.BuiltFile("react/index.html", EmitIndexHtml(appName)));
        files.Add(new StudioPublishBuilder.BuiltFile("react/tsconfig.json", EmitTsConfig()));
        files.Add(new StudioPublishBuilder.BuiltFile("react/tsconfig.node.json", EmitTsNodeConfig()));
        files.Add(new StudioPublishBuilder.BuiltFile("react/src/runtime.ts", EmitRuntimeTs(slug)));
        files.Add(new StudioPublishBuilder.BuiltFile("react/src/runtime-globals.d.ts", EmitRuntimeGlobals()));
        files.Add(new StudioPublishBuilder.BuiltFile("react/src/main.tsx", EmitMainTsx()));
        files.Add(new StudioPublishBuilder.BuiltFile("react/src/App.tsx", EmitAppTsx(app, pageNames)));

        foreach (var page in app.Pages)
        {
            var csharpPage = parsed.CSharpApp.Pages.First(p => p.Id == page.Id);
            files.Add(new StudioPublishBuilder.BuiltFile(
                $"react/src/pages/{pageNames[page.Name]}.tsx",
                EmitPageTsx(page, csharpPage, handlerFileByKey, componentNames)));
        }

        foreach (var page in app.Pages)
        {
            foreach (var component in page.Components)
            {
                var key = page.Name + "|" + component.Id;
                files.Add(new StudioPublishBuilder.BuiltFile(
                    $"react/src/components/{componentNames[key]}.tsx",
                    EmitComponentTsx(page, component, componentNames[key], handlerFileByKey, cssFileByKey[key], classByKey[key])));
                var css = componentCss.First(c => c.PageName == page.Name && c.ComponentId == component.Id);
                files.Add(new StudioPublishBuilder.BuiltFile(
                    $"react/src/components/{css.FileName}",
                    css.Contents));
            }
        }

        return files;
    }

    // ------------------------------------------------------------------
    // Project scaffolding
    // ------------------------------------------------------------------

    private static string EmitPackageJson(string slug) =>
        "{\n" +
        $"  \"name\": {JsonString(slug)},\n" +
        "  \"private\": true,\n" +
        "  \"version\": \"1.0.0\",\n" +
        "  \"type\": \"module\",\n" +
        "  \"scripts\": {\n" +
        "    \"dev\": \"vite\",\n" +
        "    \"build\": \"tsc -b && vite build\",\n" +
        "    \"preview\": \"vite preview\"\n" +
        "  },\n" +
        "  \"dependencies\": {\n" +
        "    \"react\": \"^19.2.0\",\n" +
        "    \"react-dom\": \"^19.2.0\"\n" +
        "  },\n" +
        "  \"devDependencies\": {\n" +
        "    \"@types/react\": \"^19.2.0\",\n" +
        "    \"@types/react-dom\": \"^19.2.0\",\n" +
        "    \"@vitejs/plugin-react\": \"^5.0.0\",\n" +
        "    \"typescript\": \"^5.9.0\",\n" +
        "    \"vite\": \"^7.0.0\"\n" +
        "  }\n" +
        "}\n";

    private static string EmitViteConfig() =>
        "import { defineConfig } from 'vite';\n" +
        "import react from '@vitejs/plugin-react';\n" +
        "\n" +
        "// Generated from the App Studio design. Run `npm run dev` to\n" +
        "// preview, `npm run build` for the production bundle.\n" +
        "export default defineConfig({\n" +
        "  plugins: [react()],\n" +
        "  server: { port: 5173 },\n" +
        "});\n";

    private static string EmitIndexHtml(string appName)
    {
        var safeName = appName.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        return
            "<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n" +
            "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n" +
            $"<title>{safeName}</title>\n" +
            "</head>\n<body>\n<div id=\"root\"></div>\n" +
            "<script type=\"module\" src=\"/src/main.tsx\"></script>\n</body>\n</html>\n";
    }

    private static string EmitTsConfig() =>
        "{\n" +
        "  \"compilerOptions\": {\n" +
        "    \"target\": \"ES2020\",\n" +
        "    \"useDefineForClassFields\": true,\n" +
        "    \"lib\": [\"ES2020\", \"DOM\", \"DOM.Iterable\"],\n" +
        "    \"module\": \"ESNext\",\n" +
        "    \"skipLibCheck\": true,\n" +
        "    \"moduleResolution\": \"bundler\",\n" +
        "    \"allowImportingTsExtensions\": true,\n" +
        "    \"isolatedModules\": true,\n" +
        "    \"moduleDetection\": \"force\",\n" +
        "    \"noEmit\": true,\n" +
        "    \"jsx\": \"react-jsx\",\n" +
        "    \"strict\": true,\n" +
        "    \"noFallthroughCasesInSwitch\": true,\n" +
        "    \"forceConsistentCasingInFileNames\": true\n" +
        "  },\n" +
        "  \"include\": [\"src\"]\n" +
        "}\n";

    private static string EmitTsNodeConfig() =>
        "{\n" +
        "  \"compilerOptions\": {\n" +
        "    \"composite\": true,\n" +
        "    \"skipLibCheck\": true,\n" +
        "    \"module\": \"ESNext\",\n" +
        "    \"moduleResolution\": \"bundler\",\n" +
        "    \"allowSyntheticDefaultImports\": true,\n" +
        "    \"strict\": true,\n" +
        "    \"noEmit\": true\n" +
        "  },\n" +
        "  \"include\": [\"vite.config.ts\"]\n" +
        "}\n";

    /// <summary>
    /// Runtime helpers for the generated handlers: resolveData (the
    /// data resolver), navigateTo (change page), showMessage (MsgBox),
    /// callCredential (a Named Credential callout, server-side — secrets
    /// never reach the browser). The per-app token is fetched first and
    /// used where one exists; without it the platform token is used, the
    /// same fallback as the static runtime. Attached to globalThis so the
    /// generated handler files (which call these names bare) can use them.
    /// </summary>
    private static string EmitRuntimeTs(string slug)
    {
        var js = new StringBuilder();
        js.AppendLine("// Runtime helpers for the generated app. The app token is");
        js.AppendLine("// fetched once (POST /api/apps/{slug}/token) and sent as");
        js.AppendLine("// Bearer on resolve, callout and run calls. When the fetch");
        js.AppendLine("// fails the app keeps working with the platform token.");
        js.AppendLine();
        js.AppendLine($"export const APP_SLUG = {JsonString(slug)};");
        js.AppendLine();
        js.AppendLine("let appToken: string | null = null;");
        js.AppendLine("let tokenPromise: Promise<void> | null = null;");
        js.AppendLine();
        js.AppendLine("export function platformToken(): string | null {");
        js.AppendLine("  return localStorage.getItem('museengine_token');");
        js.AppendLine("}");
        js.AppendLine();
        js.AppendLine("export function authToken(): string | null {");
        js.AppendLine("  return appToken ?? platformToken();");
        js.AppendLine("}");
        js.AppendLine();
        js.AppendLine("export function initAppToken(): Promise<void> {");
        js.AppendLine("  if (!tokenPromise) {");
        js.AppendLine("    tokenPromise = (async () => {");
        js.AppendLine("      try {");
        js.AppendLine("        const res = await fetch(`/api/apps/${APP_SLUG}/token`, {");
        js.AppendLine("          method: 'POST',");
        js.AppendLine("          headers: { 'Authorization': 'Bearer ' + (platformToken() || '') },");
        js.AppendLine("        });");
        js.AppendLine("        if (!res.ok) throw new Error('token fetch failed (' + res.status + ')');");
        js.AppendLine("        const data = await res.json();");
        js.AppendLine("        if (typeof data.token === 'string' && data.token) appToken = data.token;");
        js.AppendLine("      } catch (e) {");
        js.AppendLine("        console.warn('Could not fetch a per-app token for ' + APP_SLUG + '; using the platform token.', e);");
        js.AppendLine("      }");
        js.AppendLine("    })();");
        js.AppendLine("  }");
        js.AppendLine("  return tokenPromise;");
        js.AppendLine("}");
        js.AppendLine();
        js.AppendLine("export async function resolveData(path: string): Promise<unknown> {");
        js.AppendLine("  const res = await fetch('/api/studio/resolve', {");
        js.AppendLine("    method: 'POST',");
        js.AppendLine("    headers: { 'Content-Type': 'application/json', 'Authorization': 'Bearer ' + (authToken() || '') },");
        js.AppendLine("    body: JSON.stringify({ path }),");
        js.AppendLine("  });");
        js.AppendLine("  if (!res.ok) throw new Error('Could not resolve ' + path + ' (' + res.status + ')');");
        js.AppendLine("  const data = await res.json();");
        js.AppendLine("  return data.value;");
        js.AppendLine("}");
        js.AppendLine();
        js.AppendLine("export async function callCredential(credentialApiName: string, operation: string, payload: unknown): Promise<unknown> {");
        js.AppendLine("  const res = await fetch(`/api/apps/${APP_SLUG}/callout`, {");
        js.AppendLine("    method: 'POST',");
        js.AppendLine("    headers: { 'Content-Type': 'application/json', 'Authorization': 'Bearer ' + (authToken() || '') },");
        js.AppendLine("    body: JSON.stringify({ credentialApiName, operation, payload }),");
        js.AppendLine("  });");
        js.AppendLine("  if (!res.ok) throw new Error('Callout failed (' + res.status + ')');");
        js.AppendLine("  return res.json();");
        js.AppendLine("}");
        js.AppendLine();
        js.AppendLine("// VB6 spells it CallCredential; the generated handlers call it bare.");
        js.AppendLine("export const CallCredential = callCredential;");
        js.AppendLine();
        js.AppendLine("type NavigateFn = (page: string) => void;");
        js.AppendLine("let navigateFn: NavigateFn | null = null;");
        js.AppendLine("export function registerNavigate(fn: NavigateFn): void { navigateFn = fn; }");
        js.AppendLine("export function navigateTo(page: string): void {");
        js.AppendLine("  if (navigateFn) navigateFn(page);");
        js.AppendLine("  else console.warn('navigateTo called before the app registered a page switcher: ' + page);");
        js.AppendLine("}");
        js.AppendLine();
        js.AppendLine("export function showMessage(message: string): void { window.alert(message); }");
        js.AppendLine();
        js.AppendLine("// The generated handlers call these names bare, so they live");
        js.AppendLine("// on globalThis as well as being exported (see runtime-globals.d.ts).");
        js.AppendLine("(globalThis as Record<string, unknown>).resolveData = resolveData;");
        js.AppendLine("(globalThis as Record<string, unknown>).navigateTo = navigateTo;");
        js.AppendLine("(globalThis as Record<string, unknown>).showMessage = showMessage;");
        js.AppendLine("(globalThis as Record<string, unknown>).callCredential = callCredential;");
        js.AppendLine("(globalThis as Record<string, unknown>).CallCredential = callCredential;");
        return js.ToString();
    }

    private static string EmitRuntimeGlobals() =>
        "// The generated handler files call these names bare; they are\n" +
        "// provided by src/runtime.ts and attached to globalThis there.\n" +
        "declare function resolveData(path: string): Promise<unknown>;\n" +
        "declare function navigateTo(page: string): void;\n" +
        "declare function showMessage(message: string): void;\n" +
        "declare function callCredential(credentialApiName: string, operation: string, payload: unknown): Promise<unknown>;\n" +
        "declare function CallCredential(credentialApiName: string, operation: string, payload: unknown): Promise<unknown>;\n";

    private static string EmitMainTsx() =>
        "import React from 'react';\n" +
        "import { createRoot } from 'react-dom/client';\n" +
        "import './runtime';\n" +
        "import { initAppToken } from './runtime';\n" +
        "import App from './App';\n" +
        "\n" +
        "// Fetch the per-app token first (falls back to the platform\n" +
        "// token when the fetch fails), then render the landing page.\n" +
        "initAppToken().finally(() => {\n" +
        "  createRoot(document.getElementById('root')!).render(\n" +
        "    <React.StrictMode>\n" +
        "      <App />\n" +
        "    </React.StrictMode>\n" +
        "  );\n" +
        "});\n";

    private static string EmitAppTsx(CssTypes.StudioApp app, Dictionary<string, string> pageNames)
    {
        var tsx = new StringBuilder();
        tsx.AppendLine("// App shell — generated from the App Studio design.");
        tsx.AppendLine("import { useEffect, useState } from 'react';");
        tsx.AppendLine("import { registerNavigate } from './runtime';");
        foreach (var page in app.Pages)
        {
            tsx.AppendLine($"import {pageNames[page.Name]} from './pages/{pageNames[page.Name]}';");
        }

        tsx.AppendLine();
        tsx.AppendLine("export default function App() {");
        var landing = app.Pages.FirstOrDefault(p => p.IsLandingPage) ?? app.Pages[0];
        tsx.AppendLine($"  const [page, setPage] = useState({JsonString(landing.Name)});");
        tsx.AppendLine("  useEffect(() => registerNavigate(setPage), []);");
        tsx.AppendLine();
        tsx.AppendLine("  switch (page) {");
        foreach (var page in app.Pages)
        {
            tsx.AppendLine($"    case {JsonString(page.Name)}:");
            tsx.AppendLine($"      return <{pageNames[page.Name]} />;");
        }

        tsx.AppendLine("    default:");
        tsx.AppendLine($"      return <{pageNames[landing.Name]} />;");
        tsx.AppendLine("  }");
        tsx.AppendLine("}");
        return tsx.ToString();
    }

    // ------------------------------------------------------------------
    // Pages
    // ------------------------------------------------------------------

    private static string EmitPageTsx(
        CssTypes.StudioPage page,
        CSharpTypes.StudioPageDesign csharpPage,
        IReadOnlyDictionary<string, string> handlerFileByKey,
        Dictionary<string, string> componentNames)
    {
        var tsx = new StringBuilder();
        var pageComponent = ToPascalCase(page.Name) + "Page";
        tsx.AppendLine($"// Page '{page.Name}' — generated from the App Studio design.");
        tsx.AppendLine("import { useEffect } from 'react';");

        var topLevel = page.Components.Where(c => c.ParentId is null).ToList();
        foreach (var component in topLevel)
        {
            tsx.AppendLine($"import {componentNames[page.Name + "|" + component.Id]} from '../components/{componentNames[page.Name + "|" + component.Id]}';");
        }

        // Page events: OnLoad then OnActivate when the page shows,
        // OnUnload when it is left — the VB6 form events. Only the
        // events this page actually has are imported: the handler file
        // may exist with declarations alone and export none of them.
        // (Page OnClick — a tap on the page background — is handled by
        // the static runtime only; the React tree leaves it out.)
        var pageKey = page.Name + "|__page__";
        var hasPageHandler = handlerFileByKey.TryGetValue(pageKey, out var pageHandlerFile);
        var baseName = TsTypes.TypeScriptConverter.HandlerBaseName(page.Name + "Page");
        var pageEvents = new List<string>();
        if (hasPageHandler && csharpPage.Events is not null)
        {
            foreach (var (kind, suffix) in new[]
                     {
                         (CSharpTypes.StudioPageEventKind.OnLoad, "Load"),
                         (CSharpTypes.StudioPageEventKind.OnActivate, "Activate"),
                         (CSharpTypes.StudioPageEventKind.OnUnload, "Unload"),
                     })
            {
                if (csharpPage.Events.TryGetValue(kind, out var code) && !string.IsNullOrWhiteSpace(code))
                {
                    pageEvents.Add(suffix);
                }
            }
        }

        if (pageEvents.Count > 0)
        {
            tsx.AppendLine($"import {{ {string.Join(", ", pageEvents.Select(e => $"handle{baseName}{e}"))} }} from '../../handlers/{pageHandlerFile![..^3]}';");
        }

        tsx.AppendLine();
        tsx.AppendLine($"export default function {pageComponent}() {{");
        if (pageEvents.Count > 0)
        {
            tsx.AppendLine("  useEffect(() => {");
            if (pageEvents.Contains("Load")) tsx.AppendLine($"    handle{baseName}Load();");
            if (pageEvents.Contains("Activate")) tsx.AppendLine($"    handle{baseName}Activate();");
            tsx.AppendLine("    return () => {");
            if (pageEvents.Contains("Unload")) tsx.AppendLine($"      handle{baseName}Unload();");
            tsx.AppendLine("    };");
            tsx.AppendLine("  }, []);");
            tsx.AppendLine();
        }

        var (width, height) = PageSize(page);
        tsx.AppendLine("  return (");
        tsx.Append($"    <div className=\"page-{Slug(page.Name)}\" style={{{{ position: 'relative', width: {width}, height: {height}, margin: '0 auto', background: '#fff' }}}}>\n");
        foreach (var component in topLevel)
        {
            tsx.Append(RenderComponentJsx(page, component, 6, componentNames));
        }

        tsx.AppendLine("    </div>");
        tsx.AppendLine("  );");
        tsx.AppendLine("}");
        return tsx.ToString();
    }

    /// <summary>Which page-event handlers the page actually has is read from the C# page design (see EmitPageTsx); the CSS page carries no events.</summary>
    private static string RenderComponentJsx(
        CssTypes.StudioPage page,
        CssTypes.StudioComponent component,
        int indent,
        Dictionary<string, string> componentNames)
    {
        var pad = new string(' ', indent);
        var name = componentNames[page.Name + "|" + component.Id];
        var children = page.Components.Where(c => c.ParentId == component.Id).ToList();
        if (children.Count == 0)
        {
            return $"{pad}<{name} />\n";
        }

        var jsx = new StringBuilder();
        jsx.AppendLine($"{pad}<{name}>");
        foreach (var child in children)
        {
            jsx.Append(RenderComponentJsx(page, child, indent + 2, componentNames));
        }

        jsx.AppendLine($"{pad}</{name}>");
        return jsx.ToString();
    }

    private static (string Width, string Height) PageSize(CssTypes.StudioPage page)
    {
        if (page.Layout is null)
        {
            return ("'100%'", "'auto'");
        }

        if (page.Layout == CssTypes.StudioLayout.Custom)
        {
            return (page.Width.ToString(), page.Height.ToString());
        }

        var (width, height) = CssTypes.StudioLayoutSizes.For(page.Layout.Value);
        return (width.ToString(), height.ToString());
    }

    // ------------------------------------------------------------------
    // Components
    // ------------------------------------------------------------------

    private static string EmitComponentTsx(
        CssTypes.StudioPage page,
        CssTypes.StudioComponent component,
        string componentName,
        IReadOnlyDictionary<string, string> handlerFileByKey,
        string cssFileName,
        string className)
    {
        var tsx = new StringBuilder();
        var name = componentName;
        var baseName = TsTypes.TypeScriptConverter.HandlerBaseName(component.Name);
        var key = page.Name + "|" + component.Name;
        var hasHandler = handlerFileByKey.TryGetValue(key, out var handlerFile);
        var events = component.Events ?? new Dictionary<string, string>();
        var bindings = component.Bindings ?? new Dictionary<string, string>();
        var props = component.Props ?? new Dictionary<string, string>();

        tsx.AppendLine($"// Component '{component.Name}' ({component.Type}) on page '{page.Name}' — generated from the App Studio design.");
        var needsState = component.Type is "list" or "table" || bindings.ContainsKey("text") || bindings.ContainsKey("src");
        var needsEffect = needsState || events.ContainsKey("OnLoad");
        if (needsState)
        {
            tsx.AppendLine("import { useEffect, useState } from 'react';");
        }
        else if (needsEffect)
        {
            tsx.AppendLine("import { useEffect } from 'react';");
        }

        tsx.AppendLine("import type { ReactNode } from 'react';");
        tsx.AppendLine($"import './{cssFileName}';");

        // Handler functions this component actually has, from its events
        // and bindings — only the ones the TypeScript converter emitted.
        // A click handler also exists when the component only navigates
        // (a targetPage with no OnClick code): the converter emits a
        // navigate-only handle<Name>Click for that.
        var hasClickHandler = hasHandler &&
            (events.ContainsKey("OnClick") ||
             (props.TryGetValue("targetPage", out var target) && !string.IsNullOrWhiteSpace(target)));
        var imports = new List<string>();
        if (hasHandler)
        {
            foreach (var (eventName, suffix) in EventSuffixes())
            {
                if (events.ContainsKey(eventName) || (eventName == "OnClick" && hasClickHandler))
                {
                    imports.Add($"handle{baseName}{suffix}");
                }
            }

            if (component.Type is "list" or "table" && bindings.ContainsKey("items"))
            {
                imports.Add($"load{baseName}Items");
            }

            // load<Data> is emitted only when the component has a
            // binding other than the list's items binding.
            var isList = component.Type is "list" or "table";
            if (bindings.Any(b => !(isList && b.Key == "items")))
            {
                imports.Add($"load{baseName}Data");
            }
        }

        if (imports.Count > 0)
        {
            tsx.AppendLine($"import {{ {string.Join(", ", imports.Distinct())} }} from '../../handlers/{handlerFile![..^3]}';");
        }

        tsx.AppendLine();
        tsx.AppendLine($"export default function {name}({{ children }}: {{ children?: ReactNode }}) {{");

        // Bound text / image source: resolve once when the component shows.
        if (bindings.TryGetValue("text", out _) && hasHandler)
        {
            tsx.AppendLine("  const [boundText, setBoundText] = useState<string>('');");
            tsx.AppendLine("  useEffect(() => {");
            tsx.AppendLine($"    load{baseName}Data().then((data) => setBoundText(String((data as Record<string, unknown>).text ?? ''))).catch(() => undefined);");
            tsx.AppendLine("  }, []);");
        }

        if (bindings.TryGetValue("src", out _) && hasHandler)
        {
            tsx.AppendLine("  const [boundSrc, setBoundSrc] = useState<string>('');");
            tsx.AppendLine("  useEffect(() => {");
            tsx.AppendLine($"    load{baseName}Data().then((data) => setBoundSrc(String((data as Record<string, unknown>).src ?? ''))).catch(() => undefined);");
            tsx.AppendLine("  }, []);");
        }

        if (component.Type is "list" or "table" && bindings.ContainsKey("items") && hasHandler)
        {
            tsx.AppendLine("  const [rows, setRows] = useState<unknown[]>([]);");
            tsx.AppendLine("  useEffect(() => {");
            tsx.AppendLine($"    load{baseName}Items().then(setRows).catch(() => setRows([]));");
            tsx.AppendLine("  }, []);");
        }

        if (events.ContainsKey("OnLoad") && hasHandler)
        {
            tsx.AppendLine("  useEffect(() => {");
            tsx.AppendLine($"    handle{baseName}Load();");
            tsx.AppendLine("  }, []);");
        }

        var label = props.TryGetValue("label", out var labelValue) ? labelValue
            : props.TryGetValue("text", out var textValue) ? textValue
            : component.Name;
        var labelExpr = bindings.ContainsKey("text") && hasHandler
            ? "boundText || " + JsonString(label)
            : JsonString(label);

        tsx.AppendLine("  return (");
        switch (component.Type)
        {
            case "button":
            case "menuitem":
                tsx.AppendLine($"    <button type=\"button\" className={JsonString(className)}{(hasClickHandler ? $" onClick={{() => handle{baseName}Click()}}" : string.Empty)}>{{{labelExpr}}}</button>");
                break;
            case "text":
                tsx.AppendLine($"    <div className={JsonString(className)}>{{{labelExpr}}}</div>");
                break;
            case "input":
                var placeholder = props.TryGetValue("placeholder", out var ph) ? ph : string.Empty;
                var changeProp = events.ContainsKey("OnChange") && hasHandler ? $" onChange={{() => handle{baseName}Change()}}" : string.Empty;
                var defaultValue = bindings.ContainsKey("text") && hasHandler ? " defaultValue={boundText}" : string.Empty;
                tsx.AppendLine($"    <input className={JsonString(className)} placeholder={JsonString(placeholder)}{defaultValue}{changeProp} />");
                break;
            case "list":
            case "table":
                // Rows come from the generated loader; without a handler
                // file (no items binding) the list is always empty.
                tsx.AppendLine($"    <div className={JsonString(className)}>");
                if (hasHandler && bindings.ContainsKey("items"))
                {
                    tsx.AppendLine("      {rows.length === 0 ? 'No data' : rows.map((row, i) => (");
                    tsx.AppendLine("        <div key={i}>{typeof row === 'object' ? JSON.stringify(row) : String(row)}</div>");
                    tsx.AppendLine("      ))}");
                }
                else
                {
                    tsx.AppendLine("      No data");
                }

                tsx.AppendLine("    </div>");
                break;
            case "image":
                var src = bindings.ContainsKey("src") && hasHandler
                    ? "boundSrc || " + JsonString(props.TryGetValue("src", out var srcValue) ? srcValue : string.Empty)
                    : JsonString(props.TryGetValue("src", out var srcValue2) ? srcValue2 : string.Empty);
                tsx.AppendLine($"    <img className={JsonString(className)} src={{{src}}} alt={JsonString(component.Name)} />");
                break;
            default:
                // Container, menubar, and anything else: a box that holds its children.
                tsx.AppendLine($"    <div className={JsonString(className)}>");
                tsx.AppendLine("      {children}");
                tsx.AppendLine("    </div>");
                break;
        }

        // Buttons and text never nest components in the designer, but a
        // container-style parent can hold children of any type — the
        // children render for the default (box) case above.
        tsx.AppendLine("  );");
        tsx.AppendLine("}");
        return tsx.ToString();
    }

    private static IEnumerable<(string Event, string Suffix)> EventSuffixes()
    {
        yield return ("OnClick", "Click");
        yield return ("OnLoad", "Load");
        yield return ("OnChange", "Change");
        yield return ("OnSubmit", "Submit");
        yield return ("OnFocus", "Focus");
        yield return ("OnBlur", "Blur");
    }

    // ------------------------------------------------------------------
    // Names
    // ------------------------------------------------------------------

    private static Dictionary<string, string> UniquePageNames(IReadOnlyList<CssTypes.StudioPage> pages)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var page in pages)
        {
            var baseName = ToPascalCase(page.Name) + "Page";
            var name = baseName;
            var count = 2;
            while (!used.Add(name))
            {
                name = baseName + count;
                count++;
            }

            result[page.Name] = name;
        }

        return result;
    }

    private static Dictionary<string, string> UniqueComponentNames(IReadOnlyList<CssTypes.StudioPage> pages)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var page in pages)
        {
            foreach (var component in page.Components)
            {
                var baseName = ToPascalCase(component.Name);
                var name = baseName;
                var count = 2;
                while (!used.Add(name))
                {
                    name = baseName + count;
                    count++;
                }

                result[page.Name + "|" + component.Id] = name;
            }
        }

        return result;
    }

    internal static string ToPascalCase(string name)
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
        if (result.Length == 0)
        {
            return "Component";
        }

        if (char.IsDigit(result[0]))
        {
            result = "_" + result;
        }

        return result;
    }

    private static string Slug(string value)
    {
        var builder = new StringBuilder(value.Length);
        var lastWasDash = true;
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
                lastWasDash = false;
            }
            else if (!lastWasDash)
            {
                builder.Append('-');
                lastWasDash = true;
            }
        }

        while (builder.Length > 0 && builder[^1] == '-')
        {
            builder.Length--;
        }

        return builder.ToString();
    }

    private static string JsonString(string value) =>
        JsonSerializer.Serialize(value);
}
