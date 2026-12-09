-- MuseEngine — 007_company_setting
-- Phase 5 (Module 6 Company Setting).
--
-- Company Setting is just a table, like an object, non-deletable.
-- It is the @tenant system object: one record per tenant, with the
-- basics (tenant name, tenant id, tax number) and as many custom
-- fields as the tenant adds through the Object Manager. App Studio
-- calls its fields as @tenant.newfield, @tenant.logo, @tenant.name.
--
-- The tenant object itself is created by the Company Setting service
-- the first time a tenant opens Company Setting (one objects row per
-- tenant, one record in the shared records table). Nothing is seeded
-- here, because objects and records are per-tenant rows, not schema.
--
-- The one schema change in this migration is the reserved-name rule
-- on objects. Migration 004 refused 'tenant' and 'credential' as
-- object API names outright, so the @tenant and @credential roots
-- could never be ambiguous. The tenant system object needs the name
-- 'tenant' anyway, so the rule now reads: a custom object may never
-- use a reserved name; a system object may. The code still refuses
-- reserved names for user-created objects (ApiNames.ValidateObjectApiName),
-- so this CHECK is the second wall, not the only one.
--
-- Every table touched here keeps the tenancy rules from earlier
-- migrations: tenant_id first column, RLS enabled and forced.

DO $$
DECLARE
    cname text;
BEGIN
    SELECT conname INTO cname
    FROM pg_constraint
    WHERE conrelid = 'objects'::regclass
      AND contype = 'c'
      AND pg_get_constraintdef(oid) LIKE '%tenant%';
    IF cname IS NOT NULL THEN
        EXECUTE 'ALTER TABLE objects DROP CONSTRAINT ' || quote_ident(cname);
    END IF;
END $$;

ALTER TABLE objects ADD CONSTRAINT objects_reserved_api_name_check
    CHECK ((api_name <> 'tenant' AND api_name <> 'credential') OR is_system);

COMMENT ON CONSTRAINT objects_reserved_api_name_check ON objects IS
    'Module 6: reserved API names (tenant, credential) are only allowed for system objects. Custom objects can never use them, so @tenant and @credential stay unambiguous.';
