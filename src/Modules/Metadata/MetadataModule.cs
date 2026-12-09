using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure.Modules;

namespace Platform.Modules.Metadata;

/// <summary>
/// Module 2 — Object Manager (Phase 4 in the plan).
/// Same as Salesforce: field types, field sets, every object and field
/// has its own API name, auto-created from the label and then locked.
/// A field cannot be deleted and its API name cannot be changed while
/// any app uses it — not even an old saved version. Custom object data
/// lives in one shared records table, values in JSONB keyed by a fixed
/// field id (f_17), with a typed index table for searchable, unique
/// and lookup fields.
/// </summary>
public sealed class MetadataModule : IModule
{
    public int ModuleNumber => 2;
    public string Name => "Metadata";
    public string Description => "Object Manager: objects, fields, field types, field sets, auto API names, unsafe-delete lock.";

    public void RegisterServices(IServiceCollection services)
    {
        services.AddSingleton<IMetadataStore, DbMetadataStore>();
        services.AddSingleton<IMetadataService, MetadataService>();
    }
}
