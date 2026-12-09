using Npgsql;
using Platform.Infrastructure;

namespace Platform.Modules.Identity;

/// <summary>
/// The result of a successful login: a platform token and who it is for.
/// <see cref="MustChangePassword"/> is true when the user still has a
/// temporary password: no token is issued in that case, and
/// the caller must send the user to change the password first.
/// </summary>
public sealed record LoginResult(
    string Token,
    Guid TenantId,
    Guid UserId,
    DateTimeOffset ExpiresAt,
    bool MustChangePassword = false);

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

    /// <summary>
    /// Checks an app token: signature, audience "app", and its own
    /// expiry (up to 1 week, longer than the 4-hour platform token).
    /// Also refuses it when the platform token it was issued from has
    /// been revoked (logout), so an app token does not outlive a
    /// logout. Returns the claims on success, or null when the token
    /// must not be trusted for any reason.
    /// </summary>
    Task<AppTokenClaims?> ValidateAppTokenAsync(string token, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes a password, using the email and the current password
    /// (no token needed, so a user with a temporary password can use
    /// it). Returns false when the email is unknown or the current
    /// password is wrong — exactly like a failed login, so the reply
    /// leaks nothing. A changed password clears must_change_password.
    /// </summary>
    Task<bool> ChangePasswordAsync(string email, string currentPassword, string newPassword, CancellationToken cancellationToken = default);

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
        bool mustChangePassword;
        var tenant = new TenantContext(tenantId, userId, TenantContext.PlatformAudience);
        await using (var tenantConnection =
            await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken))
        {
            await using (var userQuery = new NpgsqlCommand(
                "SELECT password_hash, status, must_change_password FROM users WHERE id = $1",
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
                mustChangePassword = userReader.GetBoolean(2);
            }

            // The reader must be closed before the transaction commits:
            // Npgsql refuses to commit while a command is in progress.
            await tenantConnection.CommitAsync(cancellationToken);
        }

        if (status != "active" || !PasswordHasher.Verify(password, passwordHash))
        {
            return null;
        }

        if (mustChangePassword)
        {
            // A temporary password must be changed before
            // the user may sign in: no token is issued. The caller
            // answers with "Password change required" and the user
            // changes it through ChangePasswordAsync, which needs no
            // token. The flag is read here, after the password was
            // verified, so an attacker cannot probe for it.
            return new LoginResult("", tenantId, userId, DateTimeOffset.UtcNow, MustChangePassword: true);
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

    public async Task<bool> ChangePasswordAsync(
        string email,
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentPassword);
        ArgumentException.ThrowIfNullOrWhiteSpace(newPassword);
        if (newPassword.Length < PasswordHasher.MinimumLength)
        {
            throw new ArgumentException(
                $"The new password must be at least {PasswordHasher.MinimumLength} characters long.",
                nameof(newPassword));
        }

        var normalizedEmail = PasswordHasher.NormalizeEmail(email);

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
                PasswordHasher.Verify(currentPassword, PasswordHasher.DummyHash);
                return false;
            }

            tenantId = lookupReader.GetGuid(0);
            userId = lookupReader.GetGuid(1);
        }

        var tenant = new TenantContext(tenantId, userId, TenantContext.PlatformAudience);
        await using var tenantConnection =
            await connectionFactory.CreateTenantConnectionAsync(tenant, cancellationToken);

        string passwordHash;
        await using (var userQuery = new NpgsqlCommand(
            "SELECT password_hash FROM users WHERE id = $1",
            tenantConnection.Connection,
            tenantConnection.Transaction))
        {
            userQuery.Parameters.AddWithValue(userId);
            var value = await userQuery.ExecuteScalarAsync(cancellationToken);
            if (value is not string hash)
            {
                PasswordHasher.Verify(currentPassword, PasswordHasher.DummyHash);
                return false;
            }

            passwordHash = hash;
        }

        if (!PasswordHasher.Verify(currentPassword, passwordHash))
        {
            return false;
        }

        if (PasswordHasher.Verify(newPassword, passwordHash))
        {
            throw new ArgumentException(
                "The new password must be different from the current password.",
                nameof(newPassword));
        }

        await using (var update = new NpgsqlCommand(
            "UPDATE users SET password_hash = $1, must_change_password = false, updated_at = now() WHERE id = $2",
            tenantConnection.Connection,
            tenantConnection.Transaction))
        {
            update.Parameters.AddWithValue(PasswordHasher.Hash(newPassword));
            update.Parameters.AddWithValue(userId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await auditLog.WriteAsync(
            tenantConnection,
            userId,
            "user.password.change",
            "user",
            userId.ToString(),
            details: null,
            cancellationToken);
        await tenantConnection.CommitAsync(cancellationToken);
        return true;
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

    public async Task<AppTokenClaims?> ValidateAppTokenAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        var claims = tokenService.ValidateAppToken(token);
        if (claims is null)
        {
            return null;
        }

        // Logging out revokes the platform token — and the app tokens
        // issued from it, so a published app stops working after a
        // logout instead of running on for up to a week.
        if (claims.ParentTokenId is not null
            && await revocationStore.IsRevokedAsync(claims.ParentTokenId, cancellationToken))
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
