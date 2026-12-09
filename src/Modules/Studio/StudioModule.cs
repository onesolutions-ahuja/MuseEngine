using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure.Modules;

namespace Platform.Modules.Studio;

/// <summary>
/// Module 3 — App Studio (Phase 8 in the plan).
/// VB6 concept with modern React components: drag and drop, nested
/// components, pages, a coding module, a property panel for X and Y.
/// Four layouts: mobile, desktop, tablet, custom — if a layout is
/// designed, load it, otherwise fit to the screen size.
/// Save stores a version (max 10, version 0 protected). Publish sends a
/// job to the Publish Worker and blocks broken links; Save never blocks.
/// Phase 1: skeleton.
/// </summary>
public sealed class StudioModule : IModule
{
    public int ModuleNumber => 3;
    public string Name => "Studio";
    public string Description => "App Studio: canvas, drag-drop, nesting, pages, menubar designer, code editor, Save (max 10 versions) and Publish.";

    public void RegisterServices(IServiceCollection services)
    {
        // Phase 8 will register: canvas, pages, version storage (max 10,
        // version 0 protected), live red-mark diagnostics, publish jobs.
    }
}
