-- MuseEngine — 005_store
-- Phase 5 (Module 5 App Store).
--
-- Global packages: a platform developer Publishes Global, listing an
-- app on the App Store so other tenants can install it. store_packages
-- and store_package_versions are GLOBAL tables (no tenant_id, no RLS):
-- every tenant reads the same listings. A package version holds the
-- whole app definition as JSON (see StoreModels.PackageDefinition):
-- pages, code, required objects/fields and required data.
--
-- Install does two things, and never deletes anything:
--   1. The published version: the required objects and fields are
--      upserted into the tenant (reuse if they exist, add if not) and
--      the required data is upserted the same way (match on a unique
--      or indexed field: update if found, insert if not).
--   2. An editable copy: the tenant gets their own app row plus
--      version 0 of the app definition. Version 0 is protected and
--      never deleted. Editing in App Studio saves versions 1 to 10;
--      saving version 11 deletes version 1 first.
-- No global updates: when the publisher releases a new package
-- version, a tenant's edited copy is NOT touched. Installing the
-- newer version only upserts the data and adds the new definition
-- as a new, not-live version the tenant can adopt or ignore.
--
-- The app registry (apps, app_versions, app_publications) is NOT in
-- this file: it lives in 006_app_registry.sql, the unified registry
-- shared by Module 5 (Store) and Module 7 (App Switcher). This file
-- only creates the global package tables.

-- ------------------------------------------------------------ packages
CREATE TABLE IF NOT EXISTS store_packages (
    id                  uuid NOT NULL DEFAULT gen_random_uuid(),
    name                text NOT NULL,
    label               text NOT NULL,
    description         text NOT NULL DEFAULT '',
    publisher_tenant_id uuid NOT NULL REFERENCES tenants (id),
    publisher_name      text NOT NULL DEFAULT '',
    is_listed           boolean NOT NULL DEFAULT true,
    created_at          timestamptz NOT NULL DEFAULT now(),
    updated_at          timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (id),
    UNIQUE (name)
);

COMMENT ON TABLE store_packages IS
    'Module 5: App Store listings. Global table, no RLS: every tenant reads the same packages. name is unique across the platform.';

CREATE TABLE IF NOT EXISTS store_package_versions (
    id           uuid NOT NULL DEFAULT gen_random_uuid(),
    package_id   uuid NOT NULL REFERENCES store_packages (id),
    version_no   int NOT NULL CHECK (version_no >= 1),
    definition   jsonb NOT NULL,
    created_by   uuid,
    created_at   timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (id),
    UNIQUE (package_id, version_no)
);

COMMENT ON TABLE store_package_versions IS
    'Module 5: one version of a Store package. definition is the whole app definition as JSON (pages, code, required objects/fields, required data). Global table, no RLS.';

-- -----------------------------------------------------------------
-- App registry (apps, app_versions, app_publications) is NOT here:
-- on merge it moved to 006_app_registry.sql, which owns the unified
-- registry shared by Module 5 (Store) and Module 7 (App Switcher).
-- StoreStore reads landing_page / token_lifetime_seconds from
-- app_settings (joined), not from apps. The fk_app_permissions_app
-- link is also added by 006.
