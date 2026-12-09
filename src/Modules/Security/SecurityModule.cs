using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure.Modules;
using Platform.Infrastructure.Redis;

namespace Platform.Modules.Security;

/// <summary>
/// Module 4 — Users, roles and permissions (Phase 3 in the plan).
/// Salesforce model minus sharing rules: profile-like base permission
/// set, extra permission sets, role tree, object and field permissions.
/// Every object and every field has its own permission. All records are
/// visible for now; sharing rules can be added later. Permissions are
/// checked in the data layer, not in UI code. The effective-permission
/// cache key includes the tenant's permission version, so edits take
/// effect at once; Redis when configured, in-memory for local dev.
/// </summary>
public sealed class SecurityModule : IModule
{
    public int ModuleNumber => 4;
    public string Name => "Security";
    public string Description => "Users, roles, permission sets, object and field permissions. No sharing rules.";

    public void RegisterServices(IServiceCollection services)
    {
        services.AddSingleton<IPermissionStore, DbPermissionStore>();
        services.AddSingleton<IEffectivePermissionCache>(provider =>
            new EffectivePermissionCache(provider.GetRequiredService<IRedisCache>()));
        services.AddSingleton<IPermissionService, PermissionService>();
    }
}
