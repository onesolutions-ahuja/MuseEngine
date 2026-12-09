using Npgsql;
using Platform.Infrastructure;

namespace Platform.Modules.Security;

/// <summary>
/// The rows the permission service reads. Kept behind an interface so
/// the merge / deny rules can be tested without a database, and so the
/// data layer — not UI code — is the one place that decides access.
/// Every method runs inside the caller's tenant-scoped connection, so
/// RLS filters the rows even if a query forgets its tenant filter.
/// </summary>
public interface IPermissionStore
{
    Task<long> GetPermissionVersionAsync(TenantConnection connection, CancellationToken cancellationToken = default);
    Task BumpPermissionVersionAsync(TenantConnection connection, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> GetAssignedPermissionSetIdsAsync(TenantConnection connection, Guid userId, CancellationToken cancellationToken = default);
    Task<bool> HasAnyPermissionSetsAsync(TenantConnection connection, CancellationToken cancellationToken = default);
    Task<bool> HasAnyManageUsersHolderAsync(TenantConnection connection, CancellationToken cancellationToken = default);
    Task<bool> HasAnySystemPermissionHolderAsync(TenantConnection connection, string systemPermission, CancellationToken cancellationToken = default);
    Task<bool> IsTenantSuperadminAsync(TenantConnection connection, Guid userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PermissionSet>> GetPermissionSetsAsync(TenantConnection connection, IReadOnlyList<Guid> permissionSetIds, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, ObjectPermissions>> GetObjectPermissionsAsync(TenantConnection connection, IReadOnlyList<Guid> permissionSetIds, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<(string, string), FieldPermissions>> GetFieldPermissionsAsync(TenantConnection connection, IReadOnlyList<Guid> permissionSetIds, CancellationToken cancellationToken = default);
    Task<IReadOnlySet<string>> GetSystemPermissionsAsync(TenantConnection connection, IReadOnlyList<Guid> permissionSetIds, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<Guid, IReadOnlySet<string>>> GetAppPermissionsAsync(TenantConnection connection, IReadOnlyList<Guid> permissionSetIds, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Role>> GetRolesAsync(TenantConnection connection, CancellationToken cancellationToken = default);
    Task<Guid> CreateRoleAsync(TenantConnection connection, Guid? parentRoleId, string name, string description, CancellationToken cancellationToken = default);
    Task<Guid> CreatePermissionSetAsync(TenantConnection connection, string name, string description, bool isBaseProfile, CancellationToken cancellationToken = default);
    Task AssignPermissionSetAsync(TenantConnection connection, Guid userId, Guid permissionSetId, CancellationToken cancellationToken = default);
    Task SetObjectPermissionsAsync(TenantConnection connection, Guid permissionSetId, string objectApiName, ObjectPermissions permissions, CancellationToken cancellationToken = default);
    Task SetFieldPermissionsAsync(TenantConnection connection, Guid permissionSetId, string objectApiName, string fieldApiName, FieldPermissions permissions, CancellationToken cancellationToken = default);
    Task SetSystemPermissionAsync(TenantConnection connection, Guid permissionSetId, string systemPermission, bool granted, CancellationToken cancellationToken = default);
    Task SetAppPermissionAsync(TenantConnection connection, Guid permissionSetId, Guid appId, string permissionName, bool granted, CancellationToken cancellationToken = default);

    Task<Guid?> GetUserRoleIdAsync(TenantConnection connection, Guid userId, CancellationToken cancellationToken = default);
    Task SetUserRoleAsync(TenantConnection connection, Guid userId, Guid? roleId, CancellationToken cancellationToken = default);
    Task<Guid?> GetLandingAppIdAsync(TenantConnection connection, Guid userId, CancellationToken cancellationToken = default);
    Task SetLandingAppIdAsync(TenantConnection connection, Guid userId, Guid? appId, CancellationToken cancellationToken = default);
}

/// <summary>
/// PostgreSQL implementation of <see cref="IPermissionStore"/>.
/// Tenant scoping comes from the caller passing a tenant-scoped
/// connection (RLS), AND from an explicit tenant filter in the
/// existence checks below: the filter reads the same
/// app.tenant_id setting RLS uses, so it agrees with RLS and costs
/// nothing when RLS is active. It stays as defence in depth now the
/// API refuses to start as a database superuser (a superuser would
/// bypass RLS), because a query must never silently see another
/// tenant's rows if RLS is ever off.
/// </summary>
public sealed class DbPermissionStore : IPermissionStore
{
    public async Task<long> GetPermissionVersionAsync(TenantConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT version FROM permission_versions",
            connection.Connection, connection.Transaction);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is long version ? version : 1;
    }

    public async Task BumpPermissionVersionAsync(TenantConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO permission_versions (tenant_id, version)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, 2)
            ON CONFLICT (tenant_id) DO UPDATE SET version = permission_versions.version + 1, updated_at = now()
            """,
            connection.Connection, connection.Transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> HasAnyPermissionSetsAsync(TenantConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM permission_sets WHERE tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)",
            connection.Connection, connection.Transaction);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is bool exists && exists;
    }

    /// <summary>
    /// True when any assigned user holds the named system permission
    /// in this tenant. Admin gates use it together with
    /// <see cref="IsTenantSuperadminAsync"/>: while nobody holds the
    /// permission yet, only the tenant superadmin may use it; once
    /// someone holds it, only holders may.
    /// </summary>
    public async Task<bool> HasAnySystemPermissionHolderAsync(TenantConnection connection, string systemPermission, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1
                FROM permission_set_assignments a
                JOIN system_permissions s
                  ON s.tenant_id = a.tenant_id
                 AND s.permission_set_id = a.permission_set_id
                 AND s.system_permission = @permission
                 AND s.granted
               WHERE a.tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue("permission", systemPermission);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is bool exists && exists;
    }

    public async Task<bool> HasAnyManageUsersHolderAsync(TenantConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1
                FROM permission_set_assignments a
                JOIN system_permissions s
                  ON s.tenant_id = a.tenant_id
                 AND s.permission_set_id = a.permission_set_id
                 AND s.system_permission = 'manage_users'
                 AND s.granted
               WHERE a.tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
            """,
            connection.Connection, connection.Transaction);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is bool exists && exists;
    }

    /// <summary>
    /// True when this user is their tenant's superadmin
    /// (users.is_tenant_superadmin). The tenant superadmin is
    /// auto-created with the tenant, so the first-admin bootstrap can
    /// be limited to them instead of any signed-in user.
    /// </summary>
    public async Task<bool> IsTenantSuperadminAsync(TenantConnection connection, Guid userId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM users WHERE tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid AND id = $1 AND is_tenant_superadmin)",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(userId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is bool exists && exists;
    }

    public async Task<IReadOnlyList<Guid>> GetAssignedPermissionSetIdsAsync(TenantConnection connection, Guid userId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT permission_set_id FROM permission_set_assignments WHERE user_id = $1 ORDER BY permission_set_id",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(userId);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }
        return ids;
    }

    public async Task<IReadOnlyList<PermissionSet>> GetPermissionSetsAsync(TenantConnection connection, IReadOnlyList<Guid> permissionSetIds, CancellationToken cancellationToken = default)
    {
        if (permissionSetIds.Count == 0)
        {
            return [];
        }

        await using var command = new NpgsqlCommand(
            "SELECT id, name, description, is_base_profile FROM permission_sets WHERE id = ANY($1)",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(permissionSetIds.ToArray());
        var sets = new List<PermissionSet>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sets.Add(new PermissionSet(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)));
        }
        return sets;
    }

    public async Task<IReadOnlyDictionary<string, ObjectPermissions>> GetObjectPermissionsAsync(TenantConnection connection, IReadOnlyList<Guid> permissionSetIds, CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<string, ObjectPermissions>(StringComparer.Ordinal);
        if (permissionSetIds.Count == 0)
        {
            return merged;
        }

        await using var command = new NpgsqlCommand(
            """
            SELECT object_api_name, can_read, can_create, can_edit, can_delete, view_all, modify_all
            FROM object_permissions WHERE permission_set_id = ANY($1)
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(permissionSetIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            var next = new ObjectPermissions(
                reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3),
                reader.GetBoolean(4), reader.GetBoolean(5), reader.GetBoolean(6)).WithImplied();
            merged[name] = merged.TryGetValue(name, out var existing) ? existing.Union(next) : next;
        }
        return merged;
    }

    public async Task<IReadOnlyDictionary<(string, string), FieldPermissions>> GetFieldPermissionsAsync(TenantConnection connection, IReadOnlyList<Guid> permissionSetIds, CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<(string, string), FieldPermissions>();
        if (permissionSetIds.Count == 0)
        {
            return merged;
        }

        await using var command = new NpgsqlCommand(
            "SELECT object_api_name, field_api_name, can_read, can_edit FROM field_permissions WHERE permission_set_id = ANY($1)",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(permissionSetIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = (reader.GetString(0), reader.GetString(1));
            var next = new FieldPermissions(reader.GetBoolean(2), reader.GetBoolean(3));
            merged[key] = merged.TryGetValue(key, out var existing) ? existing.Union(next) : next;
        }
        return merged;
    }

    public async Task<IReadOnlySet<string>> GetSystemPermissionsAsync(TenantConnection connection, IReadOnlyList<Guid> permissionSetIds, CancellationToken cancellationToken = default)
    {
        var granted = new HashSet<string>(StringComparer.Ordinal);
        if (permissionSetIds.Count == 0)
        {
            return granted;
        }

        await using var command = new NpgsqlCommand(
            "SELECT system_permission FROM system_permissions WHERE permission_set_id = ANY($1) AND granted",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(permissionSetIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            granted.Add(reader.GetString(0));
        }
        return granted;
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlySet<string>>> GetAppPermissionsAsync(TenantConnection connection, IReadOnlyList<Guid> permissionSetIds, CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<Guid, HashSet<string>>();
        if (permissionSetIds.Count == 0)
        {
            return merged.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<string>)kv.Value);
        }

        await using var command = new NpgsqlCommand(
            "SELECT app_id, permission_name FROM app_permissions WHERE permission_set_id = ANY($1) AND granted",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(permissionSetIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var appId = reader.GetGuid(0);
            if (!merged.TryGetValue(appId, out var names))
            {
                names = new HashSet<string>(StringComparer.Ordinal);
                merged[appId] = names;
            }
            names.Add(reader.GetString(1));
        }
        return merged.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<string>)kv.Value);
    }

    public async Task<IReadOnlyList<Role>> GetRolesAsync(TenantConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, parent_role_id, name, description FROM roles ORDER BY name",
            connection.Connection, connection.Transaction);
        var roles = new List<Role>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            roles.Add(new Role(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3)));
        }
        return roles;
    }

    public async Task<Guid> CreateRoleAsync(TenantConnection connection, Guid? parentRoleId, string name, string description, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand(
            "INSERT INTO roles (tenant_id, id, parent_role_id, name, description) VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4)",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(parentRoleId.HasValue ? parentRoleId.Value : DBNull.Value);
        command.Parameters.AddWithValue(name);
        command.Parameters.AddWithValue(description);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    public async Task<Guid> CreatePermissionSetAsync(TenantConnection connection, string name, string description, bool isBaseProfile, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand(
            "INSERT INTO permission_sets (tenant_id, id, name, description, is_base_profile) VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4)",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(name);
        command.Parameters.AddWithValue(description);
        command.Parameters.AddWithValue(isBaseProfile);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    public async Task AssignPermissionSetAsync(TenantConnection connection, Guid userId, Guid permissionSetId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "INSERT INTO permission_set_assignments (tenant_id, user_id, permission_set_id) VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2) ON CONFLICT DO NOTHING",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(userId);
        command.Parameters.AddWithValue(permissionSetId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetObjectPermissionsAsync(TenantConnection connection, Guid permissionSetId, string objectApiName, ObjectPermissions permissions, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO object_permissions (tenant_id, permission_set_id, object_api_name, can_read, can_create, can_edit, can_delete, view_all, modify_all)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4, $5, $6, $7, $8)
            ON CONFLICT (tenant_id, permission_set_id, object_api_name) DO UPDATE
            SET can_read = EXCLUDED.can_read, can_create = EXCLUDED.can_create, can_edit = EXCLUDED.can_edit,
                can_delete = EXCLUDED.can_delete, view_all = EXCLUDED.view_all, modify_all = EXCLUDED.modify_all,
                updated_at = now()
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(permissionSetId);
        command.Parameters.AddWithValue(objectApiName);
        command.Parameters.AddWithValue(permissions.CanRead);
        command.Parameters.AddWithValue(permissions.CanCreate);
        command.Parameters.AddWithValue(permissions.CanEdit);
        command.Parameters.AddWithValue(permissions.CanDelete);
        command.Parameters.AddWithValue(permissions.ViewAll);
        command.Parameters.AddWithValue(permissions.ModifyAll);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetFieldPermissionsAsync(TenantConnection connection, Guid permissionSetId, string objectApiName, string fieldApiName, FieldPermissions permissions, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO field_permissions (tenant_id, permission_set_id, object_api_name, field_api_name, can_read, can_edit)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4, $5)
            ON CONFLICT (tenant_id, permission_set_id, object_api_name, field_api_name) DO UPDATE
            SET can_read = EXCLUDED.can_read, can_edit = EXCLUDED.can_edit, updated_at = now()
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(permissionSetId);
        command.Parameters.AddWithValue(objectApiName);
        command.Parameters.AddWithValue(fieldApiName);
        command.Parameters.AddWithValue(permissions.CanRead);
        command.Parameters.AddWithValue(permissions.CanEdit);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetSystemPermissionAsync(TenantConnection connection, Guid permissionSetId, string systemPermission, bool granted, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO system_permissions (tenant_id, permission_set_id, system_permission, granted)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3)
            ON CONFLICT (tenant_id, permission_set_id, system_permission) DO UPDATE
            SET granted = EXCLUDED.granted, updated_at = now()
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(permissionSetId);
        command.Parameters.AddWithValue(systemPermission);
        command.Parameters.AddWithValue(granted);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetAppPermissionAsync(TenantConnection connection, Guid permissionSetId, Guid appId, string permissionName, bool granted, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO app_permissions (tenant_id, permission_set_id, app_id, permission_name, granted)
            VALUES (NULLIF(current_setting('app.tenant_id', true), '')::uuid, $1, $2, $3, $4)
            ON CONFLICT (tenant_id, permission_set_id, app_id, permission_name) DO UPDATE
            SET granted = EXCLUDED.granted, updated_at = now()
            """,
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(permissionSetId);
        command.Parameters.AddWithValue(appId);
        command.Parameters.AddWithValue(permissionName);
        command.Parameters.AddWithValue(granted);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Guid?> GetUserRoleIdAsync(TenantConnection connection, Guid userId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT role_id FROM users WHERE id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(userId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is Guid roleId ? roleId : null;
    }

    public async Task SetUserRoleAsync(TenantConnection connection, Guid userId, Guid? roleId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE users SET role_id = $1, updated_at = now() WHERE id = $2",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(roleId.HasValue ? roleId.Value : DBNull.Value);
        command.Parameters.AddWithValue(userId);
        var rows = await command.ExecuteNonQueryAsync(cancellationToken);
        if (rows == 0)
        {
            throw new InvalidOperationException("User not found in this tenant.");
        }
    }

    public async Task<Guid?> GetLandingAppIdAsync(TenantConnection connection, Guid userId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "SELECT landing_app_id FROM users WHERE id = $1",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(userId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is Guid appId ? appId : null;
    }

    public async Task SetLandingAppIdAsync(TenantConnection connection, Guid userId, Guid? appId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE users SET landing_app_id = $1, updated_at = now() WHERE id = $2",
            connection.Connection, connection.Transaction);
        command.Parameters.AddWithValue(appId.HasValue ? appId.Value : DBNull.Value);
        command.Parameters.AddWithValue(userId);
        var rows = await command.ExecuteNonQueryAsync(cancellationToken);
        if (rows == 0)
        {
            throw new InvalidOperationException("User not found in this tenant.");
        }
    }
}
