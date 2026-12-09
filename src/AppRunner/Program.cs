using Platform.Infrastructure;

namespace AppRunner;

// MuseEngine — App Runner. Loads each published app's bundle, checks app
// tokens and permissions, and runs event handlers. Each app version loads
// into its own isolated load context; the old version is unloaded after
// a switch. Token lifetime is per app: the app's own lifetime when set
// (for example 1 day), otherwise the main platform token (4 hours).
//
// Explicit Program class in the AppRunner namespace, not top-level
// statements. Top-level statements would put a Program class in the
// global namespace, which collides (CS0433) with Platform.Api's Program
// in the test project, which references both assemblies.
public static class Program
{
    public static void Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);

        builder.Services.AddMuseEngineInfrastructure(builder.Configuration);

        builder.Services.AddSingleton<AppBundleStore>();
        builder.Services.AddSingleton<AppBundleRegistry>();
        builder.Services.AddHostedService<AppRunnerService>();

        var host = builder.Build();
        host.Run();
    }
}
