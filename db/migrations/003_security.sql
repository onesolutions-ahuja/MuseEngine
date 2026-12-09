-- MuseEngine — 003_security
-- Phase 3 (Module 4 Users, roles, permissions).
--
-- Salesforce model minus sharing rules. There are deliberately NO
-- sharing-rule tables: all records are visible for now, filters are
-- used, and sharing rules can be added later (see the plan's open
-- question 2 answer). Every object and every field has its own
-- permission, granted through permission sets.
--
-- How it works:
--   * roles: a tree (parent_role_id). A role by itself grants no
--     permission; it is structure for later (and for the role tree
--     the UI shows). Permissions come only from permission sets.
--   * permission_sets: one set per user is marked is_base_profile
--     (the profile-like base). A user may also have extra sets.
--     Effective permissions are the union of the base profile and
--     every extra set assigned to the user.
--   * object_permissions / field_permissions: per permission set,
--     per object (by API name — the objects table arrives in Module 2,
--     so there is no foreign key yet), per field. Read / create /
--     edit / delete / view_all / modify_all on objects; read / edit
--     on fields. A field is readable only when the object is readable
--     AND the field is readable; a field is editable only when the
--     object is editable AND the field is editable.
--   * system_permissions: platform-wide abilities, e.g. manage_users,
--     manage_apps, publish_apps, manage_store. Known names are listed
--     in PermissionService; unknown names are refused.
--   * app_permissions: an app's own custom permissions, granted
--     through the same permission sets (one call loads platform and
--     app permissions together, no duplicates). app_id is a uuid with
--     no foreign key yet — the apps table arrives in a later phase.
--   * permission_versions: one row per tenant, bumped by the service
--     on every permission change. The effective-permission cache key
--     includes this version, so an edit takes effect at once.
--   * users.landing_app_id: the per-user landing app for Module 7
--     (App Switcher). Null means the setup page. No foreign key yet.
--
-- Every table here is a TENANT table: tenant_id first column of the
-- primary key, RLS enabled AND forced, policy matching the tenant set
-- on the transaction (SET LOCAL app.tenant_id).

-- ---------------------------------------------------------------- roles
CREATE TABLE IF NOT EXISTS roles (
    tenant_id     uuid NOT NULL REFERENCES tenants (id),
    id            uuid NOT NULL DEFAULT gen_random_uuid(),
    parent_role_id uuid REFERENCES roles (id),
    name          text NOT NULL,
    description   text NOT NULL DEFAULT '',
    created_at    timestamptz NOT NULL DEFAULT now(),
    updated_at    timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id),
    UNIQUE (id),
    UNIQUE (tenant_id, name)
);

COMMENT ON TABLE roles IS
    'Module 4: role tree (parent_role_id). Roles grant no permission by themselves; permissions come from permission sets.';

CREATE INDEX IF NOT EXISTS ix_roles_parent ON roles (tenant_id, parent_role_id);

ALTER TABLE roles ENABLE ROW LEVEL SECURITY;
ALTER TABLE roles FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON roles;
CREATE POLICY tenant_isolation ON roles
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- A role must belong to the same tenant as its parent. The service
-- also walks the chain and refuses a cycle; the database cannot
-- express "no cycle" in a single check, so the service owns that rule.
-- users.id needs its own unique constraint: permission_set_assignments
-- references users (id) with a single column, and the users primary
-- key is (tenant_id, id). A foreign key needs a unique target.
ALTER TABLE users ADD CONSTRAINT uq_users_id UNIQUE (id);
ALTER TABLE users ADD COLUMN IF NOT EXISTS role_id uuid REFERENCES roles (id);
ALTER TABLE users ADD COLUMN IF NOT EXISTS landing_app_id uuid;

COMMENT ON COLUMN users.role_id IS
    'Module 4: the user''s role in the role tree. Null means no role.';
COMMENT ON COLUMN users.landing_app_id IS
    'Module 7: per-user landing app id. Null means the setup page.';

-- ------------------------------------------------------ permission sets
CREATE TABLE IF NOT EXISTS permission_sets (
    tenant_id      uuid NOT NULL REFERENCES tenants (id),
    id             uuid NOT NULL DEFAULT gen_random_uuid(),
    name           text NOT NULL,
    description    text NOT NULL DEFAULT '',
    is_base_profile boolean NOT NULL DEFAULT false,
    created_at     timestamptz NOT NULL DEFAULT now(),
    updated_at     timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id),
    UNIQUE (id),
    UNIQUE (tenant_id, name)
);

COMMENT ON TABLE permission_sets IS
    'Module 4: permission sets. One set per user is marked is_base_profile (the profile-like base); extra sets add more permissions.';

ALTER TABLE permission_sets ENABLE ROW LEVEL SECURITY;
ALTER TABLE permission_sets FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON permission_sets;
CREATE POLICY tenant_isolation ON permission_sets
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

CREATE TABLE IF NOT EXISTS permission_set_assignments (
    tenant_id         uuid NOT NULL REFERENCES tenants (id),
    user_id           uuid NOT NULL REFERENCES users (id),
    permission_set_id uuid NOT NULL REFERENCES permission_sets (id),
    assigned_at       timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, user_id, permission_set_id)
);

COMMENT ON TABLE permission_set_assignments IS
    'Module 4: which permission sets a user has. The base profile is one of these rows; the service refuses a second base profile per user.';

ALTER TABLE permission_set_assignments ENABLE ROW LEVEL SECURITY;
ALTER TABLE permission_set_assignments FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON permission_set_assignments;
CREATE POLICY tenant_isolation ON permission_set_assignments
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- --------------------------------------------------- object permissions
CREATE TABLE IF NOT EXISTS object_permissions (
    tenant_id         uuid NOT NULL REFERENCES tenants (id),
    permission_set_id uuid NOT NULL REFERENCES permission_sets (id),
    object_api_name   text NOT NULL,
    can_read          boolean NOT NULL DEFAULT false,
    can_create        boolean NOT NULL DEFAULT false,
    can_edit          boolean NOT NULL DEFAULT false,
    can_delete        boolean NOT NULL DEFAULT false,
    view_all          boolean NOT NULL DEFAULT false,
    modify_all        boolean NOT NULL DEFAULT false,
    updated_at        timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, permission_set_id, object_api_name)
);

COMMENT ON TABLE object_permissions IS
    'Module 4: per permission set, per object (by API name; objects table arrives in Module 2, so no FK yet). view_all / modify_all imply read / edit+delete.';

ALTER TABLE object_permissions ENABLE ROW LEVEL SECURITY;
ALTER TABLE object_permissions FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON object_permissions;
CREATE POLICY tenant_isolation ON object_permissions
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- ---------------------------------------------------- field permissions
CREATE TABLE IF NOT EXISTS field_permissions (
    tenant_id         uuid NOT NULL REFERENCES tenants (id),
    permission_set_id uuid NOT NULL REFERENCES permission_sets (id),
    object_api_name   text NOT NULL,
    field_api_name    text NOT NULL,
    can_read          boolean NOT NULL DEFAULT false,
    can_edit          boolean NOT NULL DEFAULT false,
    updated_at        timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, permission_set_id, object_api_name, field_api_name)
);

COMMENT ON TABLE field_permissions IS
    'Module 4: per permission set, per field (by API names; fields table arrives in Module 2, so no FK yet). A field is readable only with object read AND field read.';

ALTER TABLE field_permissions ENABLE ROW LEVEL SECURITY;
ALTER TABLE field_permissions FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON field_permissions;
CREATE POLICY tenant_isolation ON field_permissions
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- --------------------------------------------------- system permissions
CREATE TABLE IF NOT EXISTS system_permissions (
    tenant_id         uuid NOT NULL REFERENCES tenants (id),
    permission_set_id uuid NOT NULL REFERENCES permission_sets (id),
    system_permission text NOT NULL,
    granted           boolean NOT NULL DEFAULT true,
    updated_at        timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, permission_set_id, system_permission)
);

COMMENT ON TABLE system_permissions IS
    'Module 4: platform-wide abilities (manage_users, manage_apps, publish_apps, manage_store, manage_objects, manage_credentials). Known names are checked in code.';

ALTER TABLE system_permissions ENABLE ROW LEVEL SECURITY;
ALTER TABLE system_permissions FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON system_permissions;
CREATE POLICY tenant_isolation ON system_permissions
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- ------------------------------------------------------ app permissions
CREATE TABLE IF NOT EXISTS app_permissions (
    tenant_id         uuid NOT NULL REFERENCES tenants (id),
    permission_set_id uuid NOT NULL REFERENCES permission_sets (id),
    app_id            uuid NOT NULL,
    permission_name   text NOT NULL,
    granted           boolean NOT NULL DEFAULT true,
    updated_at        timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, permission_set_id, app_id, permission_name)
);

COMMENT ON TABLE app_permissions IS
    'Module 4: an app''s own custom permissions, granted through the same permission sets. app_id has no FK yet — the apps table arrives in a later phase. Loaded in the same single call as the platform permissions.';

ALTER TABLE app_permissions ENABLE ROW LEVEL SECURITY;
ALTER TABLE app_permissions FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON app_permissions;
CREATE POLICY tenant_isolation ON app_permissions
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- --------------------------------------------------- permission versions
CREATE TABLE IF NOT EXISTS permission_versions (
    tenant_id uuid NOT NULL REFERENCES tenants (id),
    version   bigint NOT NULL DEFAULT 1,
    updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id)
);

COMMENT ON TABLE permission_versions IS
    'Module 4: bumped on every permission change. The effective-permission cache key includes this version, so edits take effect at once.';

ALTER TABLE permission_versions ENABLE ROW LEVEL SECURITY;
ALTER TABLE permission_versions FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON permission_versions;
CREATE POLICY tenant_isolation ON permission_versions
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);
