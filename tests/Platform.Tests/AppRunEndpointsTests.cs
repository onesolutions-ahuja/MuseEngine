using System.Text;
using Microsoft.AspNetCore.Http;
using Platform.Api;
using Platform.Infrastructure;
using Platform.Modules.Identity;

namespace Platform.Tests;

/// <summary>
/// The /api/apps/{slug}/run caller check: a platform token (the main
/// login) or a per-app token (audience "app", with its app_slug) is
/// accepted; anything else is refused. The token check itself lives in
/// the login service — this tests that the endpoint uses it, and that
/// the app token carries the app it is for.
///
/// No database is needed here: the fake login service checks signatures
/// only (the real one also checks revocation, which needs the database).
/// </summary>
public sealed class AppRunEndpointsTests
{
    private static readonly byte[] SigningKey =
        Encoding.UTF8.GetBytes("test-signing-key-that-is-long-enough-123456");

    private sealed class FakeLoginService : ILoginService
    {
        private readonly IPlatformTokenService tokens;

        public FakeLoginService(IPlatformTokenService tokens) => this.tokens = tokens;

        public Task<PlatformTokenClaims?> ValidateTokenAsync(string token, CancellationToken cancellationToken = default)
        {
            var claims = tokens.Validate(token);
            return Task.FromResult(claims is not null && claims.Audience == TenantContext.PlatformAudience ? claims : null);
        }

        public Task<AppTokenClaims?> ValidateAppTokenAsync(string token, CancellationToken cancellationToken = default) =>
            Task.FromResult(tokens.ValidateAppToken(token));

        public Task<IReadOnlyList<string>> GetSignInMethodsAsync(string email, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<LoginResult?> AuthenticateAsync(string email, string password, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<bool> ChangePasswordAsync(string email, string currentPassword, string newPassword, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<bool> RevokeTokenAsync(string token, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }

    private static HttpRequest RequestWithToken(string? token)
    {
        var context = new DefaultHttpContext();
        if (token is not null)
        {
            context.Request.Headers["Authorization"] = "Bearer " + token;
        }

        return context.Request;
    }

    [Fact]
    public async Task Authenticate_Accepts_A_Platform_Token()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var tokens = new PlatformTokenService(SigningKey);
        var token = tokens.Issue(tenantId, userId, TenantContext.PlatformAudience, TimeSpan.FromHours(4));

        var caller = await AppRunEndpoints.AuthenticateAsync(RequestWithToken(token), new FakeLoginService(tokens));

        Assert.NotNull(caller);
        Assert.Equal(tenantId, caller!.TenantId);
        Assert.Equal(userId, caller.UserId);
        Assert.Equal(TenantContext.PlatformAudience, caller.Audience);
        Assert.Null(caller.AppSlug);
    }

    [Fact]
    public async Task Authenticate_Accepts_An_App_Token_With_Its_App()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var tokens = new PlatformTokenService(SigningKey);
        var token = tokens.IssueAppToken(tenantId, userId, "till", TimeSpan.FromDays(1));

        var caller = await AppRunEndpoints.AuthenticateAsync(RequestWithToken(token), new FakeLoginService(tokens));

        Assert.NotNull(caller);
        Assert.Equal(tenantId, caller!.TenantId);
        Assert.Equal(userId, caller.UserId);
        Assert.Equal(AppRunEndpoints.AppAudience, caller.Audience);
        Assert.Equal("till", caller.AppSlug);
    }

    [Fact]
    public async Task Authenticate_Rejects_A_Token_Signed_With_Another_Key()
    {
        var tokens = new PlatformTokenService(SigningKey);
        var otherKey = new PlatformTokenService(Encoding.UTF8.GetBytes("a-different-signing-key-that-is-long-enough"));
        var token = otherKey.Issue(Guid.NewGuid(), Guid.NewGuid(), TenantContext.PlatformAudience, TimeSpan.FromHours(4));

        var caller = await AppRunEndpoints.AuthenticateAsync(RequestWithToken(token), new FakeLoginService(tokens));

        Assert.Null(caller);
    }

    [Fact]
    public async Task Authenticate_Rejects_An_Expired_App_Token()
    {
        var tokens = new PlatformTokenService(SigningKey);
        // Issued with a 1-second lifetime, then allowed to expire:
        // IssueAppToken refuses a zero or negative lifetime, so an
        // already-expired token cannot be issued directly.
        var token = tokens.IssueAppToken(Guid.NewGuid(), Guid.NewGuid(), "till", TimeSpan.FromSeconds(1));
        await Task.Delay(TimeSpan.FromSeconds(2));

        var caller = await AppRunEndpoints.AuthenticateAsync(RequestWithToken(token), new FakeLoginService(tokens));

        Assert.Null(caller);
    }

    [Fact]
    public async Task Authenticate_Rejects_Missing_And_Garbage_Tokens()
    {
        var tokens = new PlatformTokenService(SigningKey);
        var login = new FakeLoginService(tokens);

        Assert.Null(await AppRunEndpoints.AuthenticateAsync(RequestWithToken(null), login));
        Assert.Null(await AppRunEndpoints.AuthenticateAsync(RequestWithToken("not-a-token"), login));
        Assert.Null(await AppRunEndpoints.AuthenticateAsync(RequestWithToken("Bearer"), login));
    }
}
