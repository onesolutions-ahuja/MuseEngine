-- MuseEngine — 006_app_registry
-- Unified published-app registry (Modules 5 + 7, merged).
--
-- This file REPLACES 005_app_switcher.sql (Module 7) and reconciles it
-- with 005_store.sql (Module 5). The two parallel modules each created
-- their own apps table, and they conflicted:
--
--   * Module 7 (App Switcher): slug-based. slug is unique per tenant
--     and is the app's address: the app opens at /apps/<slug>.
--     Landing page and per-app token lifetime live in app_settings,
--     with a config jsonb for the rest of App Settings.
--   * Module 5 (App Store): name-based. name is unique per tenant and
--     is how the Store looks an app up; publisher_tenant_id says who
--     published it; source_package_id / source_package_version say
--     which Store package an installed app came from; is_live is the
--     app-level live flag.
--
-- UNIFIED apps table — one row per app in a tenant, both keys kept:
--   * slug            Module 7 launch address, UNIQUE (tenant_id, slug)
--   * name            Module 5 machine name, UNIQUE (tenant_id, name)
--   * label, description
--   * source          'own' (made in this tenant's App Studio) or
--                     'store' (installed from the App Store)
--   * publisher_tenant_id   Module 5: who published it. For an own
--                     app this is the tenant itself.
--   * source_package_id     Module 5: the Store package it came from,
--                     NULL for own apps. Plain uuid, NO foreign key:
--                     store_packages lives in Module 5's migration,
--                     which may run after this one.
--   * source_package_version Module 5: the installed package version.
--   * is_live         Module 5 app-level live flag. Set true when a
--                     version is published (PublishVersionAsync) and
--                     when the Store installer publishes the installed
--                     version; the App Switcher still decides "live"
--                     from app_publications, never from this flag
--                     alone, so the two can never disagree in a way
--                     the Switcher shows.
--   * created_by, created_at, updated_at, is_deleted (Module 7)
--
-- landing_page and token_lifetime_seconds are NOT duplicated onto
-- apps: their canonical home is app_settings (Module 7). Module 5's
-- 005_store.sql put them on apps; on final merge, drop those two
-- columns from 005_store.sql and change StoreStore to read them
-- from app_settings (join on tenant_id, app_id) and to write them
-- through the RegisterPublishedAppAsync seam, which already writes
-- app_settings. See docs/architecture.md "Module 5 merge notes".
--
-- app_versions: the Module 7 shape (composite FK (tenant_id, app_id)
-- REFERENCES apps (tenant_id, id) ON DELETE CASCADE, definition
-- DEFAULT '{}'), which is a strict superset of Module 5's shape
-- (single-column FK, definition NOT NULL). Version 0 is protected
-- and never deleted; edited versions are 1-10; saving version 11
-- deletes version 1 first (Module 5 rule, enforced by the Store).
--
-- app_publications: the union of both shapes. status is
-- ('live', 'superseded', 'failed', 'rolled_back', 'draft') — Module 7
-- uses live/superseded/failed, Module 5 uses live/rolled_back/draft.
-- bundle_uri is Module 7 (where the compiled bundle lives). is_live
-- defaults to false (Module 5 default; Module 7 always inserts it
-- explicitly). At most one live publication per app: the partial
-- unique index uq_app_publications_one_live.
--
-- Migration number: 006, so it runs AFTER Module 5's 005_store.sql
-- in filename order. It is written to be order-independent: every
-- CREATE is IF NOT EXISTS, and every column/index/constraint the
-- other module's table may lack is added with ADD COLUMN IF NOT
-- EXISTS / CREATE INDEX IF NOT EXISTS / guarded DO blocks, with a
-- backfill (slug from name, name from slug) for rows created by the
-- other module's table first. A fresh database gets the full
-- unified tables from the CREATE statements alone.
--
-- Every table here is a TENANT table: tenant_id first column of the
-- primary key, RLS enabled AND forced, policy matching the tenant
-- set on the transaction (SET LOCAL app.tenant_id).

-- ---------------------------------------------------------------- apps
CREATE TABLE IF NOT EXISTS apps (
    tenant_id              uuid NOT NULL REFERENCES tenants (id),
    id                     uuid NOT NULL DEFAULT gen_random_uuid(),
    slug                   text NOT NULL,
    name                   text NOT NULL,
    label                  text NOT NULL,
    description            text NOT NULL DEFAULT '',
    source                 text NOT NULL DEFAULT 'own'
                                   CHECK (source IN ('own', 'store')),
    publisher_tenant_id    uuid REFERENCES tenants (id),
    source_package_id      uuid,
    source_package_version int,
    is_live                boolean NOT NULL DEFAULT false,
    created_by             uuid,
    created_at             timestamptz NOT NULL DEFAULT now(),
    updated_at             timestamptz NOT NULL DEFAULT now(),
    is_deleted             boolean NOT NULL DEFAULT false,
    PRIMARY KEY (tenant_id, id),
    UNIQUE (id)
);

COMMENT ON TABLE apps IS
    'Unified app registry (Modules 5 + 7): one row per app in a tenant. slug is the launch address (/apps/<slug>); name is the Store machine name. source_package_id has no FK: store_packages may be created after this migration. Writers: Module 3 Publisher, Module 5 Store installer, via the AppSwitcherService seam.';

-- Upgrade path: if Module 5's 005_store.sql ran first, its apps
-- table lacks slug/description/source/created_by/is_deleted (and
-- vice versa for a Module 7-first table lacking the Store columns).
ALTER TABLE apps ADD COLUMN IF NOT EXISTS slug text NOT NULL DEFAULT '';
ALTER TABLE apps ADD COLUMN IF NOT EXISTS name text NOT NULL DEFAULT '';
ALTER TABLE apps ADD COLUMN IF NOT EXISTS label text NOT NULL DEFAULT '';
ALTER TABLE apps ADD COLUMN IF NOT EXISTS description text NOT NULL DEFAULT '';
ALTER TABLE apps ADD COLUMN IF NOT EXISTS source text NOT NULL DEFAULT 'own';
ALTER TABLE apps ADD COLUMN IF NOT EXISTS publisher_tenant_id uuid REFERENCES tenants (id);
ALTER TABLE apps ADD COLUMN IF NOT EXISTS source_package_id uuid;
ALTER TABLE apps ADD COLUMN IF NOT EXISTS source_package_version int;
ALTER TABLE apps ADD COLUMN IF NOT EXISTS is_live boolean NOT NULL DEFAULT false;
ALTER TABLE apps ADD COLUMN IF NOT EXISTS created_by uuid;
ALTER TABLE apps ADD COLUMN IF NOT EXISTS created_at timestamptz NOT NULL DEFAULT now();
ALTER TABLE apps ADD COLUMN IF NOT EXISTS updated_at timestamptz NOT NULL DEFAULT now();
ALTER TABLE apps ADD COLUMN IF NOT EXISTS is_deleted boolean NOT NULL DEFAULT false;

-- Backfill the two keys from each other for rows the other
-- module created first: a Store app has a name but no slug, a
-- Switcher app has a slug but no name. Slugify the name:
-- lowercase FIRST (the pattern only keeps a-z, so an uppercase
-- letter would otherwise be replaced by a hyphen), then
-- non-alphanumerics become hyphens, trim hyphens.
UPDATE apps
SET slug = btrim(regexp_replace(lower(name), '[^a-z0-9]+', '-', 'g'), '-')
WHERE slug = '' AND name <> '';
UPDATE apps
SET name = slug
WHERE name = '' AND slug <> '';

-- The source check exists in the Module 7 table; a Module 5-first
-- table has none, so add it if missing.
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'apps'::regclass AND conname = 'apps_source_check'
    ) THEN
        ALTER TABLE apps
            ADD CONSTRAINT apps_source_check
            CHECK (source IN ('own', 'store'));
    END IF;
END
$$;

CREATE UNIQUE INDEX IF NOT EXISTS uq_apps_tenant_slug ON apps (tenant_id, slug);
CREATE UNIQUE INDEX IF NOT EXISTS uq_apps_tenant_name ON apps (tenant_id, name);
CREATE INDEX IF NOT EXISTS ix_apps_source_package ON apps (source_package_id);
CREATE INDEX IF NOT EXISTS ix_apps_source ON apps (tenant_id, source);

ALTER TABLE apps ENABLE ROW LEVEL SECURITY;
ALTER TABLE apps FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON apps;
CREATE POLICY tenant_isolation ON apps
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- ---------------------------------------------------------------- app_settings
CREATE TABLE IF NOT EXISTS app_settings (
    tenant_id              uuid NOT NULL REFERENCES tenants (id),
    app_id                 uuid NOT NULL,
    landing_page           text NOT NULL DEFAULT '',
    token_lifetime_seconds integer NOT NULL DEFAULT 14400 CHECK (token_lifetime_seconds > 0),
    config                 jsonb NOT NULL DEFAULT '{}'::jsonb,
    updated_at             timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, app_id),
    FOREIGN KEY (tenant_id, app_id) REFERENCES apps (tenant_id, id) ON DELETE CASCADE
);

COMMENT ON TABLE app_settings IS
    'Unified app settings (Module 7): one row per app. landing_page is the app default landing page (changeable in App Studio); token_lifetime_seconds is the per-app token lifetime from App Manager (platform token is 4 hours). This is the canonical home of landing_page / token_lifetime_seconds — Module 5 must read them from here, not from apps.';

ALTER TABLE app_settings ENABLE ROW LEVEL SECURITY;
ALTER TABLE app_settings FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON app_settings;
CREATE POLICY tenant_isolation ON app_settings
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- ---------------------------------------------------------------- app_versions
CREATE TABLE IF NOT EXISTS app_versions (
    tenant_id    uuid NOT NULL REFERENCES tenants (id),
    id           uuid NOT NULL DEFAULT gen_random_uuid(),
    app_id       uuid NOT NULL,
    version_no   integer NOT NULL CHECK (version_no >= 0),
    is_protected boolean NOT NULL DEFAULT false,
    definition   jsonb NOT NULL DEFAULT '{}'::jsonb,
    created_by   uuid,
    created_at   timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id),
    UNIQUE (id),
    UNIQUE (tenant_id, app_id, version_no),
    FOREIGN KEY (tenant_id, app_id) REFERENCES apps (tenant_id, id) ON DELETE CASCADE
);

COMMENT ON TABLE app_versions IS
    'Unified app versions (Modules 5 + 7): every saved version of an app. version_no is the Save version number; is_protected is version 0, the first version, which must never be deleted.';

-- Upgrade path: Module 5's table has a single-column FK
-- (app_id REFERENCES apps (id)); add the tenant-safe composite FK.
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'app_versions'::regclass
          AND conname = 'fk_app_versions_app_tenant'
    ) THEN
        ALTER TABLE app_versions
            ADD CONSTRAINT fk_app_versions_app_tenant
            FOREIGN KEY (tenant_id, app_id)
            REFERENCES apps (tenant_id, id) ON DELETE CASCADE;
    END IF;
END
$$;

CREATE INDEX IF NOT EXISTS ix_app_versions_app ON app_versions (tenant_id, app_id, version_no);

ALTER TABLE app_versions ENABLE ROW LEVEL SECURITY;
ALTER TABLE app_versions FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON app_versions;
CREATE POLICY tenant_isolation ON app_versions
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- ---------------------------------------------------------------- app_publications
CREATE TABLE IF NOT EXISTS app_publications (
    tenant_id    uuid NOT NULL REFERENCES tenants (id),
    id           uuid NOT NULL DEFAULT gen_random_uuid(),
    app_id       uuid NOT NULL,
    version_id   uuid NOT NULL,
    bundle_uri   text NOT NULL DEFAULT '',
    status       text NOT NULL DEFAULT 'live'
                         CHECK (status IN ('live', 'superseded', 'failed', 'rolled_back', 'draft')),
    is_live      boolean NOT NULL DEFAULT false,
    published_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id),
    UNIQUE (id),
    FOREIGN KEY (tenant_id, app_id) REFERENCES apps (tenant_id, id) ON DELETE CASCADE,
    FOREIGN KEY (tenant_id, version_id) REFERENCES app_versions (tenant_id, id) ON DELETE CASCADE
);

COMMENT ON TABLE app_publications IS
    'Unified app publications (Modules 5 + 7): one row per publish. is_live marks the version the App Runner serves now; at most one live publication per app (partial unique index), so going live and rolling back are pointer flips. status is the union of both modules: Module 7 live/superseded/failed, Module 5 live/rolled_back/draft.';

-- Upgrade path: Module 5's table lacks bundle_uri and has the
-- narrower status check ('live', 'rolled_back', 'draft').
ALTER TABLE app_publications ADD COLUMN IF NOT EXISTS bundle_uri text NOT NULL DEFAULT '';

DO $$
DECLARE
    c record;
BEGIN
    -- Drop any existing status check (Module 5's narrower one, or
    -- a stale copy), then add the unified one — but only if no
    -- status check exists at all.
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'app_publications'::regclass
          AND contype = 'c'
          AND pg_get_constraintdef(oid) LIKE '%status%'
          AND pg_get_constraintdef(oid) LIKE '%superseded%'
    ) THEN
        FOR c IN
            SELECT conname FROM pg_constraint
            WHERE conrelid = 'app_publications'::regclass
              AND contype = 'c'
              AND pg_get_constraintdef(oid) LIKE '%status%'
        LOOP
            EXECUTE 'ALTER TABLE app_publications DROP CONSTRAINT ' || quote_ident(c.conname);
        END LOOP;
        ALTER TABLE app_publications
            ADD CONSTRAINT chk_app_publications_status
            CHECK (status IN ('live', 'superseded', 'failed', 'rolled_back', 'draft'));
    END IF;
END
$$;

-- Upgrade path: Module 5's table has single-column FKs; add the
-- tenant-safe composite ones (guarded by name, so a fresh table
-- created above — which already has them inline — is untouched).
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'app_publications'::regclass
          AND conname = 'fk_app_publications_app_tenant'
    ) THEN
        ALTER TABLE app_publications
            ADD CONSTRAINT fk_app_publications_app_tenant
            FOREIGN KEY (tenant_id, app_id)
            REFERENCES apps (tenant_id, id) ON DELETE CASCADE;
    END IF;
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'app_publications'::regclass
          AND conname = 'fk_app_publications_version_tenant'
    ) THEN
        ALTER TABLE app_publications
            ADD CONSTRAINT fk_app_publications_version_tenant
            FOREIGN KEY (tenant_id, version_id)
            REFERENCES app_versions (tenant_id, id) ON DELETE CASCADE;
    END IF;
END
$$;

CREATE INDEX IF NOT EXISTS ix_app_publications_app ON app_publications (tenant_id, app_id, published_at DESC);
CREATE UNIQUE INDEX IF NOT EXISTS uq_app_publications_one_live
    ON app_publications (tenant_id, app_id) WHERE is_live;
-- Module 5's table created the same partial unique index under
-- the name ix_app_publications_one_live; 006's uq_ index replaces
-- it, so drop the duplicate (005 always runs before 006).
DROP INDEX IF EXISTS ix_app_publications_one_live;

ALTER TABLE app_publications ENABLE ROW LEVEL SECURITY;
ALTER TABLE app_publications FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON app_publications;
CREATE POLICY tenant_isolation ON app_publications
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- The Module 4 comment said app_permissions.app_id has no FK yet
-- because the apps table arrives later. It arrives here: link it now
-- (Module 5's migration does the same; guarded by name, so running
-- both is harmless).
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint WHERE conname = 'fk_app_permissions_app'
    ) THEN
        ALTER TABLE app_permissions
            ADD CONSTRAINT fk_app_permissions_app
            FOREIGN KEY (app_id) REFERENCES apps (id);
    END IF;
END
$$;
