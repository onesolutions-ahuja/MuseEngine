-- MuseEngine — 008_named_credentials
-- Phase 5/11 (Module 8 Named Credentials).
--
-- Like Salesforce Named Credentials and HTTP callout. A credential is
-- a reusable connection to an outside API — Uber, Deliveroo, Gmail and
-- so on — that an app calls by its API id, for example @credential.uber.
-- The credential is also a table (a system object, like tenant):
-- one record per credential, non-deletable as an object, and its API
-- name is the call key, so it can never change once anything uses it.
--
-- How it works:
--   * named_credentials: one row per credential in a tenant.
--     api_name is auto-created from the label (Uber -> uber) and is
--     unique per tenant. auth_type is one of the known types (checked
--     in code): oauth2_authorization_code, oauth2_client_credentials,
--     api_key, basic, bearer. endpoint_url is the base URL of the
--     outside API. token_url, authorization_url, scopes and
--     api_key_header are the OAuth / API-key settings, stored in the
--     open because they are not secrets.
--   * credential_secrets: one row per secret value (client_secret,
--     private key, access_token, refresh_token, api_key, password).
--     The value is stored encrypted (ciphertext bytea) with the
--     tenant's data key — envelope encryption, one data key per
--     tenant, master key in the key vault. Secrets are NEVER stored
--     in records.data and are NEVER returned to the browser.
--   * credential_oauth_states: one row per in-flight OAuth
--     authorization-code flow. state is the random token sent to the
--     provider; code_verifier (PKCE) is stored encrypted like any
--     secret; a state can be used once and expires after 10 minutes.
--   * Usage is recorded in metadata_dependencies (target object
--     "credential", target field = credential api_name), the same
--     table Module 2 uses for fields. Deleting a credential is
--     refused while any app version uses it — including old saved
--     versions, not just the live one — and the error lists the apps
--     and versions, so the user knows what to remove first. The
--     Named Credential object itself can never be deleted: there is
--     no endpoint for it, and is_system / is_deletable say so.
--
-- Every table here is a TENANT table: tenant_id first column of the
-- primary key, RLS enabled AND forced, policy matching the tenant set
-- on the transaction (SET LOCAL app.tenant_id).

-- --------------------------------------------------- named_credentials
CREATE TABLE IF NOT EXISTS named_credentials (
    tenant_id        uuid NOT NULL REFERENCES tenants (id),
    id               uuid NOT NULL DEFAULT gen_random_uuid(),
    api_name         text NOT NULL,
    label            text NOT NULL,
    auth_type        text NOT NULL
                     CHECK (auth_type IN (
                         'oauth2_authorization_code',
                         'oauth2_client_credentials',
                         'api_key',
                         'basic',
                         'bearer')),
    endpoint_url     text NOT NULL,
    token_url        text,
    authorization_url text,
    scopes           text,
    api_key_header   text,
    is_system        boolean NOT NULL DEFAULT false,
    is_deletable     boolean NOT NULL DEFAULT true,
    created_at       timestamptz NOT NULL DEFAULT now(),
    updated_at       timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id),
    UNIQUE (tenant_id, api_name)
);

COMMENT ON TABLE named_credentials IS
    'Module 8: one row per Named Credential in a tenant. api_name is the call key (@credential.<api_name>). Secrets live in credential_secrets, encrypted, never here.';

CREATE INDEX IF NOT EXISTS ix_named_credentials_tenant_id
    ON named_credentials (tenant_id);

ALTER TABLE named_credentials ENABLE ROW LEVEL SECURITY;
ALTER TABLE named_credentials FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation ON named_credentials;
CREATE POLICY tenant_isolation ON named_credentials
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- --------------------------------------------------- credential_secrets
CREATE TABLE IF NOT EXISTS credential_secrets (
    tenant_id     uuid NOT NULL REFERENCES tenants (id),
    credential_id uuid NOT NULL,
    name          text NOT NULL,
    ciphertext    bytea NOT NULL,
    key_id        text NOT NULL,
    created_at    timestamptz NOT NULL DEFAULT now(),
    updated_at    timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, credential_id, name),
    FOREIGN KEY (tenant_id, credential_id)
        REFERENCES named_credentials (tenant_id, id) ON DELETE CASCADE
);

COMMENT ON TABLE credential_secrets IS
    'Module 8: encrypted secret values for a Named Credential, one row per name. Ciphertext is AES-256-GCM under the tenant data key; the key id says which key wrapped it. Never returned to the browser.';

CREATE INDEX IF NOT EXISTS ix_credential_secrets_credential_id
    ON credential_secrets (tenant_id, credential_id);

ALTER TABLE credential_secrets ENABLE ROW LEVEL SECURITY;
ALTER TABLE credential_secrets FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation ON credential_secrets;
CREATE POLICY tenant_isolation ON credential_secrets
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

-- --------------------------------------------------- credential_oauth_states
CREATE TABLE IF NOT EXISTS credential_oauth_states (
    tenant_id               uuid NOT NULL REFERENCES tenants (id),
    id                      uuid NOT NULL DEFAULT gen_random_uuid(),
    credential_id           uuid NOT NULL,
    state                   text NOT NULL,
    code_verifier_ciphertext bytea NOT NULL,
    code_verifier_key_id    text NOT NULL,
    redirect_uri            text NOT NULL,
    created_at              timestamptz NOT NULL DEFAULT now(),
    expires_at              timestamptz NOT NULL,
    used_at                 timestamptz,
    PRIMARY KEY (tenant_id, id),
    UNIQUE (tenant_id, state),
    FOREIGN KEY (tenant_id, credential_id)
        REFERENCES named_credentials (tenant_id, id) ON DELETE CASCADE
);

COMMENT ON TABLE credential_oauth_states IS
    'Module 8: in-flight OAuth authorization-code flows. A state is single-use and expires after 10 minutes; the PKCE code verifier is stored encrypted.';

CREATE INDEX IF NOT EXISTS ix_credential_oauth_states_credential_id
    ON credential_oauth_states (tenant_id, credential_id);

ALTER TABLE credential_oauth_states ENABLE ROW LEVEL SECURITY;
ALTER TABLE credential_oauth_states FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation ON credential_oauth_states;
CREATE POLICY tenant_isolation ON credential_oauth_states
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);
