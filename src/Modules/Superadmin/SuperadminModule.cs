using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure.Modules;

namespace Platform.Modules.Superadmin;

/// <summary>
/// Superadmin — platform administration (built after the Modules 5–8
/// merge, discussed 2026-12-09). Not a numbered module from the plan:
/// it is cross-cutting, so it takes number 0 and must never be
/// confused with Module 9 (Named Devices, still to be planned).
/// It owns the platform tenant, the platform superadmin permission
/// set, tenant create/delete/list, and tenant superadmin password
/// resets. The "superadmin" and "manage_tenants" system permissions
/// live in the Security module (Module 4), because that is where
/// permission checks are decided.
/// </summary>
public sealed class SuperadminModule : IModule
{
    public int ModuleNumber => 0;
    public string Name => "Superadmin";
    public string Description => "Platform superadmin: platform tenant, tenant create/delete/list, tenant superadmin auto-create and password reset.";

    public void RegisterServices(IServiceCollection services)
    {
        services.AddSingleton<ISuperadminService, SuperadminService>();
    }
}
