using Platform.Infrastructure;
using PublishWorker;

// MuseEngine — Publish Worker. Runs the converter (Publish) as a
// background job, so a long publish never blocks the Platform API.
// Phase 1: skeleton only. It starts, logs that it is ready, and waits.
// The publish queue and the six converter parts (Page Converter, Data
// Resolver, Code Runner, Data Connector, App Runner, Publisher) arrive
// in Phase 9.

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddMuseEngineInfrastructure(builder.Configuration);
builder.Services.AddHostedService<PublishWorkerService>();

var host = builder.Build();
host.Run();
