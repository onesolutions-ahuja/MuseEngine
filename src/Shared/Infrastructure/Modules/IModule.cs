using Microsoft.Extensions.DependencyInjection;

namespace Platform.Infrastructure.Modules;

/// <summary>
/// One platform module (Modules 1–8). Each module is its own project and
/// registers its own services here, so the Platform API host stays thin
/// and a module can later be split into its own service without a redesign.
/// Phase 1: the modules are skeletons — RegisterServices records what the
/// phase that builds the module will add, and registers nothing yet.
/// </summary>
public interface IModule
{
    /// <summary>Module number from the plan (1–8).</summary>
    int ModuleNumber { get; }

    /// <summary>Module name, for example "Identity".</summary>
    string Name { get; }

    /// <summary>What this module will own when its phase is built.</summary>
    string Description { get; }

    void RegisterServices(IServiceCollection services);
}
