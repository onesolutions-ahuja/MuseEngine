using System.Security.Cryptography;
using Platform.Infrastructure;
using Platform.Modules.Identity;

namespace Platform.Tests;

/// <summary>
/// The app token (Module 3, per-app lifetime), without a database:
/// issue and validate through the same signing shape as the platform
/// token, with its own expiry. The time seam (Validate with an
/// explicit "now") proves the lifetimes without waiting: an app token
/// issued for 24 hours is still valid after 5 hours, when the 4-hour
/// platform token is already dead.
/// </summary>
public sealed class AppTokenTests
{
    private static PlatformTokenService TokenService() =>
        new(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public void AppToken_IssuedFor24Hours_StillValidAfter5Hours_PlatformTokenIsNot()
    {
        var service = TokenService();
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var issuedAt = DateTimeOffset.UtcNow;

        var appToken = service.IssueAppToken(tenantId, userId, "till", TimeSpan.FromHours(24));
        var platformToken = service.Issue(tenantId, userId, TenantContext.PlatformAudience, IPlatformTokenService.PlatformTokenLifetime);

        var after5Hours = issuedAt.AddHours(5);
        var appClaims = service.ValidateAppToken(appToken, after5Hours);
        Assert.NotNull(appClaims);
        Assert.Equal("till", appClaims!.AppSlug);
        Assert.Equal(tenantId, appClaims.TenantId);
        Assert.Equal(userId, appClaims.UserId);
        Assert.Equal(issuedAt.AddHours(24), appClaims.ExpiresAt, TimeSpan.FromSeconds(5));

        Assert.Null(service.Validate(platformToken, after5Hours));
    }

    [Fact]
    public void AppToken_ExpiresAtItsOwnLifetime()
    {
        var service = TokenService();
        var issuedAt = DateTimeOffset.UtcNow;
        var token = service.IssueAppToken(Guid.NewGuid(), Guid.NewGuid(), "till", TimeSpan.FromHours(24));

        Assert.NotNull(service.ValidateAppToken(token, issuedAt.AddHours(23)));
        Assert.Null(service.ValidateAppToken(token, issuedAt.AddHours(25)));
    }

    [Fact]
    public void AppToken_PlatformTokenIsNotAnAppToken_AndViceVersa()
    {
        var service = TokenService();
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var appToken = service.IssueAppToken(tenantId, userId, "till", TimeSpan.FromHours(24));
        var platformToken = service.Issue(tenantId, userId, TenantContext.PlatformAudience, IPlatformTokenService.PlatformTokenLifetime);

        // An app token fails the platform check (wrong audience), and
        // a platform token fails the app check — the two cannot be
        // swapped, even though they share the signing key.
        Assert.Null(service.ValidateAppToken(platformToken));
        var platformClaims = service.Validate(appToken);
        Assert.NotNull(platformClaims);
        Assert.Equal(IPlatformTokenService.AppAudience, platformClaims!.Audience);
    }

    [Fact]
    public void AppToken_TamperedToken_IsRejected()
    {
        var service = TokenService();
        var token = service.IssueAppToken(Guid.NewGuid(), Guid.NewGuid(), "till", TimeSpan.FromHours(24));
        var tampered = token[..^2] + (token[^2] == 'A' ? 'B' : 'A') + token[^1];

        Assert.Null(service.ValidateAppToken(tampered));
    }

    [Fact]
    public void AppToken_ParentTokenId_RoundTrips()
    {
        var service = TokenService();
        var withParent = service.IssueAppToken(Guid.NewGuid(), Guid.NewGuid(), "till", TimeSpan.FromHours(24), parentTokenId: "parent-jti");
        var withoutParent = service.IssueAppToken(Guid.NewGuid(), Guid.NewGuid(), "till", TimeSpan.FromHours(24));

        Assert.Equal("parent-jti", service.ValidateAppToken(withParent)!.ParentTokenId);
        Assert.Null(service.ValidateAppToken(withoutParent)!.ParentTokenId);
    }

    [Fact]
    public void AppToken_BlankSlug_AndZeroLifetime_AreRefused()
    {
        var service = TokenService();

        Assert.Throws<ArgumentException>(() =>
            service.IssueAppToken(Guid.NewGuid(), Guid.NewGuid(), " ", TimeSpan.FromHours(24)));
        Assert.Throws<ArgumentException>(() =>
            service.IssueAppToken(Guid.NewGuid(), Guid.NewGuid(), "till", TimeSpan.Zero));
    }
}
