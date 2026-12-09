using Platform.Infrastructure;
using PublishWorker;

// MuseEngine — Publish Worker. Runs the converter (Publish) as a
// background job, so a long publish never blocks the Platform API.
// It dequeues a saved app version, runs the publish steps
// (validate -> write files -> build -> flip live), and flips the live
// pointer only after the build finishes.

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddMuseEngineInfrastructure(builder.Configuration);

// Where published app folders live. Override with Publish:RootPath in
// appsettings.json (default: published-apps next to the worker).
var publishRoot = builder.Configuration["Publish:RootPath"]
    ?? Path.Combine(AppContext.BaseDirectory, "published-apps");

builder.Services.AddSingleton<PublishQueue>();
builder.Services.AddSingleton<ILivePointerStore>(new FileLivePointerStore(publishRoot));
builder.Services.AddSingleton<IAppBuilder, StructuralAppBuilder>();
builder.Services.AddSingleton<PublishPipeline>();
builder.Services.AddHostedService<PublishWorkerService>();

var host = builder.Build();
host.Run();
