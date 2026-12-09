using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure.Modules;

namespace Platform.Modules.AppSwitcher;

/// <summary>
/// Module 7 — App Switcher (Phase 5 in the plan).
/// A single dropdown listing the tenant's published apps; clicking
/// one redirects to it. It first lands on the setup page. A landing
/// app can be set in User Management, so login can go straight to
/// that app.
/// </summary>
public sealed class AppSwitcherModule : IModule
{
    public int ModuleNumber => 7;
    public string Name => "AppSwitcher";
    public string Description => "App Switcher: dropdown of published apps, per-user landing app, setup page fallback.";

    public void RegisterServices(IServiceCollection services)
    {
        services.AddSingleton<IAppSwitcherStore, DbAppSwitcherStore>();
        services.AddSingleton<IAppSwitcherService, AppSwitcherService>();
    }
}
