using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Platform.Modules.Identity;

/// <summary>
/// Login endpoints (Module 1). One URL, two steps, no tenant in the URL.
/// Every failure that could tell an attacker whether an email exists
/// answers with the same message: "Invalid email or password".
///
///   POST /api/login/step1   { email }             -> { nextStep: "password" }
///   POST /api/login/step2   { email, password }   -> { token, ... } or 401
///   POST /api/login/logout  Authorization: Bearer -> { revoked: true }
///   GET  /api/me           Authorization: Bearer -> { tenantId, userId, ... }
/// </summary>
public static class LoginEndpoints
{
    public static IEndpointRouteBuilder MapLoginEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var login = endpoints.MapGroup("/api/login");

        login.MapPost("/step1", async (Step1Request request, ILoginService loginService) =>
        {
            if (request is null || string.IsNullOrWhiteSpace(request.Email))
            {
                return Results.BadRequest(new { error = "Email is required." });
            }

            // The reply is the same for known and unknown emails by design.
            var methods = await loginService.GetSignInMethodsAsync(request.Email);
            return Results.Ok(new { nextStep = methods[0] });
        });

        login.MapPost("/step2", async (Step2Request request, ILoginService loginService) =>
        {
            if (request is null
                || string.IsNullOrWhiteSpace(request.Email)
                || string.IsNullOrWhiteSpace(request.Password))
            {
                return Results.BadRequest(new { error = "Email and password are required." });
            }

            var result = await loginService.AuthenticateAsync(request.Email, request.Password);
            if (result is null)
            {
                // Same answer for unknown email, wrong password and
                // disabled user: nothing here may leak which one it was.
                return Results.Json(
                    new { error = "Invalid email or password." },
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            if (result.MustChangePassword)
            {
                // The password was right, but it is still the temporary
                // password: the user must change it before signing in.
                // No token is issued.
                return Results.Json(
                    new { error = "Password change required. Change your password and sign in again.", mustChangePassword = true },
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            return Results.Ok(new
            {
                token = result.Token,
                tokenType = "Bearer",
                expiresInSeconds = (int)IPlatformTokenService.PlatformTokenLifetime.TotalSeconds,
                expiresAt = result.ExpiresAt,
                tenantId = result.TenantId,
                userId = result.UserId,
            });
        });

        login.MapPost("/change-password", async (ChangePasswordRequest request, ILoginService loginService) =>
        {
            if (request is null
                || string.IsNullOrWhiteSpace(request.Email)
                || string.IsNullOrWhiteSpace(request.CurrentPassword)
                || string.IsNullOrWhiteSpace(request.NewPassword))
            {
                return Results.BadRequest(new { error = "Email, current password and new password are required." });
            }

            bool changed;
            try
            {
                changed = await loginService.ChangePasswordAsync(request.Email, request.CurrentPassword, request.NewPassword);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            if (!changed)
            {
                return Results.Json(
                    new { error = "Invalid email or password." },
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            return Results.Ok(new { changed = true });
        });

        login.MapPost("/logout", async (HttpRequest httpRequest, ILoginService loginService) =>
        {
            var token = BearerToken(httpRequest);
            if (token is null || !await loginService.RevokeTokenAsync(token))
            {
                return Results.Unauthorized();
            }

            return Results.Ok(new { revoked = true });
        });

        endpoints.MapGet("/api/me", async (HttpRequest httpRequest, ILoginService loginService) =>
        {
            var token = BearerToken(httpRequest);
            if (token is null)
            {
                return Results.Unauthorized();
            }

            var claims = await loginService.ValidateTokenAsync(token);
            if (claims is null)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(new
            {
                tenantId = claims.TenantId,
                userId = claims.UserId,
                audience = claims.Audience,
                expiresAt = claims.ExpiresAt,
            });
        });

        return endpoints;
    }

    internal static string? BearerToken(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Authorization", out var values))
        {
            return null;
        }

        var header = values.ToString();
        const string prefix = "Bearer ";
        return header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? header[prefix.Length..].Trim()
            : null;
    }

    public sealed record Step1Request(string? Email);

    public sealed record Step2Request(string? Email, string? Password);

    public sealed record ChangePasswordRequest(string? Email, string? CurrentPassword, string? NewPassword);
}
