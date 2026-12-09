-- MuseEngine — 001_initial
-- Phase 1 foundations. PostgreSQL 16+.
--
-- Tenancy rule (from the architecture plan):
--   * One database, one schema. Every tenant row carries tenant_id.
--   * tenants and user_directory are GLOBAL tables (no row-level security).
--     user_directory is only used by login step 1: it maps one email,
--     case-folded, to exactly one tenant.
--   * audit_log is a TENANT table. Row-level security is enabled AND forced,
--     so even the table owner cannot read another tenant's rows. The app
--     database role must never be given BYPASSRLS and must not own the tables.
--     Migrations run as a separate owner role.
--   * The data layer opens a transaction and runs
--         SET LOCAL app.tenant_id = '<tenant id from the token>'
--     before any query. SET LOCAL ends with the transaction, so connection
--     pooling stays safe. A query that forgets its tenant filter still only
--     sees the current tenant's rows, because the RLS policy filters it.
--
-- How to apply (local): psql "$DATABASE_URL" -f db/migrations/001_initial.sql
-- The Platform API can also apply it: dotnet run --project src/Platform.Api -- --migrate

CREATE EXTENSION IF NOT EXISTS pgcrypto;

-- ---------------------------------------------------------------------------
-- Global tables: no RLS. Never put tenant data in these tables.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS tenants (
    id          uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
    name        text        NOT NULL,
    status      text        NOT NULL DEFAULT 'active',
    plan        text        NOT NULL DEFAULT 'standard',
    data_key_id text,
    created_at  timestamptz NOT NULL DEFAULT now(),
    updated_at  timestamptz NOT NULL DEFAULT now()
);

COMMENT ON TABLE tenants IS 'One row per tenant (customer company). Global table, no RLS.';

-- One email belongs to exactly one tenant. The stored normalised column makes
-- the match case-insensitive: "User@Example.com" and "user@example.com" are
-- the same login. A login that cannot find an email must get the same reply
-- as a wrong password, so nobody can test which emails exist.
CREATE TABLE IF NOT EXISTS user_directory (
    id               uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
    email            text        NOT NULL,
    email_normalized text        NOT NULL GENERATED ALWAYS AS (lower(trim(email))) STORED,
    tenant_id        uuid        NOT NULL REFERENCES tenants (id),
    user_id          uuid        NOT NULL,
    created_at       timestamptz NOT NULL DEFAULT now(),
    UNIQUE (email_normalized),
    UNIQUE (tenant_id, user_id)
);

COMMENT ON TABLE user_directory IS 'Login step 1 only: email (case-folded) -> tenant_id and user_id. Global table, no RLS.';

CREATE INDEX IF NOT EXISTS ix_user_directory_tenant_id
    ON user_directory (tenant_id);

-- ---------------------------------------------------------------------------
-- Tenant tables: RLS enabled and forced.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS audit_log (
    tenant_id  uuid        NOT NULL,
    id         uuid        NOT NULL DEFAULT gen_random_uuid(),
    user_id    uuid,
    action     text        NOT NULL,
    entity_type text       NOT NULL,
    entity_id  text        NOT NULL,
    details    jsonb       NOT NULL DEFAULT '{}'::jsonb,
    created_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id)
);

COMMENT ON TABLE audit_log IS 'Who changed what metadata, and when. Tenant table: RLS forced.';

CREATE INDEX IF NOT EXISTS ix_audit_log_created_at
    ON audit_log (tenant_id, created_at DESC);

ALTER TABLE audit_log ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit_log FORCE ROW LEVEL SECURITY;

-- A row is visible only when its tenant_id matches the tenant set on the
-- current transaction. NULLIF handles the case where no tenant was set:
-- the comparison is then false for every row, so an unset tenant sees
-- nothing instead of failing with a cast error.
DROP POLICY IF EXISTS tenant_isolation ON audit_log;
CREATE POLICY tenant_isolation ON audit_log
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- ---------------------------------------------------------------------------
-- Migration bookkeeping (global, no RLS). MigrationRunner records each
-- applied file here, so a migration is never applied twice.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS schema_migrations (
    version    text        PRIMARY KEY,
    applied_at timestamptz NOT NULL DEFAULT now()
);
