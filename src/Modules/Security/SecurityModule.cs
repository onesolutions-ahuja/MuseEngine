using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure.Modules;

namespace Platform.Modules.Security;

/// <summary>
/// Module 4 — Users, roles and permissions (Phase 3 in the plan).
/// Salesforce model minus sharing rules: profile-like base permission
/// set, extra permission sets, role tree, object and field permissions.
/// Every object and every field has its own permission. All records are
/// visible for now; sharing rules can be added later. Permissions are
/// checked in the data layer, not in UI code. Phase 1: skeleton.
/// </summary>
public sealed class SecurityModule : IModule
{
    public int ModuleNumber => 4;
    public string Name => "Security";
    public string Description => "Users, roles, permission sets, object and field permissions. No sharing rules.";

    public void RegisterServices(IServiceCollection services)
    {
        // Phase 3 will register: users, role tree, permission sets and
        // assignments, object/field/app permissions, effective-permission cache.
    }
}
