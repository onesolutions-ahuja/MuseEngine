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
/// the tenant's data key and never reach the browser.
/// <para/>
/// The gateway's HttpClient never follows redirects: a redirect could
/// point at a private address the first SSRF check never saw. Its
/// timeouts and reply caps live in the gateway itself, not in the
/// client, so a test can still use a short fake handler.
/// </summary>
public sealed class NamedCredentialsModule : IModule
{
    public int ModuleNumber => 8;
    public string Name => "NamedCredentials";
    public string Description => "Named Credentials: reusable OAuth/API connections, called as @credential.<name>, secrets encrypted.";

    public void RegisterServices(IServiceCollection services)
    {
        services.AddSingleton<ICredentialStore, DbCredentialStore>();
        services.AddSingleton<ICredentialEncryption, AesGcmCredentialEncryption>();
        services.AddSingleton<ICredentialService, CredentialService>();
        services.AddHttpClient<ICalloutGateway, CalloutGateway>(client =>
        {
            // No redirects, ever: see the class comment above. The
            // gateway caps time and reply size per call instead.
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
        });
    }
}
