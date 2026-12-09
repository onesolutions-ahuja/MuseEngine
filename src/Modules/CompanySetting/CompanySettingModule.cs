using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure.Modules;

namespace Platform.Modules.CompanySetting;

/// <summary>
/// Module 6 — Company Setting.
/// Just a table, like an object, non-deletable. Basics: tenant name,
/// tenant id, tax number. The user can add as many fields as they want
/// and call them in App Studio as @tenant.newfield. The tenant object
/// is created by the service on first use: one objects row per tenant,
/// one record in the shared records table, with the company name
/// mirrored in the global tenants table.
/// </summary>
public sealed class CompanySettingModule : IModule
{
    public int ModuleNumber => 6;
    public string Name => "CompanySetting";
    public string Description => "Company Setting: the @tenant system object, non-deletable, custom fields allowed.";

    public void RegisterServices(IServiceCollection services)
    {
        // The tenant system object, its fields and its single record.
        // Services are singletons, like every other module: they hold
        // no per-request state, only factories and stores.
        services.AddSingleton<ICompanySettingService, CompanySettingService>();
    }
}
