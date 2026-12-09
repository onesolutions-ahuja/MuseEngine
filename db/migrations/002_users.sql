-- MuseEngine — 002_users
-- Phase 2 (Module 1 Login, start of Module 4 Users).
--
-- users is the start of Module 4. It is a TENANT table: every row carries
-- tenant_id, row-level security is enabled AND forced, and the policy only
-- matches the tenant set on the transaction (SET LOCAL app.tenant_id).
--
-- One email belongs to exactly one tenant. That rule is enforced twice:
--   * user_directory (migration 001) maps one case-folded email to one
--     tenant_id and user_id, and is what login step 1 reads.
--   * users.email_normalized is UNIQUE across all tenants, so the same
--     email can never be registered in a second tenant.
-- A user is created by inserting BOTH rows (users, then user_directory)
-- in one transaction. Module 4 (users management) will own that in a
-- later phase; for now the test helper and the seed steps in the README
-- do it directly.
--
-- password_hash holds a PBKDF2-SHA256 hash, never a plain password.
-- Format (see PasswordHasher): pbkdf2-sha256$<iterations>$<salt>$<hash>.
-- The API never returns this column.
--
-- Grants: this migration does not GRANT anything, because the app role
-- name differs per environment. The operator (or the test setup) must
-- grant the app role SELECT on user_directory and SELECT/INSERT/UPDATE
-- on users. Local dev runs as the postgres user, so no grant is needed
-- there. The app role must never be given BYPASSRLS and must not own
-- the tables.

CREATE TABLE IF NOT EXISTS users (
    tenant_id        uuid        NOT NULL REFERENCES tenants (id),
    id               uuid        NOT NULL DEFAULT gen_random_uuid(),
    email            text        NOT NULL,
    email_normalized text        NOT NULL GENERATED ALWAYS AS (lower(trim(email))) STORED,
    password_hash    text        NOT NULL,
    status           text        NOT NULL DEFAULT 'active'
                                 CHECK (status IN ('active', 'disabled')),
    created_at       timestamptz NOT NULL DEFAULT now(),
    updated_at       timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id),
    UNIQUE (email_normalized)
);

COMMENT ON TABLE users IS
    'Module 4 start: one row per user, in exactly one tenant. Login step 2 checks password_hash. Tenant table: RLS forced.';

CREATE INDEX IF NOT EXISTS ix_users_tenant_id
    ON users (tenant_id);

ALTER TABLE users ENABLE ROW LEVEL SECURITY;
ALTER TABLE users FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation ON users;
CREATE POLICY tenant_isolation ON users
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);
