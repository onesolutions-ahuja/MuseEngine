using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure.Modules;

namespace Platform.Modules.CompanySetting;

/// <summary>
/// Module 6 — Company Setting (Phase 5 in the plan).
/// Just a table, like an object, non-deletable. Basics: tenant name,
/// tenant id, tax number. The user can add as many fields as they want
/// and call them in App Studio as @tenant.newfield. Phase 1: skeleton.
/// </summary>
public sealed class CompanySettingModule : IModule
{
    public int ModuleNumber => 6;
    public string Name => "CompanySetting";
    public string Description => "Company Setting: the @tenant system object, non-deletable, custom fields allowed.";

    public void RegisterServices(IServiceCollection services)
    {
        // Phase 5 will register: the tenant system object and its fields.
    }
}
