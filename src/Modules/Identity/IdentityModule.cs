using Microsoft.Extensions.DependencyInjection;
using Platform.Infrastructure.Modules;
using Platform.Infrastructure.Redis;

namespace Platform.Modules.Identity;

/// <summary>
/// Module 1 — Login / Tenant (Phase 2 in the plan).
/// One URL for all tenants. Login is two steps: the user types an email,
/// user_directory maps that email (case-folded) to exactly one tenant,
/// then the password is checked for that tenant. One email belongs to
/// one tenant only. A successful login returns a platform token that
/// lives 4 hours and carries tenant_id, user_id and audience "platform".
/// Logout revokes the token, so it stops working before its 4 hours
/// run out. The revocation list lives in Redis when Redis is configured,
/// and in memory (per process, local development only) when it is not.
/// </summary>
public sealed class IdentityModule : IModule
{
    public int ModuleNumber => 1;
    public string Name => "Identity";
    public string Description => "Login / Tenant: email -> tenant lookup, platform token (4 hours), token revocation.";

    public void RegisterServices(IServiceCollection services)
    {
        services.AddSingleton<TokenSigningKeyProvider>();
        services.AddSingleton<IPlatformTokenService, PlatformTokenService>();
        services.AddSingleton<ILoginService, LoginService>();

        // Revocation list: Redis when it is configured, in-memory when
        // it is not. The in-memory store forgets revocations on restart,
        // which is only acceptable for local development.
        services.AddSingleton<ITokenRevocationStore>(provider =>
        {
            var redisOptions = provider.GetRequiredService<RedisOptions>();
            return redisOptions.Enabled
                ? new RedisTokenRevocationStore(provider.GetRequiredService<IRedisCache>())
                : new InMemoryTokenRevocationStore();
        });
    }
}
