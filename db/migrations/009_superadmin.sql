-- MuseEngine — 009_superadmin
-- Superadmin (discussed 2026-12-09, built after the Modules 5–8 merge).
--
-- Superadmin is a permission set, NOT a separate login type. Two new
-- system permissions (see PermissionService.KnownSystemPermissions):
--   * "superadmin" — full access to every object and field, including
--     any object or field created later, but ONLY inside the holder's
--     own tenant. Row-level security still confines every query to
--     that tenant, so a superadmin in one tenant can never see
--     another tenant's business data.
--   * "manage_tenants" — the platform hat: list, create and delete
--     tenants, and reset a tenant superadmin's password. It is NOT
--     implied by "superadmin": a tenant superadmin never holds it.
--
-- Two hats, never both at once:
--   * Platform hat: the support user in the platform tenant
--     (support@unesolutions.co.uk). It manages the tenants list.
--     Its token belongs to the platform tenant, so it sees no
--     tenant business data (sales, customers, records).
--   * Tenant hat: a tenant superadmin logs in as
--     superadmin@<tenant short name> (e.g. superadmin@meta for Meta
--     Technologies) and sees only that tenant. The logs stay in that
--     tenant, so the tenant can see what was done and by whom.
--     Never superadmin@gmail: that address belongs to no tenant.
--
-- Tenant short name and email:
--   * tenants.slug is the first word of the tenant name, lower-cased,
--     letters and digits only ("Meta Technologies" -> "meta"). It must
--     be unique: a second tenant with the same first word gets a
--     number ("meta2" for Meta Private Limited).
--   * tenants.platform_email is the email the platform gives the
--     tenant when it has none of its own: <slug>@unesolutions.co.uk
--     (e.g. meta@unesolutions.co.uk). Short on purpose: the full
--     tenant name is too long to type.
--   * The tenant superadmin's login email is superadmin@<slug> by
--     default. If the platform supplies an admin email when the
--     tenant is created (for example the platform email above), that
--     email is used as the superadmin login instead.
--
-- users.must_change_password: a temporary password (temp1234) must be
-- changed on first login. Login step 2 refuses a user whose flag is
-- set until they change it through POST /api/login/change-password.
-- users.is_tenant_superadmin marks the one auto-created superadmin
-- per tenant, so the platform superadmin can find it to reset its
-- password. The platform superadmin can also change that password.
--
-- Deleting a tenant is a soft delete: tenants.status becomes
-- 'deleted' and every user in that tenant is disabled, so nobody can
-- log in any more. The data is kept, so a mistaken delete can be
-- undone by the platform superadmin (set the status back to active
-- and re-enable the users). The platform tenant itself can never be
-- deleted.

ALTER TABLE tenants ADD COLUMN IF NOT EXISTS slug text;
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS platform_email text;
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS is_platform boolean NOT NULL DEFAULT false;

-- Unique indexes (not constraints) so the pre-existing rows, which
-- have NULL in both columns, are left alone: PostgreSQL treats NULLs
-- as distinct in a unique index.
CREATE UNIQUE INDEX IF NOT EXISTS ux_tenants_slug ON tenants (slug);
CREATE UNIQUE INDEX IF NOT EXISTS ux_tenants_platform_email ON tenants (platform_email);

COMMENT ON COLUMN tenants.slug IS
    'Superadmin: short name for the tenant, first word of the name, lower-cased ("Meta Technologies" -> "meta"). Unique; a clash gets a number ("meta2").';
COMMENT ON COLUMN tenants.platform_email IS
    'Superadmin: the email the platform gives the tenant when it has none of its own, <slug>@unesolutions.co.uk (e.g. meta@unesolutions.co.uk).';
COMMENT ON COLUMN tenants.is_platform IS
    'Superadmin: true only for the platform''s own tenant (UNESolutions), where the platform superadmin user lives.';

ALTER TABLE users ADD COLUMN IF NOT EXISTS must_change_password boolean NOT NULL DEFAULT false;
ALTER TABLE users ADD COLUMN IF NOT EXISTS is_tenant_superadmin boolean NOT NULL DEFAULT false;

COMMENT ON COLUMN users.must_change_password IS
    'Superadmin: true while a temporary password (temp1234) is in force. Login step 2 refuses the user until the password is changed.';
COMMENT ON COLUMN users.is_tenant_superadmin IS
    'Superadmin: true for the one auto-created superadmin per tenant, so the platform superadmin can find it to reset its password.';
