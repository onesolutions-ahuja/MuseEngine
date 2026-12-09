using Microsoft.Extensions.DependencyInjection;
using Platform.DataResolver;
using Platform.Infrastructure.Modules;
using Platform.Modules.Studio.Converter.CSharp;

namespace Platform.Modules.Studio;

/// <summary>
/// Module 3 — App Studio (Phase 8 in the plan).
/// VB6 concept with modern React components: drag and drop, nested
/// components, pages, a coding module, a property panel for X and Y.
/// Four layouts: mobile, desktop, tablet, custom — if a layout is
/// designed, load it, otherwise fit to the screen size.
/// Save stores a version (version 0 protected, plus 10 edited versions). Publish sends a
/// job to the Publish Worker and blocks broken links; Save never blocks.
/// The Data Resolver is registered here too: it is the shared @ path
/// service (tenant and credential roots first, then the Object
/// Manager), and Studio is its first caller.
/// </summary>
public sealed class StudioModule : IModule
{
    public int ModuleNumber => 3;
    public string Name => "Studio";
    public string Description => "App Studio: canvas, drag-drop, nesting, pages, menubar designer, code editor, Save (version 0 protected, 10 edited versions) and Publish.";

    public void RegisterServices(IServiceCollection services)
    {
        // Data Resolver: @ paths into checked paths, values and list
        // queries. Reserved roots first (@tenant, @credential), then
        // the Object Manager, with object and field permissions.
        // Fully qualified: the simple name DataResolver would resolve
        // to the Platform.DataResolver namespace (CS0118), not the class.
        services.AddSingleton<IDataResolver, global::Platform.DataResolver.DataResolver>();

        // App Studio backend: apps, versions (version 0 protected,
        // 10 edited versions), publish jobs, landing page and per-app token
        // lifetime, app custom permissions. Endpoints are mapped in
        // Backend/StudioEndpoints.cs (see MERGE-NOTES.md for the
        // one-line Program.cs wiring).
        services.AddSingleton<StudioDesignValidator>();
        services.AddSingleton<IStudioStore, DbStudioStore>();
        services.AddSingleton<IStudioService, StudioService>();

        // C# converter: the design-to-C# step of Publish. It takes its
        // event-code translator as a delegate at the call site (see
        // StudioCodeTranslator.Translate, wired to
        // VbCodeCompiler.CompileEventHandler), so the converter itself
        // never depends on the compiler directly.
        services.AddSingleton<CSharpConverter>();

        // Publish builder: design -> the published app's files (CSS,
        // TypeScript handlers, C#, and the static runtime). The
        // in-process publisher in Platform.Api uses this; it is the
        // only publisher — the standalone Publish Worker is gone.
        services.AddSingleton<StudioPublishBuilder>();
    }
}
