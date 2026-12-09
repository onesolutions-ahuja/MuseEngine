using AppRunner;
using Platform.Infrastructure;

// MuseEngine — App Runner. Loads each published app's bundle, checks app
// tokens and permissions, and runs event handlers. Each app version loads
// into its own isolated load context; the old version is unloaded after
// a switch. Token lifetime is per app: the app's own lifetime when set
// (for example 1 day), otherwise the main platform token (4 hours).

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddMuseEngineInfrastructure(builder.Configuration);

builder.Services.AddSingleton<AppBundleStore>();
builder.Services.AddSingleton<AppBundleRegistry>();
builder.Services.AddHostedService<AppRunnerService>();

var host = builder.Build();
host.Run();
