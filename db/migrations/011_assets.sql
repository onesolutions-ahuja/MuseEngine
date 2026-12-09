-- MuseEngine — 011_assets
-- Assets library: where image (and other) files live.
--
-- Until now images were only "asset URLs" in comments and docs, with
-- nothing storing them: the builder referred to an assets-library URL
-- that did not exist, and the only real choice was an @ field holding
-- a URL. This table is the library: one row per uploaded file in a
-- tenant, and the file itself on disk under the assets root
-- (<root>/<tenant-id>/<asset-id>.<ext>), written by the Assets
-- module. The URL the builder and the resolver use is
-- /api/assets/<id> — never a path on disk, so a file can never be
-- reached outside its tenant.
--
-- What is stored:
--   * assets: id, tenant_id, name (the file name the user gave it),
--     mime_type, size_bytes, storage_key (the relative path under the
--     assets root), created_by, created_at. The bytes live on disk,
--     not in the database, so the database never gets heavy.
--   * No delete of the file without the row, and no row without the
--     file: the service removes both, in one call.
--
-- Every table here is a TENANT table: tenant_id first column of the
-- primary key, RLS enabled AND forced, policy matching the tenant set
-- on the transaction (SET LOCAL app.tenant_id).

-- --------------------------------------------------- assets
CREATE TABLE IF NOT EXISTS assets (
    tenant_id    uuid NOT NULL REFERENCES tenants (id),
    id           uuid NOT NULL DEFAULT gen_random_uuid(),
    name         text NOT NULL,
    mime_type    text NOT NULL,
    size_bytes   bigint NOT NULL CHECK (size_bytes >= 0),
    storage_key  text NOT NULL,
    created_by   uuid,
    created_at   timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id),
    UNIQUE (id)
);

COMMENT ON TABLE assets IS
    'Assets library: one row per uploaded file in a tenant. The bytes live on disk under <assets-root>/<tenant-id>/<asset-id>.<ext>; the builder uses /api/assets/<id>, never a disk path.';

CREATE INDEX IF NOT EXISTS ix_assets_tenant_created
    ON assets (tenant_id, created_at DESC);

ALTER TABLE assets ENABLE ROW LEVEL SECURITY;
ALTER TABLE assets FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation ON assets;
CREATE POLICY tenant_isolation ON assets
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);
