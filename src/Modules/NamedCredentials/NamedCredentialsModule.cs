using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure.Modules;

namespace Platform.Modules.NamedCredentials;

/// <summary>
/// Module 8 — Named Credentials (Phases 5 and 11 in the plan).
/// Like Salesforce Named Credentials and HTTP callout. Create one for
/// Uber, Deliveroo, Gmail and so on, save the OAuth settings, public key,
/// private key and secrets there, and call it in an app by its API id —
/// for example @credential.uber. It is also a table, non-deletable, with
/// the same security as the tenant object, and secrets are encrypted with
/// the tenant's data key and never reach the browser. Phase 1: skeleton.
/// </summary>
public sealed class NamedCredentialsModule : IModule
{
    public int ModuleNumber => 8;
    public string Name => "NamedCredentials";
    public string Description => "Named Credentials: reusable OAuth/API connections, called as @credential.<name>, secrets encrypted.";

    public void RegisterServices(IServiceCollection services)
    {
        // Phases 5 and 11 will register: credential storage (encrypted),
        // the callout gateway, and use from VB6-style code.
    }
}
