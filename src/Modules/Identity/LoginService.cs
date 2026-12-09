using Npgsql;
using Platform.Infrastructure;

namespace Platform.Modules.Identity;

/// <summary>
/// The result of a successful login: a platform token and who it is for.
/// </summary>
public sealed record LoginResult(
    string Token,
    Guid TenantId,
    Guid UserId,
    DateTimeOffset ExpiresAt);

/// <summary>
/// Two-step login (Module 1, from the plan). One URL for all tenants;
/// the tenant comes from the signed-in user's email, never from the URL.
///
/// Step 1: the user types an email. <c>user_directory</c> maps that email
/// (case-folded) to exactly one tenant. The reply is the same whether the
/// email exists or not, so nobody can test which emails exist.
/// Step 2: the user types a password. It is checked for that tenant only.
/// A wrong password, an unknown email and a disabled user all get the
/// same answer — "Invalid email or password" — so the reply leaks nothing.
///
/// SSO is not built yet: <see cref="GetSignInMethodsAsync"/> only ever
/// reports password for now. When an SSO provider is added for a tenant
/// it will be listed here, and step 2 will offer it instead of a password.
/// </summary>
public interface ILoginService
{
    /// <summary>
    /// Step 1. Looks the email up (so the tenant is resolved), but the
    /// returned value never says whether the email was found.
    /// </summary>
    Task<IReadOnlyList<string>> GetSignInMethodsAsync(string email, CancellationToken cancellationToken = default);

    /// <summary>
    /// Step 2. Returns a <see cref="LoginResult"/> on success, or null
    /// when the email is unknown, the password is wrong, or the user is
    /// disabled. Callers must answer all three cases identically.
    /// </summary>
    Task<LoginResult?> AuthenticateAsync(string email, string password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks a token: signature, expiry, audience, and the revocation
    /// list. Returns the claims on success, or null when the token must
    /// not be trusted for any reason.
    /// </summary>
    Task<PlatformTokenClaims?> ValidateTokenAsync(string token, CancellationToken cancellationToken = default);

    /// <summary>Logout: revokes the token so it stops working before its 4 hours run out. Returns false when the token was not valid.</summary>
    Task<bool> RevokeTokenAsync(string token, CancellationToken cancellationToken = default);
}

public sealed class LoginService : ILoginService
{
    private readonly ITenantConnectionFactory connectionFactory;
    private readonly IPlatformTokenService tokenService;
    private readonly ITokenRevocationStore revocationStore;
    private readonly IAuditLogWriter auditLog;

    public LoginService(
        ITenantConnectionFactory connectionFactory,
        IPlatformTokenService tokenService,
        ITokenRevocationStore revocationStore,
        IAuditLogWriter auditLog)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(tokenService);
        ArgumentNullException.ThrowIfNull(revocationStore);
        ArgumentNullException.ThrowIfNull(auditLog);

        this.connectionFactory = connectionFactory;
        this.tokenService = tokenService;
        this.revocationStore = revocationStore;
        this.auditLog = auditLog;
    }

    public async Task<IReadOnlyList<string>> GetSignInMethodsAsync(
        string email,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);

        // The lookup happens (the tenant is resolved here, exactly as the
        // plan describes step 1), but the answer never depends on it.
        // Unknown, known and disabled emails all get the same reply.
        await using var connection = await connectionFactory.CreateAdminConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT tenant_id FROM user_directory WHERE email_normalized = $1",
            connection);
        command.Parameters.AddWithValue(PasswordHasher.NormalizeEmail(email));
        await command.ExecuteScalarAsync(cancellationToken);

        return ["password"];
    }

    public async Task<LoginResult?> AuthenticateAsync(
        string email,
        string password,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        var normalizedEmail = PasswordHasher.NormalizeEmail(email);

        // The tenant is not known yet, so the user row cannot be read
        // inside a tenant scope. Read the global directory first (no
        // RLS on that table), then read the user inside that tenant's
        // scope, where the RLS policy on users allows exactly that
        // tenant's rows. An unknown email never reaches the second step.
        Guid tenantId;
        Guid userId;
        await using (var connection = await connectionFactory.CreateAdminConnectionAsync(cancellationToken))
        {
            await using var lookup = new NpgsqlCommand(
                "SELECT tenant_id, user_id FROM user_directory WHERE email_normalized = $1",
                connection);
            lookup.Parameters.AddWithValue(normalizedEmail);
            await using var lookupReader = await lookup.ExecuteReaderAsync(cancellationToken);
            if (!await lookupReader.ReadAsync(cancellationToken))
            {
                // Unknown email: verify against the dummy hash so this
                // path costs about the same time as a real password
                // check, then fail exactly like a wrong password.
                PasswordHasher.Verify(password, PasswordHasher.DummyHash);
                return null;
            }

            tenantId = lookupReader.GetGuid(0);
            userId = lookupReader.GetGuid(1);
        }

        string passwordHash;
        string status;
        var tenant = new TenantContext(tenantId, userId, TenantContext.PlatformAudience);
        await using (var tenantConnection =
            await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken))
        {
            await using (var userQuery = new NpgsqlCommand(
                "SELECT password_hash, status FROM users WHERE id = $1",
                tenantConnection.Connection,
                tenantConnection.Transaction))
            {
                userQuery.Parameters.AddWithValue(userId);
                await using var userReader = await userQuery.ExecuteReaderAsync(cancellationToken);
                if (!await userReader.ReadAsync(cancellationToken))
                {
                    // Directory said the user exists, but there is no user
                    // row: the data is inconsistent. Fail closed, exactly
                    // like a wrong password, and say nothing about why.
                    PasswordHasher.Verify(password, PasswordHasher.DummyHash);
                    return null;
                }

                passwordHash = userReader.GetString(0);
                status = userReader.GetString(1);
            }

            // The reader must be closed before the transaction commits:
            // Npgsql refuses to commit while a command is in progress.
            await tenantConnection.CommitAsync(cancellationToken);
        }

        if (status != "active" || !PasswordHasher.Verify(password, passwordHash))
        {
            return null;
        }

        var token = tokenService.Issue(
            tenantId,
            userId,
            TenantContext.PlatformAudience,
            IPlatformTokenService.PlatformTokenLifetime);
        var claims = tokenService.Validate(token)!;

        // A successful login is written to the audit log, in the tenant's
        // own scope, so the RLS policy on audit_log can only ever accept
        // a row for this tenant.
        await using var auditConnection =
            await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);
        await auditLog.WriteAsync(
            auditConnection,
            userId,
            "user.login",
            "user",
            userId.ToString(),
            details: null,
            cancellationToken);
        await auditConnection.CommitAsync(cancellationToken);

        return new LoginResult(token, tenantId, userId, claims.ExpiresAt);
    }

    public async Task<PlatformTokenClaims?> ValidateTokenAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        var claims = tokenService.Validate(token);
        if (claims is null || claims.Audience != TenantContext.PlatformAudience)
        {
            return null;
        }

        if (await revocationStore.IsRevokedAsync(claims.TokenId, cancellationToken))
        {
            return null;
        }

        return claims;
    }

    public async Task<bool> RevokeTokenAsync(string token, CancellationToken cancellationToken = default)
    {
        var claims = tokenService.Validate(token);
        if (claims is null || claims.Audience != TenantContext.PlatformAudience)
        {
            return false;
        }

        await revocationStore.RevokeAsync(claims.TokenId, claims.ExpiresAt, cancellationToken);
        return true;
    }
}
