using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Platform.Infrastructure;

namespace Platform.Modules.Identity;

/// <summary>
/// The platform token (Module 1, from the plan): 4 hours, signed, carrying
/// tenant_id, user_id and audience. It is a plain HMAC-SHA256 token, built
/// from .NET primitives — no JWT package, no extra dependency. Format:
/// <c>base64url(payload-json).base64url(HMAC-SHA256(signing-key, payload))</c>
/// The payload is readable by design (it is not encrypted); the signature
/// is what makes it trustworthy, and only the server holds the key.
///
/// The signing key comes from the environment variable
/// <c>MUSEENGINE_TOKEN_SIGNING_KEY</c> or configuration
/// <c>Security:TokenSigningKey</c> (at least 32 characters). If neither is
/// set, a random key is generated once per process and tokens stop working
/// when the process restarts — loud, development-only behaviour, the same
/// rule as the local-dev key vault. Never ship a real key in a file.
/// </summary>
public sealed record PlatformTokenClaims(
    Guid TenantId,
    Guid UserId,
    string Audience,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    string TokenId);

public sealed class TokenSigningKeyProvider
{
    public const string EnvironmentVariable = "MUSEENGINE_TOKEN_SIGNING_KEY";

    private readonly byte[] key;
    private readonly bool isDevelopmentFallback;

    public TokenSigningKeyProvider(IConfiguration configuration)
    {
        var configured = Environment.GetEnvironmentVariable(EnvironmentVariable)
            ?? configuration["Security:TokenSigningKey"];

        if (!string.IsNullOrWhiteSpace(configured) && configured.Length >= 32)
        {
            key = Encoding.UTF8.GetBytes(configured);
            isDevelopmentFallback = false;
        }
        else
        {
            // Development fallback: a fresh random key per process.
            // Tokens issued by this process cannot be validated after a
            // restart, which is exactly the behaviour you want to notice.
            key = RandomNumberGenerator.GetBytes(32);
            isDevelopmentFallback = true;
        }
    }

    /// <summary>True when no signing key was configured and a throwaway per-process key is in use.</summary>
    public bool IsDevelopmentFallback => isDevelopmentFallback;

    public byte[] GetKey() => key;
}

public interface IPlatformTokenService
{
    /// <summary>Platform tokens live 4 hours (from the plan).</summary>
    public static readonly TimeSpan PlatformTokenLifetime = TimeSpan.FromHours(4);

    string Issue(Guid tenantId, Guid userId, string audience, TimeSpan lifetime);
    PlatformTokenClaims? Validate(string token);
}

public sealed class PlatformTokenService : IPlatformTokenService
{
    private readonly byte[] signingKey;

    public PlatformTokenService(byte[] signingKey)
    {
        ArgumentNullException.ThrowIfNull(signingKey);
        if (signingKey.Length < 32)
        {
            throw new ArgumentException(
                "The token signing key must be at least 32 bytes long.",
                nameof(signingKey));
        }

        this.signingKey = signingKey;
    }

    public PlatformTokenService(TokenSigningKeyProvider keyProvider)
        : this(keyProvider.GetKey())
    {
    }

    public string Issue(Guid tenantId, Guid userId, string audience, TimeSpan lifetime)
    {
        var now = DateTimeOffset.UtcNow;
        var claims = new PlatformTokenClaims(
            tenantId,
            userId,
            audience,
            now,
            now.Add(lifetime),
            Guid.NewGuid().ToString("N"));

        var payload = JsonSerializer.Serialize(new
        {
            tid = claims.TenantId,
            uid = claims.UserId,
            aud = claims.Audience,
            iat = claims.IssuedAt.ToUnixTimeSeconds(),
            exp = claims.ExpiresAt.ToUnixTimeSeconds(),
            jti = claims.TokenId,
        });
        var payloadBytes = Encoding.UTF8.GetBytes(payload);

        using var hmac = new HMACSHA256(signingKey);
        var signature = hmac.ComputeHash(payloadBytes);

        return Base64UrlEncode(payloadBytes) + "." + Base64UrlEncode(signature);
    }

    public PlatformTokenClaims? Validate(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var parts = token.Split('.');
        if (parts.Length != 2)
        {
            return null;
        }

        byte[] payloadBytes;
        byte[] signature;
        try
        {
            payloadBytes = Base64UrlDecode(parts[0]);
            signature = Base64UrlDecode(parts[1]);
        }
        catch (FormatException)
        {
            return null;
        }

        using var hmac = new HMACSHA256(signingKey);
        var expected = hmac.ComputeHash(payloadBytes);
        if (!CryptographicOperations.FixedTimeEquals(expected, signature))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payloadBytes);
        }
        catch (JsonException)
        {
            return null;
        }

        using var _ = document;
        var root = document.RootElement;
        var audience = root.TryGetProperty("aud", out var audienceElement)
            ? audienceElement.GetString()
            : null;
        var tokenId = root.TryGetProperty("jti", out var tokenIdElement)
            ? tokenIdElement.GetString()
            : null;
        if (!root.TryGetProperty("tid", out var tenantIdElement)
            || !root.TryGetProperty("uid", out var userIdElement)
            || !root.TryGetProperty("iat", out var issuedAtElement)
            || !root.TryGetProperty("exp", out var expiresAtElement)
            || !Guid.TryParse(tenantIdElement.GetString(), out var tenantId)
            || !Guid.TryParse(userIdElement.GetString(), out var userId)
            || string.IsNullOrEmpty(audience)
            || string.IsNullOrEmpty(tokenId)
            || !issuedAtElement.TryGetInt64(out var issuedAtSeconds)
            || !expiresAtElement.TryGetInt64(out var expiresAtSeconds))
        {
            return null;
        }

        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(expiresAtSeconds);
        if (expiresAt <= DateTimeOffset.UtcNow)
        {
            return null;
        }

        return new PlatformTokenClaims(
            tenantId,
            userId,
            audience,
            DateTimeOffset.FromUnixTimeSeconds(issuedAtSeconds),
            expiresAt,
            tokenId);
    }

    internal static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] Base64UrlDecode(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        switch (base64.Length % 4)
        {
            case 2: base64 += "=="; break;
            case 3: base64 += "="; break;
            case 0: break;
            default: throw new FormatException("Invalid base64url value.");
        }

        return Convert.FromBase64String(base64);
    }
}
