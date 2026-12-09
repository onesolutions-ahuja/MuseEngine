using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure.Modules;

namespace Platform.Modules.Store;

/// <summary>
/// Module 5 — App Store (Phase 12 in the plan).
/// A platform developer can Publish Global, listing an app on the Store.
/// Installing does two things: (1) the published version, upserting the
/// required data and never deleting anything; (2) an editable copy the
/// tenant can change and republish. Version 0 is protected and never
/// deleted; edited versions are 1–10, and version 11 deletes version 1.
/// No global updates are pushed to a tenant's edited copy. Phase 1: skeleton.
/// </summary>
public sealed class StoreModule : IModule
{
    public int ModuleNumber => 5;
    public string Name => "Store";
    public string Description => "App Store: Publish Global, install (upsert, never delete), editable copy, versions 0-10.";

    public void RegisterServices(IServiceCollection services)
    {
        // Phase 12 will register: package format, Publish Global, install
        // (upsert + editable copy as version 0), version protection.
    }
}
