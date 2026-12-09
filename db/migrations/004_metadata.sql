-- MuseEngine — 004_metadata
-- Phase 4 (Module 2 Object Manager).
--
-- Same as Salesforce: objects, fields, field types, field sets. Every
-- object and every field has its own API name, auto-created from the
-- label on create (Sale Item -> sale_item) and then locked once
-- anything uses it. The stored data key is never the API name: values
-- live in records.data as JSONB keyed by a fixed field id (f_17), so
-- renaming a label never touches data, and a locked API name can never
-- be edited while an app uses it.
--
-- How it works:
--   * objects: one row per custom (or system) object in a tenant.
--     api_name is unique per tenant. is_system / is_deletable mark
--     the reserved system objects (tenant, credential), which can
--     never be deleted. name_field_id points at the object's Name
--     field, created automatically with the object.
--   * fields: one row per field. type is one of the known field types
--     (checked in code). storage_key is f_<sequence> — the key used
--     inside records.data. lookup_object_id points at the target
--     object for lookup fields. picklist_values holds the allowed
--     values for picklist fields. is_secret fields are write-only
--     through the API: their values are stored but never returned.
--   * field_sets / field_set_members: named, ordered groups of
--     fields, like Salesforce field sets.
--   * records: one row per record of a custom object. data is JSONB
--     keyed by storage_key. Hash-partitioned by tenant_id into 4
--     partitions so one tenant's growth never slows the others.
--     Deletes are soft (is_deleted), so a record can be restored and
--     its history kept.
--   * record_index: one row per indexed field value (indexed, unique
--     or lookup fields only). Filters, sorts and unique checks hit
--     this table, never the JSONB. Partial unique indexes enforce
--     unique fields at the database level as well as in code.
--   * metadata_dependencies: every object and field an app version,
--     field set or formula uses. Deleting a field (or editing its API
--     name) is refused while any row points at it — including old
--     saved versions, not just the live one. The error lists the
--     apps and versions that use it.
--
-- Reserved names: tenant and credential can never be used as object
-- API names (they are the @tenant and @credential roots). The check
-- lives in code (ApiNames.IsReserved), and the objects table refuses
-- them with a CHECK as a second wall.
--
-- Every table here is a TENANT table: tenant_id first column of the
-- primary key, RLS enabled AND forced, policy matching the tenant set
-- on the transaction (SET LOCAL app.tenant_id).

CREATE SEQUENCE IF NOT EXISTS metadata_field_seq;

-- ---------------------------------------------------------------- objects
CREATE TABLE IF NOT EXISTS objects (
    tenant_id    uuid NOT NULL REFERENCES tenants (id),
    id           uuid NOT NULL DEFAULT gen_random_uuid(),
    api_name     text NOT NULL,
    label        text NOT NULL,
    is_system    boolean NOT NULL DEFAULT false,
    is_deletable boolean NOT NULL DEFAULT true,
    name_field_id uuid,
    created_at   timestamptz NOT NULL DEFAULT now(),
    updated_at   timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id),
    UNIQUE (id),
    UNIQUE (tenant_id, api_name),
    CHECK (api_name <> 'tenant' AND api_name <> 'credential')
);

COMMENT ON TABLE objects IS
    'Module 2: one row per custom object in a tenant. api_name is auto-created from the label and locked once used. tenant and credential are reserved.';

CREATE INDEX IF NOT EXISTS ix_objects_api_name ON objects (tenant_id, api_name);

ALTER TABLE objects ENABLE ROW LEVEL SECURITY;
ALTER TABLE objects FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON objects;
CREATE POLICY tenant_isolation ON objects
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- ----------------------------------------------------------------- fields
CREATE TABLE IF NOT EXISTS fields (
    tenant_id        uuid NOT NULL REFERENCES tenants (id),
    id               uuid NOT NULL DEFAULT gen_random_uuid(),
    object_id        uuid NOT NULL REFERENCES objects (id),
    api_name         text NOT NULL,
    label            text NOT NULL,
    type             text NOT NULL,
    storage_key      text NOT NULL,
    required         boolean NOT NULL DEFAULT false,
    is_unique        boolean NOT NULL DEFAULT false,
    indexed          boolean NOT NULL DEFAULT false,
    lookup_object_id uuid REFERENCES objects (id),
    picklist_values  jsonb NOT NULL DEFAULT '[]'::jsonb,
    is_secret        boolean NOT NULL DEFAULT false,
    created_at       timestamptz NOT NULL DEFAULT now(),
    updated_at       timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id),
    UNIQUE (id),
    UNIQUE (tenant_id, object_id, api_name),
    UNIQUE (tenant_id, object_id, storage_key)
);

COMMENT ON TABLE fields IS
    'Module 2: one row per field. storage_key (f_17) is the key used inside records.data — never the API name, so labels can change freely.';

CREATE INDEX IF NOT EXISTS ix_fields_object ON fields (tenant_id, object_id);

ALTER TABLE fields ENABLE ROW LEVEL SECURITY;
ALTER TABLE fields FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON fields;
CREATE POLICY tenant_isolation ON fields
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- The object's Name field is created with the object; the link is set
-- by the service after the field insert. Added here so the column
-- exists even for objects created before this migration ran.
ALTER TABLE objects ADD CONSTRAINT fk_objects_name_field
    FOREIGN KEY (name_field_id) REFERENCES fields (id);

-- ------------------------------------------------------------- field sets
CREATE TABLE IF NOT EXISTS field_sets (
    tenant_id   uuid NOT NULL REFERENCES tenants (id),
    id          uuid NOT NULL DEFAULT gen_random_uuid(),
    object_id   uuid NOT NULL REFERENCES objects (id),
    api_name    text NOT NULL,
    label       text NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now(),
    updated_at  timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id),
    UNIQUE (id),
    UNIQUE (tenant_id, object_id, api_name)
);

COMMENT ON TABLE field_sets IS
    'Module 2: named, ordered groups of fields, like Salesforce field sets.';

ALTER TABLE field_sets ENABLE ROW LEVEL SECURITY;
ALTER TABLE field_sets FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON field_sets;
CREATE POLICY tenant_isolation ON field_sets
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

CREATE TABLE IF NOT EXISTS field_set_members (
    tenant_id    uuid NOT NULL REFERENCES tenants (id),
    field_set_id uuid NOT NULL REFERENCES field_sets (id),
    field_id     uuid NOT NULL REFERENCES fields (id),
    position     integer NOT NULL DEFAULT 0,
    PRIMARY KEY (tenant_id, field_set_id, field_id)
);

COMMENT ON TABLE field_set_members IS
    'Module 2: which fields a field set contains, and in what order.';

ALTER TABLE field_set_members ENABLE ROW LEVEL SECURITY;
ALTER TABLE field_set_members FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON field_set_members;
CREATE POLICY tenant_isolation ON field_set_members
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- ---------------------------------------------------------------- records
-- Hash-partitioned by tenant_id so one tenant's growth never slows the
-- others. Four partitions; more can be added later by splitting the
-- modulus (a data migration, not a code change).
CREATE TABLE IF NOT EXISTS records (
    tenant_id  uuid        NOT NULL REFERENCES tenants (id),
    object_id  uuid        NOT NULL REFERENCES objects (id),
    id         uuid        NOT NULL DEFAULT gen_random_uuid(),
    name       text        NOT NULL DEFAULT '',
    owner_id   uuid,
    created_by uuid,
    updated_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    is_deleted boolean     NOT NULL DEFAULT false,
    data       jsonb       NOT NULL DEFAULT '{}'::jsonb,
    PRIMARY KEY (tenant_id, id)
) PARTITION BY HASH (tenant_id);

COMMENT ON TABLE records IS
    'Module 2: one row per record of a custom object. data is JSONB keyed by storage_key (f_17), never by API name. Soft deletes only.';

CREATE TABLE IF NOT EXISTS records_p0 PARTITION OF records
    FOR VALUES WITH (MODULUS 4, REMAINDER 0);
CREATE TABLE IF NOT EXISTS records_p1 PARTITION OF records
    FOR VALUES WITH (MODULUS 4, REMAINDER 1);
CREATE TABLE IF NOT EXISTS records_p2 PARTITION OF records
    FOR VALUES WITH (MODULUS 4, REMAINDER 2);
CREATE TABLE IF NOT EXISTS records_p3 PARTITION OF records
    FOR VALUES WITH (MODULUS 4, REMAINDER 3);

CREATE INDEX IF NOT EXISTS ix_records_object ON records (tenant_id, object_id, created_at DESC);

ALTER TABLE records ENABLE ROW LEVEL SECURITY;
ALTER TABLE records FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON records;
CREATE POLICY tenant_isolation ON records
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- ------------------------------------------------------------ record_index
CREATE TABLE IF NOT EXISTS record_index (
    tenant_id uuid NOT NULL REFERENCES tenants (id),
    object_id uuid NOT NULL REFERENCES objects (id),
    field_id  uuid NOT NULL REFERENCES fields (id),
    record_id uuid NOT NULL,
    is_unique boolean NOT NULL DEFAULT false,
    val_text  text,
    val_num   numeric,
    val_date  timestamptz,
    val_ref   uuid,
    PRIMARY KEY (tenant_id, object_id, field_id, record_id),
    FOREIGN KEY (tenant_id, record_id) REFERENCES records (tenant_id, id)
);

COMMENT ON TABLE record_index IS
    'Module 2: one row per indexed field value. Filters, sorts and unique checks hit this table, never the JSONB.';

CREATE INDEX IF NOT EXISTS ix_record_index_text ON record_index (tenant_id, object_id, field_id, val_text);
CREATE INDEX IF NOT EXISTS ix_record_index_num ON record_index (tenant_id, object_id, field_id, val_num);
CREATE INDEX IF NOT EXISTS ix_record_index_date ON record_index (tenant_id, object_id, field_id, val_date);
CREATE INDEX IF NOT EXISTS ix_record_index_ref ON record_index (tenant_id, object_id, field_id, val_ref);

-- Unique fields are enforced at the database level too, one partial
-- unique index per value type. The indexes only cover rows where
-- is_unique is true, so two records may share a normal indexed value
-- (for example two sales with the same status) but never a unique one.
-- Deleted records lose their index rows on soft delete (the service
-- deletes them), so a deleted value can be reused.
CREATE UNIQUE INDEX IF NOT EXISTS ux_record_index_unique_text
    ON record_index (tenant_id, object_id, field_id, val_text) WHERE is_unique AND val_text IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS ux_record_index_unique_num
    ON record_index (tenant_id, object_id, field_id, val_num) WHERE is_unique AND val_num IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS ux_record_index_unique_date
    ON record_index (tenant_id, object_id, field_id, val_date) WHERE is_unique AND val_date IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS ux_record_index_unique_ref
    ON record_index (tenant_id, object_id, field_id, val_ref) WHERE is_unique AND val_ref IS NOT NULL;

ALTER TABLE record_index ENABLE ROW LEVEL SECURITY;
ALTER TABLE record_index FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON record_index;
CREATE POLICY tenant_isolation ON record_index
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- --------------------------------------------------- metadata_dependencies
CREATE TABLE IF NOT EXISTS metadata_dependencies (
    tenant_id              uuid NOT NULL REFERENCES tenants (id),
    id                     uuid NOT NULL DEFAULT gen_random_uuid(),
    consumer_type          text NOT NULL,
    consumer_id            uuid NOT NULL,
    consumer_version       integer NOT NULL DEFAULT 0,
    consumer_label         text NOT NULL DEFAULT '',
    target_object_api_name text NOT NULL,
    target_field_api_name  text,
    created_at             timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id)
);

COMMENT ON TABLE metadata_dependencies IS
    'Module 2: every object and field an app version, field set or formula uses. A field cannot be deleted and its API name cannot change while any row points at it — including old saved versions.';

CREATE INDEX IF NOT EXISTS ix_dependencies_target
    ON metadata_dependencies (tenant_id, target_object_api_name, target_field_api_name);

ALTER TABLE metadata_dependencies ENABLE ROW LEVEL SECURITY;
ALTER TABLE metadata_dependencies FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON metadata_dependencies;
CREATE POLICY tenant_isolation ON metadata_dependencies
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);
