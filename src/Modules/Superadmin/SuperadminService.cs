using Npgsql;
using Platform.Infrastructure;
using Platform.Modules.Identity;
using Platform.Modules.Security;

namespace Platform.Modules.Superadmin;

/// <summary>
/// Superadmin (discussed 2026-12-09). A permission set, not a login
/// type. Two hats, never both at once:
/// <list type="bullet">
/// <item>Platform hat: the support user in the platform tenant. It
/// manages the tenants list (create, delete, list) and resets a
/// tenant superadmin's password. Its token belongs to the platform
/// tenant, so it sees no tenant business data — every tenant-scoped
/// query only ever sees the platform tenant's rows.</item>
/// <item>Tenant hat: a tenant superadmin logs in as
/// superadmin@&lt;tenant short name&gt; and sees only that tenant.
/// The logs stay in that tenant, so the tenant can see what was
/// done and by whom.</item>
/// </list>
/// The platform superadmin is also like a tenant for its own tenant:
/// the "superadmin" system permission gives it full access to every
/// object and field in the platform tenant, including any created
/// later — but never to another tenant's objects.
/// <para/>
/// Tenants table rules: only the platform superadmin can create,
/// delete or list tenants. A normal tenant cannot see the tenants
/// list at all. A tenant's own Company Setting (@tenant) is already
/// theirs to edit (Module 6): name, tax number and their own custom
/// fields, but never the tenant id, and the tenant object can never
/// be deleted.
/// </summary>
public interface ISuperadminService
{
    /// <summary>
    /// One-time platform setup: creates the platform tenant if it
    /// does not exist, then the support user with the Platform
    /// Superadmin permission set. Throws when a platform superadmin
    /// already exists, so this can never run twice.
    /// </summary>
    Task<BootstrapResult> BootstrapPlatformAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a tenant and auto-creates its tenant superadmin
    /// (superadmin@&lt;slug&gt;, or the admin email supplied, on a
    /// freshly generated temporary password, returned once in the
    /// result). The tenant also gets its platform email,
    /// &lt;slug&gt;@unesolutions.co.uk.
    /// </summary>
    Task<CreatedTenant> CreateTenantAsync(TenantContext caller, string name, string? plan, string? adminEmail, CancellationToken cancellationToken = default);

    /// <summary>Every tenant. Platform superadmin only — a normal tenant gets a 403.</summary>
    Task<IReadOnlyList<TenantInfo>> ListTenantsAsync(TenantContext caller, CancellationToken cancellationToken = default);

    /// <summary>One tenant, with its superadmin's login email. Platform superadmin only.</summary>
    Task<TenantDetail> GetTenantAsync(TenantContext caller, Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes a tenant: status becomes 'deleted' and every user
    /// in it is disabled, so nobody can log in any more. The data is
    /// kept. The platform tenant itself can never be deleted.
    /// </summary>
    Task DeleteTenantAsync(TenantContext caller, Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The platform superadmin changes a tenant superadmin's
    /// password. With no new password given, a fresh random temporary
    /// password is generated and returned once in the result; with
    /// one given, that password is used instead and is not returned.
    /// Either way the tenant superadmin must change it on first
    /// login. The platform tenant's own superadmin uses
    /// change-password instead.
    /// </summary>
    Task<PasswordResetResult> ResetTenantSuperadminPasswordAsync(TenantContext caller, Guid tenantId, string? newPassword, CancellationToken cancellationToken = default);
}

public sealed class SuperadminService : ISuperadminService
{
    private readonly ITenantConnectionFactory connectionFactory;
    private readonly IPermissionService permissions;
    private readonly IAuditLogWriter auditLog;

    public SuperadminService(
        ITenantConnectionFactory connectionFactory,
        IPermissionService permissions,
        IAuditLogWriter auditLog)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(auditLog);
        this.connectionFactory = connectionFactory;
        this.permissions = permissions;
        this.auditLog = auditLog;
    }

    // ------------------------------------------------------------ bootstrap

    public async Task<BootstrapResult> BootstrapPlatformAsync(CancellationToken cancellationToken = default)
    {
        await using var admin = await connectionFactory.CreateAdminConnectionAsync(cancellationToken);
        if (await PlatformSuperadminExistsAsync(admin, cancellationToken))
        {
            throw new InvalidOperationException("The platform superadmin already exists.");
        }

        var platformTenantId = await GetOrCreatePlatformTenantAsync(admin, cancellationToken);
        // A fresh random temporary password, returned once in the
        // result. There is no shared default: the caller must hand it
        // to the support user over a safe channel.
        var temporaryPassword = PasswordHasher.GenerateTemporaryPassword();
        var supportUserId = await CreateUserInTenantAsync(
            platformTenantId,
            SuperadminConstants.SupportEmail,
            temporaryPassword,
            isTenantSuperadmin: false,
            auditUserId: Guid.Empty,
            cancellationToken);

        var caller = new TenantContext(platformTenantId, supportUserId, TenantContext.PlatformAudience);
        var setId = await permissions.CreatePermissionSetAsync(
            caller,
            SuperadminConstants.PlatformSuperadminSetName,
            "Platform superadmin: manages tenants and has full access inside the platform tenant.",
            isBaseProfile: true,
            cancellationToken);
        await permissions.AssignPermissionSetAsync(caller, supportUserId, setId, cancellationToken);
        foreach (var permission in SuperadminConstants.PlatformSuperadminPermissions)
        {
            await permissions.SetSystemPermissionAsync(caller, setId, permission, granted: true, cancellationToken);
        }

        await using var auditConnection =
            await connectionFactory.CreateTenantConnectionAsync(caller, cancellationToken);
        await auditLog.WriteAsync(
            auditConnection, supportUserId, "platform.bootstrap", "tenant", platformTenantId.ToString(),
            new { email = SuperadminConstants.SupportEmail }, cancellationToken);
        await auditConnection.CommitAsync(cancellationToken);

        return new BootstrapResult(
            platformTenantId,
            supportUserId,
            SuperadminConstants.SupportEmail,
            temporaryPassword,
            MustChangePassword: true);
    }

    private static async Task<bool> PlatformSuperadminExistsAsync(
        NpgsqlConnection admin, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1 FROM tenants t
                WHERE t.is_platform AND EXISTS (
                    SELECT 1
                    FROM permission_set_assignments a
                    JOIN system_permissions s
                      ON s.tenant_id = a.tenant_id
                     AND s.permission_set_id = a.permission_set_id
                     AND s.system_permission = 'manage_tenants'
                     AND s.granted
                    WHERE a.tenant_id = t.id))
            """,
            admin);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is bool exists && exists;
    }

    private static async Task<Guid> GetOrCreatePlatformTenantAsync(
        NpgsqlConnection admin, CancellationToken cancellationToken)
    {
        await using (var find = new NpgsqlCommand(
            "SELECT id FROM tenants WHERE is_platform ORDER BY created_at LIMIT 1", admin))
        {
            var existing = await find.ExecuteScalarAsync(cancellationToken);
            if (existing is Guid id)
            {
                return id;
            }
        }

        var slug = await UniqueSlugAsync(admin, SuperadminConstants.PlatformTenantSlug, cancellationToken);
        var tenantId = Guid.NewGuid();
        await using var insert = new NpgsqlCommand(
            "INSERT INTO tenants (id, name, slug, platform_email, status, plan, is_platform) VALUES ($1, $2, $3, NULL, 'active', 'standard', true)",
            admin);
        insert.Parameters.AddWithValue(tenantId);
        insert.Parameters.AddWithValue(SuperadminConstants.PlatformTenantName);
        insert.Parameters.AddWithValue(slug);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        return tenantId;
    }

    // ------------------------------------------------------------- tenants

    public async Task<CreatedTenant> CreateTenantAsync(
        TenantContext caller, string name, string? plan, string? adminEmail, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await RequirePlatformAdminAsync(caller, cancellationToken);

        var slugBase = TenantSlug.FromFirstWord(name);
        Guid tenantId;
        string slug;
        string platformEmail;
        await using (var admin = await connectionFactory.CreateAdminConnectionAsync(cancellationToken))
        {
            slug = await UniqueSlugAsync(admin, slugBase, cancellationToken);
            platformEmail = slug + "@" + SuperadminConstants.PlatformDomain;
            tenantId = Guid.NewGuid();
            await using var insert = new NpgsqlCommand(
                "INSERT INTO tenants (id, name, slug, platform_email, status, plan, is_platform) VALUES ($1, $2, $3, $4, 'active', $5, false)",
                admin);
            insert.Parameters.AddWithValue(tenantId);
            insert.Parameters.AddWithValue(name.Trim());
            insert.Parameters.AddWithValue(slug);
            insert.Parameters.AddWithValue(platformEmail);
            insert.Parameters.AddWithValue(string.IsNullOrWhiteSpace(plan) ? "standard" : plan.Trim());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        var superadminEmail = string.IsNullOrWhiteSpace(adminEmail)
            ? "superadmin@" + slug
            : PasswordHasher.NormalizeEmail(adminEmail);
        if (!superadminEmail.Contains('@'))
        {
            await DeleteTenantRowAsync(tenantId, cancellationToken);
            throw new ArgumentException("The admin email must be a valid email address.", nameof(adminEmail));
        }

        try
        {
            // A fresh random temporary password, returned once in the
            // result. There is no shared default.
            var temporaryPassword = PasswordHasher.GenerateTemporaryPassword();
            var superadminUserId = await CreateUserInTenantAsync(
                tenantId, superadminEmail, temporaryPassword, isTenantSuperadmin: true, auditUserId: caller.UserId, cancellationToken);

            var tenantCaller = new TenantContext(tenantId, superadminUserId, TenantContext.PlatformAudience);
            var setId = await permissions.CreatePermissionSetAsync(
                tenantCaller,
                SuperadminConstants.TenantSuperadminSetName,
                "Tenant superadmin: full access inside this tenant only, to set up roles, permissions and settings.",
                isBaseProfile: true,
                cancellationToken);
            await permissions.AssignPermissionSetAsync(tenantCaller, superadminUserId, setId, cancellationToken);
            foreach (var permission in SuperadminConstants.TenantSuperadminPermissions)
            {
                await permissions.SetSystemPermissionAsync(tenantCaller, setId, permission, granted: true, cancellationToken);
            }

            await using var auditConnection =
                await connectionFactory.CreateTenantConnectionAsync(caller, cancellationToken);
            await auditLog.WriteAsync(
                auditConnection, caller.UserId, "tenant.create", "tenant", tenantId.ToString(),
                new { name = name.Trim(), slug, superadminEmail }, cancellationToken);
            await auditConnection.CommitAsync(cancellationToken);

            return new CreatedTenant(
                tenantId,
                name.Trim(),
                slug,
                platformEmail,
                "active",
                superadminEmail,
                temporaryPassword,
                MustChangePassword: true);
        }
        catch
        {
            // The tenant row was created but its superadmin could not
            // be: remove the half-created tenant rather than leaving
            // a tenant nobody can sign in to.
            await DeleteTenantRowAsync(tenantId, cancellationToken);
            throw;
        }
    }

    public async Task<IReadOnlyList<TenantInfo>> ListTenantsAsync(TenantContext caller, CancellationToken cancellationToken = default)
    {
        await RequirePlatformAdminAsync(caller, cancellationToken);
        await using var admin = await connectionFactory.CreateAdminConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT id, name, slug, platform_email, status, plan, is_platform, created_at FROM tenants ORDER BY name",
            admin);
        var tenants = new List<TenantInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tenants.Add(new TenantInfo(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetBoolean(6),
                reader.GetFieldValue<DateTimeOffset>(7)));
        }
        return tenants;
    }

    public async Task<TenantDetail> GetTenantAsync(TenantContext caller, Guid tenantId, CancellationToken cancellationToken = default)
    {
        await RequirePlatformAdminAsync(caller, cancellationToken);
        var tenant = await FindTenantAsync(tenantId, cancellationToken)
            ?? throw new InvalidOperationException("The tenant was not found.");

        string? superadminEmail = null;
        await using var tenantConnection = await connectionFactory.CreateTenantConnectionAsync(
            new TenantContext(tenantId, caller.UserId, TenantContext.PlatformAudience), cancellationToken);
        await using (var find = new NpgsqlCommand(
            "SELECT email FROM users WHERE tenant_id = $1 AND is_tenant_superadmin ORDER BY created_at LIMIT 1",
            tenantConnection.Connection, tenantConnection.Transaction))
        {
            find.Parameters.AddWithValue(tenantId);
            superadminEmail = await find.ExecuteScalarAsync(cancellationToken) as string;
        }
        await tenantConnection.CommitAsync(cancellationToken);

        return new TenantDetail(
            tenant.Id, tenant.Name, tenant.Slug, tenant.PlatformEmail,
            tenant.Status, tenant.Plan, tenant.IsPlatform, tenant.CreatedAt,
            superadminEmail);
    }

    public async Task DeleteTenantAsync(TenantContext caller, Guid tenantId, CancellationToken cancellationToken = default)
    {
        await RequirePlatformAdminAsync(caller, cancellationToken);
        var tenant = await FindTenantAsync(tenantId, cancellationToken)
            ?? throw new InvalidOperationException("The tenant was not found.");
        if (tenant.IsPlatform)
        {
            throw new InvalidOperationException("The platform tenant cannot be deleted.");
        }
        if (tenant.Status == "deleted")
        {
            throw new InvalidOperationException("The tenant is already deleted.");
        }

        await using var admin = await connectionFactory.CreateAdminConnectionAsync(cancellationToken);
        await using (var delete = new NpgsqlCommand(
            "UPDATE tenants SET status = 'deleted', updated_at = now() WHERE id = $1 AND status <> 'deleted'",
            admin))
        {
            delete.Parameters.AddWithValue(tenantId);
            var rows = await delete.ExecuteNonQueryAsync(cancellationToken);
            if (rows == 0)
            {
                throw new InvalidOperationException("The tenant is already deleted.");
            }
        }

        // Every user in the tenant is disabled, so nobody can log in
        // any more. The explicit tenant filter matters as well as RLS:
        // it is defence in depth on top of the startup guard, which
        // refuses to run the API as a database superuser (a superuser
        // bypasses RLS).
        await using var tenantConnection = await connectionFactory.CreateTenantConnectionAsync(
            new TenantContext(tenantId, caller.UserId, TenantContext.PlatformAudience), cancellationToken);
        await using (var disable = new NpgsqlCommand(
            "UPDATE users SET status = 'disabled', updated_at = now() WHERE tenant_id = $1",
            tenantConnection.Connection, tenantConnection.Transaction))
        {
            disable.Parameters.AddWithValue(tenantId);
            await disable.ExecuteNonQueryAsync(cancellationToken);
        }
        await auditLog.WriteAsync(
            tenantConnection, caller.UserId, "tenant.delete", "tenant", tenantId.ToString(),
            new { name = tenant.Name }, cancellationToken);
        await tenantConnection.CommitAsync(cancellationToken);

        await using var platformAudit = await connectionFactory.CreateTenantConnectionAsync(caller, cancellationToken);
        await auditLog.WriteAsync(
            platformAudit, caller.UserId, "tenant.delete", "tenant", tenantId.ToString(),
            new { name = tenant.Name }, cancellationToken);
        await platformAudit.CommitAsync(cancellationToken);
    }

    public async Task<PasswordResetResult> ResetTenantSuperadminPasswordAsync(
        TenantContext caller, Guid tenantId, string? newPassword, CancellationToken cancellationToken = default)
    {
        await RequirePlatformAdminAsync(caller, cancellationToken);
        var tenant = await FindTenantAsync(tenantId, cancellationToken)
            ?? throw new InvalidOperationException("The tenant was not found.");
        if (tenant.IsPlatform)
        {
            throw new InvalidOperationException("Use change-password for the platform superadmin.");
        }
        if (tenant.Status != "active")
        {
            throw new InvalidOperationException("The tenant is not active.");
        }

        var useDefault = string.IsNullOrWhiteSpace(newPassword);
        var temporaryPassword = useDefault
            ? PasswordHasher.GenerateTemporaryPassword()
            : newPassword!.Trim();
        if (temporaryPassword.Length < PasswordHasher.MinimumLength)
        {
            throw new ArgumentException(
                $"The new password must be at least {PasswordHasher.MinimumLength} characters long.",
                nameof(newPassword));
        }

        string email;
        await using var tenantConnection = await connectionFactory.CreateTenantConnectionAsync(
            new TenantContext(tenantId, caller.UserId, TenantContext.PlatformAudience), cancellationToken);
        Guid superadminUserId;
        await using (var find = new NpgsqlCommand(
            "SELECT id, email FROM users WHERE tenant_id = $1 AND is_tenant_superadmin ORDER BY created_at LIMIT 1",
            tenantConnection.Connection, tenantConnection.Transaction))
        {
            find.Parameters.AddWithValue(tenantId);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("This tenant has no tenant superadmin.");
            }
            superadminUserId = reader.GetGuid(0);
            email = reader.GetString(1);
        }

        await using (var reset = new NpgsqlCommand(
            "UPDATE users SET password_hash = $1, must_change_password = true, status = 'active', updated_at = now() WHERE tenant_id = $2 AND id = $3",
            tenantConnection.Connection, tenantConnection.Transaction))
        {
            reset.Parameters.AddWithValue(PasswordHasher.Hash(temporaryPassword));
            reset.Parameters.AddWithValue(tenantId);
            reset.Parameters.AddWithValue(superadminUserId);
            await reset.ExecuteNonQueryAsync(cancellationToken);
        }
        await auditLog.WriteAsync(
            tenantConnection, caller.UserId, "tenant.superadmin.password.reset", "user", superadminUserId.ToString(),
            new { email }, cancellationToken);
        await tenantConnection.CommitAsync(cancellationToken);

        return new PasswordResetResult(email, useDefault ? temporaryPassword : null, MustChangePassword: true);
    }

    // -------------------------------------------------------------- helpers

    /// <summary>
    /// The platform hat: the caller's tenant must be the platform
    /// tenant, and the caller must hold manage_tenants there. A
    /// tenant superadmin never holds it, and a normal tenant is never
    /// the platform tenant, so both get a 403.
    /// </summary>
    private async Task RequirePlatformAdminAsync(TenantContext caller, CancellationToken cancellationToken)
    {
        await using var admin = await connectionFactory.CreateAdminConnectionAsync(cancellationToken);
        await using var check = new NpgsqlCommand(
            "SELECT is_platform FROM tenants WHERE id = $1", admin);
        check.Parameters.AddWithValue(caller.TenantId);
        var isPlatform = await check.ExecuteScalarAsync(cancellationToken) as bool?;
        if (isPlatform != true)
        {
            throw new PermissionDeniedException("Only the platform superadmin can manage tenants.");
        }

        var effective = await permissions.GetEffectivePermissionsAsync(caller, cancellationToken);
        if (!effective.HasSystemPermission(SuperadminConstants.ManageTenantsPermission))
        {
            throw new PermissionDeniedException("Only the platform superadmin can manage tenants.");
        }
    }

    private async Task<TenantInfo?> FindTenantAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var admin = await connectionFactory.CreateAdminConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT id, name, slug, platform_email, status, plan, is_platform, created_at FROM tenants WHERE id = $1",
            admin);
        command.Parameters.AddWithValue(tenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }
        return new TenantInfo(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetBoolean(6),
            reader.GetFieldValue<DateTimeOffset>(7));
    }

    private static async Task<string> UniqueSlugAsync(
        NpgsqlConnection admin, string baseSlug, CancellationToken cancellationToken)
    {
        var existing = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand("SELECT slug FROM tenants WHERE slug IS NOT NULL", admin))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                existing.Add(reader.GetString(0));
            }
        }
        return TenantSlug.Unique(baseSlug, existing);
    }

    /// <summary>
    /// Creates a user in a tenant on the given temporary password,
    /// with must_change_password set, and registers the email in
    /// user_directory (one email belongs to exactly one tenant).
    /// The temporary password is generated fresh by the caller for
    /// every user — there is no shared default. Runs inside a
    /// tenant-scoped connection, so RLS confines the users insert to
    /// that tenant.
    /// </summary>
    private async Task<Guid> CreateUserInTenantAsync(
        Guid tenantId, string email, string temporaryPassword, bool isTenantSuperadmin, Guid auditUserId, CancellationToken cancellationToken)
    {
        var normalizedEmail = PasswordHasher.NormalizeEmail(email);
        await using (var admin = await connectionFactory.CreateAdminConnectionAsync(cancellationToken))
        {
            await using var taken = new NpgsqlCommand(
                "SELECT 1 FROM user_directory WHERE email_normalized = $1", admin);
            taken.Parameters.AddWithValue(normalizedEmail);
            if (await taken.ExecuteScalarAsync(cancellationToken) is not null)
            {
                throw new InvalidOperationException("That email already belongs to another tenant.");
            }
        }

        var userId = Guid.NewGuid();
        var context = new TenantContext(tenantId, auditUserId, TenantContext.PlatformAudience);
        await using var connection = await connectionFactory.CreateTenantConnectionAsync(context, cancellationToken);
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO users (tenant_id, id, email, password_hash, status, must_change_password, is_tenant_superadmin) VALUES ($1, $2, $3, $4, 'active', true, $5)",
            connection.Connection, connection.Transaction))
        {
            insert.Parameters.AddWithValue(tenantId);
            insert.Parameters.AddWithValue(userId);
            insert.Parameters.AddWithValue(normalizedEmail);
            insert.Parameters.AddWithValue(PasswordHasher.Hash(temporaryPassword));
            insert.Parameters.AddWithValue(isTenantSuperadmin);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var directory = new NpgsqlCommand(
            "INSERT INTO user_directory (email, tenant_id, user_id) VALUES ($1, $2, $3)",
            connection.Connection, connection.Transaction))
        {
            directory.Parameters.AddWithValue(normalizedEmail);
            directory.Parameters.AddWithValue(tenantId);
            directory.Parameters.AddWithValue(userId);
            await directory.ExecuteNonQueryAsync(cancellationToken);
        }
        await auditLog.WriteAsync(
            connection, auditUserId == Guid.Empty ? userId : auditUserId, "user.create", "user", userId.ToString(),
            new { email = normalizedEmail, isTenantSuperadmin }, cancellationToken);
        await connection.CommitAsync(cancellationToken);
        return userId;
    }

    private async Task DeleteTenantRowAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var admin = await connectionFactory.CreateAdminConnectionAsync(cancellationToken);
        await using var delete = new NpgsqlCommand("DELETE FROM tenants WHERE id = $1", admin);
        delete.Parameters.AddWithValue(tenantId);
        await delete.ExecuteNonQueryAsync(cancellationToken);
    }
}
