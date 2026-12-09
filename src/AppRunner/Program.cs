using AppRunner;
using Platform.Infrastructure;

// MuseEngine — App Runner. Loads each published app's compiled backend,
// checks app tokens and permissions, and runs event handlers. Each app
// version loads into its own isolated load context; the old version is
// unloaded after a switch. Phase 1: skeleton only — it starts and waits.
// Loading compiled app bundles arrives in Phase 9.

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddMuseEngineInfrastructure(builder.Configuration);
builder.Services.AddHostedService<AppRunnerService>();

var host = builder.Build();
host.Run();
