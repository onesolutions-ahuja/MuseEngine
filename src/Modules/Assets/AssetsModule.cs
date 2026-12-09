using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure.Modules;

namespace Platform.Modules.Assets;

/// <summary>
/// Assets library: where the files the builder and published apps use
/// live (migration 011). One row per file in a tenant, bytes on disk
/// under the assets root; the builder uses /api/assets/{id}.
/// <para/>
/// This is a supporting service, not one of the twelve numbered
/// modules in Vishal's list — so it takes number 13, where it can
/// never collide with Named Devices (9), Schedule Task List (10),
/// Records (11) or Data Loader (12) when those are built.
/// </summary>
public sealed class AssetsModule : IModule
{
    public int ModuleNumber => 13;
    public string Name => "Assets";
    public string Description => "Assets library: upload, list, serve and delete a tenant's files; the builder uses /api/assets/{id}.";

    public void RegisterServices(IServiceCollection services)
    {
        // The library's rows and its file handling. Services are
        // singletons, like every other module: they hold no
        // per-request state, only factories and the store.
        services.AddSingleton<IAssetsStore, DbAssetsStore>();
        services.AddSingleton<IAssetsService, AssetsService>();
    }
}
