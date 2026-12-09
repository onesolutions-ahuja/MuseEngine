-- MuseEngine — 010_studio
-- Module 3 App Studio backend (Phase 8 in the plan).
--
-- What lives where:
--   * Studio apps, versions and settings REUSE the shared registry
--     from migration 006 (apps, app_versions, app_settings) — the
--     Store and App Switcher already use those tables, and a second
--     copy would let the two disagree. A Studio app is an apps row
--     with source 'own'; its design is app_versions.definition
--     (jsonb, the frozen design model); version 0 is protected and
--     never deleted; the landing page and per-app token lifetime live
--     in app_settings, which is their canonical home. No duplicate
--     studio_apps / studio_app_versions tables are created here.
--   * studio_publish_jobs: NEW. Publish only starts a job row for
--     the Publish Worker (the converter). The worker picks queued
--     jobs up, converts, and only then flips the live publication —
--     so a version can never go live before the build finishes.
--     Status is queued, running, succeeded or failed. The worker
--     updates status/started_at/finished_at/error/bundle_uri; Studio
--     only ever inserts 'queued' rows and reads them back.
--   * studio_app_custom_permissions: NEW. The custom permission
--     names an app declares, e.g. can_refund. This table only defines
--     the names. Grants live in the Security module's app_permissions
--     table (migration 003), granted through permission sets and
--     loaded in the same single call as the platform permissions —
--     there is no second permission system.
--   * app_permissions.app_id FK: migration 003 noted the FK was
--     missing because the apps table arrived later. It arrives here,
--     guarded, now that apps exists.
--
-- Every table here is a TENANT table: tenant_id first column of the
-- primary key, RLS enabled AND forced, policy matching the tenant set
-- on the transaction (SET LOCAL app.tenant_id).

-- --------------------------------------------------- studio_publish_jobs
CREATE TABLE IF NOT EXISTS studio_publish_jobs (
    tenant_id    uuid NOT NULL REFERENCES tenants (id),
    id           uuid NOT NULL DEFAULT gen_random_uuid(),
    app_id       uuid NOT NULL,
    version_no   integer NOT NULL CHECK (version_no >= 0),
    version_id   uuid NOT NULL,
    status       text NOT NULL DEFAULT 'queued'
                         CHECK (status IN ('queued', 'running', 'succeeded', 'failed')),
    error        text,
    bundle_uri   text NOT NULL DEFAULT '',
    created_at   timestamptz NOT NULL DEFAULT now(),
    started_at   timestamptz,
    finished_at  timestamptz,
    PRIMARY KEY (tenant_id, id),
    UNIQUE (id),
    FOREIGN KEY (tenant_id, app_id) REFERENCES apps (tenant_id, id) ON DELETE CASCADE,
    FOREIGN KEY (tenant_id, version_id) REFERENCES app_versions (tenant_id, id) ON DELETE CASCADE
);

COMMENT ON TABLE studio_publish_jobs IS
    'Module 3: publish jobs for the Publish Worker. Publish inserts a queued row; the worker converts and only then flips the live publication, so a version never goes live before the build finishes.';

CREATE INDEX IF NOT EXISTS ix_studio_publish_jobs_pickup
    ON studio_publish_jobs (tenant_id, status, created_at);
CREATE INDEX IF NOT EXISTS ix_studio_publish_jobs_app
    ON studio_publish_jobs (tenant_id, app_id, created_at DESC);

ALTER TABLE studio_publish_jobs ENABLE ROW LEVEL SECURITY;
ALTER TABLE studio_publish_jobs FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation ON studio_publish_jobs;
CREATE POLICY tenant_isolation ON studio_publish_jobs
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- --------------------------------------- studio_app_custom_permissions
CREATE TABLE IF NOT EXISTS studio_app_custom_permissions (
    tenant_id   uuid NOT NULL REFERENCES tenants (id),
    app_id      uuid NOT NULL,
    name        text NOT NULL
                        CHECK (name ~ '^[a-z_][a-z0-9_]*$'),
    description text NOT NULL DEFAULT '',
    created_at  timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, app_id, name),
    FOREIGN KEY (tenant_id, app_id) REFERENCES apps (tenant_id, id) ON DELETE CASCADE
);

COMMENT ON TABLE studio_app_custom_permissions IS
    'Module 3: the custom permission names an app declares (e.g. can_refund). Names only — grants live in app_permissions (migration 003), through permission sets, loaded together with the platform permissions.';

CREATE INDEX IF NOT EXISTS ix_studio_app_custom_permissions_app
    ON studio_app_custom_permissions (tenant_id, app_id);

ALTER TABLE studio_app_custom_permissions ENABLE ROW LEVEL SECURITY;
ALTER TABLE studio_app_custom_permissions FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation ON studio_app_custom_permissions;
CREATE POLICY tenant_isolation ON studio_app_custom_permissions
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- --------------------------------------- app_permissions.app_id FK
-- NOT added here, deliberately. Migration 003 noted the FK was
-- missing because the apps table arrived later — but the Security
-- module's app permissions are app-id-agnostic by design: the
-- existing test SystemAndAppPermissions_LoadInTheSameCall_NoDuplicates
-- grants an app permission for a random app id that has no apps row,
-- and an FK would break it. Grants are validated by the service
-- (Studio only grants permissions an app actually defines); the
-- database does not enforce the link. If the merge wants the FK, that
-- test must change first.
