# MuseEngine

A multi-tenant platform. One URL for all tenants. A user logs in, goes to
App Studio, builds apps with a page builder and VB6-style code, and publishes
them for their own tenant. A platform developer can also publish globally to
the App Store, and other tenants can install that app.

This is a fresh, separate project. It is built from the architecture plan
for Modules 1–8 only. Modules 9–12 (Named Devices, Schedule Task List,
Records, Data Loader) are planned later and are not in this repo yet.

## Tech

- **Backend:** C# (.NET 10), ASP.NET Core, one modular monolith
  (`src/Platform.Api`), plus `PublishWorker` (the converter) and
  `AppRunner` (runs published apps)
- **Frontend:** React 19 + TypeScript, Vite (`client/`)
- **Database:** PostgreSQL 16, one database, one schema, row-level security
  (RLS) on every tenant table
- **Cache / sessions:** Redis (placeholder config in Phase 1)
- **Secrets:** per-tenant data keys, master key in a key vault
  (placeholder in Phase 1 — see `src/Shared/Infrastructure/Security/`)

User code is VB6-style code only. The converter translates UI actions to
TypeScript automatically in the background; the user never writes TypeScript.
Built-in functions map to the C# a developer would write by hand — for
example `Today()` becomes `DateTime.Today` and
`Format(d, "dd/MM/yyyy")` becomes `d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)`.
There is no shortcut helper library for them.

## Project structure

```text
MuseEngine.sln
src/
  Platform.Api/                 ASP.NET Core host; one project per module
  Modules/
    Identity/                   Module 1 — Login / Tenant
    Metadata/                   Module 2 — Object Manager
    Studio/                     Module 3 — App Studio
    Security/                   Module 4 — Users, roles, permissions
    Store/                      Module 5 — App Store
    CompanySetting/             Module 6 — Company Setting (@tenant)
    AppSwitcher/                Module 7 — App Switcher
    NamedCredentials/           Module 8 — Named Credentials (@credential)
  PublishWorker/                Background worker: runs the converter (Publish)
  AppRunner/                    Runs published apps, checks app tokens
  Shared/
    Infrastructure/             Tenant-scoped database access, RLS, audit log,
                                key-vault and Redis placeholders, migrations
    DataResolver/               @path parser (@sale.item.categoryname) — skeleton
    CodeEngine/                 VB6-style code compiler — skeleton
tests/
  Platform.Tests/               Unit tests + the tenant-isolation RLS test
db/
  migrations/001_initial.sql   tenants, user_directory, audit_log (RLS forced)
client/                         React 19 + TypeScript + Vite skeleton
docs/architecture.md            How the plan maps to this repo, Phase 1 scope
.github/workflows/ci.yml       Build + test on every push / pull request
```

## Phase 5 status — Modules 5–8 merged, plus UI

Merged 2026-12-09 into this tree and pushed to GitHub main. The
per-module sections below were written in the isolated copies before
the merge, so their "not built yet" lists are pre-merge; the merged
state is:

- Module 5 App Store: migration 005_store.sql (packages only —
  its apps/app_versions/app_publications tables were stripped;
  006 owns the registry). StoreStore reads landing_page /
  token_lifetime_seconds from app_settings and writes apps
  through the unified registry (slug derived from the package
  name, source 'store', settings row written on install).
- Module 7 App Switcher: unified registry 006_app_registry.sql
  (slug + name both kept, app_settings holds landing page and
  token lifetime). Module 6 is 007_company_setting.sql, Module 8
  is 008_named_credentials.sql.
- UI: / is the marketing site (Coming Soon), /login is the
  two-step login page, /dashboard is the macOS-style admin area.
  The API stays at /api.
- WARNING: tenant isolation rests on RLS, and a PostgreSQL
  superuser bypasses RLS entirely, even when forced. The API now
  refuses to start as a superuser (see the startup guard in
  `StartupChecksHostedService`): the app must run as the limited
  app login `museengine_app` — see "Database logins" below.
  PermissionStore and StoreStore also filter by tenant id in SQL
  as a second line of defence.
- Still not built: Module 3 App Studio (page builder, converter,
  Publisher, App Runner), Modules 9–12.

## Superadmin status — platform superadmin, tenant superadmin auto-create

Built after the Modules 5–8 merge (`db/migrations/009_superadmin.sql`,
`src/Modules/Superadmin/`). Superadmin is a permission set, not a
separate login type. Two new system permissions (Module 4):

- `superadmin` — full access to every object and field, including any
  object or field created later, but only inside the holder's own
  tenant. Row-level security still confines every query to that
  tenant. It implies every tenant-scoped system permission
  (`manage_users`, `manage_objects`, and so on).
- `manage_tenants` — the platform hat: list, create and delete
  tenants, and reset a tenant superadmin's password. It is never
  implied by `superadmin`, so a tenant superadmin never holds it.

Two hats, never both at once:

- Platform hat: the support user, `support@unesolutions.co.uk`, in
  the platform tenant (UNESolutions), with the "Platform Superadmin"
  permission set. It manages the tenants list. Its token belongs to
  the platform tenant, so it sees no tenant business data (sales,
  customers, records).
- Tenant hat: a tenant superadmin logs in as
  `superadmin@<tenant short name>` — for example Meta Technologies
  becomes `superadmin@meta` — and sees only that tenant. The logs
  stay in that tenant, so the tenant can see what was done and by
  whom. Never `superadmin@gmail`: that address belongs to no tenant.

Tenant short name and email:

- `tenants.slug` is the first word of the tenant name, lower-cased,
  letters and digits only. It must be unique: a second tenant with
  the same first word gets a number (`meta2` for Meta Private
  Limited).
- `tenants.platform_email` is the email the platform gives the
  tenant when it has none of its own: `<slug>@unesolutions.co.uk`
  (for example `meta@unesolutions.co.uk`). Short on purpose: the full
  tenant name is too long to type.
- The tenant superadmin's login email is `superadmin@<slug>` by
  default. If the platform supplies an admin email when the tenant
  is created (for example the platform email above), that email is
  used as the superadmin login instead.

Temporary passwords: every superadmin starts on a freshly generated
temporary password (16 random letters and digits, a different one
per user — there is no shared default). It is returned once, when
the user is created or their password is reset, and must be changed
on first login. Login step 2 refuses a user whose
`must_change_password` flag is set (401, "Password change
required") and issues no token, until the password is changed
through `POST /api/login/change-password` (email + current password
+ new password, no token needed). The platform superadmin can also
reset a tenant superadmin's password: with no new password given, a
fresh random temporary password is generated and returned once.

Tenants table: only the platform superadmin can create, delete or
list tenants (`GET/POST /api/admin/tenants`,
`GET/DELETE /api/admin/tenants/{id}`,
`POST /api/admin/tenants/{id}/superadmin/reset-password`). A normal
tenant gets 403 and cannot see the tenants list at all. Deleting a
tenant is a soft delete: status becomes `deleted` and every user in
it is disabled, so nobody can log in any more; the data is kept.
The platform tenant itself can never be deleted.

One-time setup (fresh install, no login yet). Bootstrap is disabled
by default: it only runs when `MUSEENGINE_ALLOW_PLATFORM_BOOTSTRAP`
is `true`. Enable it for the one setup call, then unset it:

```powershell
$env:MUSEENGINE_ALLOW_PLATFORM_BOOTSTRAP = "true"
curl -X POST http://localhost:5000/api/admin/bootstrap
# Creates the platform tenant and support@unesolutions.co.uk on a
# freshly generated temporary password, returned once as
# "temporaryPassword" in the reply. A second call is refused with
# 409. Unset the flag when setup is done:
# $env:MUSEENGINE_ALLOW_PLATFORM_BOOTSTRAP = $null
curl -X POST http://localhost:5000/api/login/change-password `
  -H "Content-Type: application/json" `
  -d '{"email":"support@unesolutions.co.uk","currentPassword":"<temporaryPassword-from-bootstrap>","newPassword":"<a-new-password>"}'
```

Tests: `SuperadminTests.cs` (short name, permission rules, no
database), `SuperadminDbTests.cs` (bootstrap, tenant creation,
numbering, two hats, password reset, soft delete), and
`SuperadminApiTests.cs` (the same over real HTTP).

Not built yet: the Tenants screen in the dashboard is still a
"Coming soon" placeholder — it can now be wired to
`GET /api/admin/tenants`. Module 3 App Studio and Modules 9–12
are still to come.

## Phase 5 status — Module 5 App Store

Done in this step:

- Global packages (`db/migrations/005_store.sql`): `store_packages`
  and `store_package_versions` have no RLS — they are the shared
  catalogue every tenant reads. Publish Global lists an app there
  so other tenants can install it. A package name is unique across
  the platform; the same name by another tenant is refused with
  409. Publishing a new version of your own package adds version
  2, 3, … Unlist removes a package from the catalogue and blocks
  new installs.
- Tenant apps (`apps`, `app_versions`, `app_publications` in the
  same migration): RLS is enabled and forced, and the Store data
  layer also passes the tenant id explicitly on every read and
  write, as defence in depth — the API now refuses to start as a
  database superuser (which bypasses RLS). One live publication
  per app, enforced by a partial unique index. This is the app
  registry Module 3 App Studio and Module 7 App Switcher will
  share: Module 3 owns editing the app definition, Module 7 owns
  launching it.
- Install = upsert metadata and data + editable copy as version 0.
  Required objects and fields are reused when they already exist
  and added when they do not; match fields are forced indexed on
  creation. Required data rows are matched on an indexed text
  field: update if one matches, insert if none, error if more than
  one matches. Nothing is ever deleted by an install. Installing
  the same package version twice is a no-op that returns the
  existing app.
- Versioning: the first installed version is version 0, protected
  and never deleted (delete is refused with 409), and it is the
  live published version. Edited versions are 1 to 10; saving the
  11th deletes version 1 first, so at most 10 non-protected
  versions are kept. When the publisher releases a new version,
  installing it only adds the new definition as a new, not-live
  version — the tenant's edited copy is never touched (no global
  updates). The tenant stays on their copy.
- First-install permissions: on a tenant with no permission sets
  at all, install creates a "Tenant Admin" base profile for the
  installer with full read/create/edit/delete on the required
  objects and read/edit on their fields, so the data upsert can
  run. As soon as permission sets exist, this never runs again.
- Endpoints (`/api/store/...`): list/get packages, Publish Global,
  unlist, install, list tenant apps, list/save/delete app versions.
  Publish needs `manage_store`, install and version changes need
  `manage_apps`; both use the Module 4 bootstrap (while nobody in
  the tenant holds the permission yet, any signed-in user may do
  it). 401 without a token, 403 without permission, 404 for a
  missing package/app/version, 409 for protected or conflicting.
- Hardening found by the live check: the Module 4 existence checks
  (`HasAnyPermissionSetsAsync`, `HasAnySystemPermissionHolderAsync`,
  `HasAnyManageUsersHolderAsync`) had no tenant filter in SQL and
  relied on RLS alone, so under the postgres superuser they saw
  another tenant's permission sets and wrongly skipped the
  first-install bootstrap. They now filter on
  `current_setting('app.tenant_id')` as well. The Store's own
  tenant reads/writes pass the tenant id explicitly for the same
  reason.
- Tests: `StoreDbTests` (12 tests: Publish Global v1 then v2, same
  name by another tenant refused, bad definition rejected, install
  creates app + v0 protected/live with upserted data, install
  twice is idempotent, install updates an existing record instead
  of duplicating, install reuses an existing object/field, newer
  version does not touch the edited copy, delete v0 refused and
  delete v1 works, rotation saving version 11 deletes version 1,
  cross-tenant app not visible, unlist removes from the list and
  blocks install) and `StoreApiTests` (HTTP: 401 without a token,
  publish/install/versions flow across two tenants, install of an
  unknown package 404, publish with a bad definition 400).
  `dotnet test` still does not run in the small VM (vstest cannot
  connect to the test host, same as Phases 1–4), so the same
  behaviour was verified with a live HTTP test against local
  PostgreSQL: 19/19 checks passed (publish v1/v2, install with
  object/field/record upsert, idempotent re-install, v0 delete
  refused, rotation v1 deleted and v0 kept, v2 install adds a new
  version without touching the edited copy, seed record updated
  not duplicated, cross-tenant isolation). CI on GitHub is the
  real test check.

Not built yet (next phases, in plan order):

- Modules 3, 6, 7, 8 as working features
- The Data Resolver and Code Engine beyond their skeletons
- The converter (Publish), Publish Worker queue, App Runner loading
- Real key-vault and Redis wiring, blob storage, callout gateway

## Phase 5 status — Module 6 Company Setting

Done in this step:

- Company Setting is the `@tenant` system object: one `objects`
  row per tenant (`api_name="tenant"`, `is_system=true`,
  `is_deletable=false`) and one record in the shared `records`
  table. Base fields: `name` (auto Name field, required,
  indexed), `tenant_id` (text, required, unique, indexed; the
  tenant UUID as text, set by the platform, never changeable by a
  user), `tax_number` (text, optional). The company name also
  lives in the global `tenants` table, which is the source of
  truth; the record mirrors it, and the service syncs the stored
  name and `tenant_id` from `tenants` on read.
- Custom fields are added through the normal Module 2 Object
  Manager endpoints (gated on `manage_objects`; the unsafe-delete
  lock applies) and are then readable and writable as
  `@tenant.newfield`, e.g. `@tenant.company_logo`. The Company
  Setting service does not duplicate field creation.
- The `tenant` object can never be deleted: the service always
  refuses with 409, and the Object Manager already refuses
  system objects, so `DELETE /api/objects/tenant` returns 409.
- Migration `005_company_setting.sql` only relaxes the `objects`
  reserved-name CHECK so reserved names are allowed for system
  objects only (`(api_name <> 'tenant' AND api_name <>
  'credential') OR is_system`); the tenant object, its fields and
  its record are created by the service on first use, not seeded
  by the migration. User-created objects still cannot be called
  `tenant` or `credential`.
- Endpoints: `GET /api/company-setting` (record plus fields with
  `@tenant.<field>` paths), `PUT /api/company-setting` (bare JSON
  object of field values, partial updates merge), `GET
  /api/company-setting/fields`. Read is open to any signed-in
  user of the tenant (RLS confines it to the tenant's own
  record); edit needs the new system permission
  `manage_company_setting`, with the usual bootstrap — until
  anyone in the tenant holds it, the first user may edit.
  Changing `tenant_id` is refused with 400, an unknown field
  with 400, no token with 401, no permission with 403.
- Tests: the service against PostgreSQL (`CompanySettingDbTests`:
  migration 005 CHECK, object plus single record creation,
  idempotency, custom field read as `@tenant.*`, name sync to
  `tenants`, `tenant_id` change refused, unknown field refused,
  delete always refused, cross-tenant RLS isolation, edit
  permission bootstrap-then-deny, secret field never returned)
  and the endpoints over real HTTP (`CompanySettingApiTests`:
  401 without token, GET, PUT tax number, PUT `tenant_id`
  change → 400, PUT unknown field → 400, fields list, DELETE
  `/api/objects/tenant` → 409). `dotnet test` still does not run
  in the small VM (vstest cannot connect to the test host), so
  the same checks were verified with a live HTTP test against
  local PostgreSQL instead: 14/14 checks passed (login, GET/PUT,
  `tenant_id` change → 400, unknown field → 400, fields list,
  custom field added through the Object Manager and read back as
  `@tenant.company_logo`, DELETE tenant object → 409,
  cross-tenant read blocked — a second tenant sees only its own
  record). CI on GitHub is the real test check. Two bugs found
  by the live test and fixed in this step: the `tenant` object
  must be inserted with `is_system=true` (the CHECK only allows
  a reserved name when it is already true), and an unknown field
  in the PUT body is a 400, not a 404.

Not built yet (next phases, in plan order):

- Modules 3, 5, 7, 8 as working features
- The Data Resolver and Code Engine beyond their skeletons
- The converter (Publish), Publish Worker queue, App Runner loading
- Real key-vault and Redis wiring, blob storage, callout gateway

## Phase 5 status — Module 7 App Switcher (merged registry)

Done in this step:

- Unified published-app registry (`db/migrations/006_app_registry.sql`),
  merging Module 7 with Module 5 App Store: `apps`, `app_settings`,
  `app_versions`, `app_publications`. The two parallel modules each
  created their own `apps` table and they conflicted — Module 7 was
  slug-based, Module 5 was name-based with `publisher_tenant_id`,
  `source_package_id` and `is_live` — so the unified table keeps
  both keys: `slug` (unique per tenant, the launch address) and
  `name` (unique per tenant, the Store machine name), plus
  `publisher_tenant_id`, `source_package_id`,
  `source_package_version` and `is_live`. `landing_page` and
  `token_lifetime_seconds` live only in `app_settings`, not on
  `apps`. RLS is enabled and forced on every new table, and a
  partial unique index guarantees at most one live publication per
  app. Migration 006 is numbered to run after Module 5's
  `005_store.sql` and is order-independent: every CREATE is
  `IF NOT EXISTS` and missing columns/indexes are added with
  `ADD COLUMN IF NOT EXISTS`, with a backfill (slug from name, name
  from slug) for rows the other module's table created first.
  Module 5 merge notes (what the final merge must still do in
  `005_store.sql` / `StoreStore.cs`): it stays 005 and runs first;
  strip its `apps` / `app_versions` / `app_publications`
  definitions (006 now owns them), keep `store_packages` /
  `store_package_versions`, and change `StoreStore` to read
  `landing_page` / `token_lifetime_seconds` from `app_settings`
  and to write apps through the `RegisterPublishedAppAsync` seam.
  Also: 006 adds `fk_app_permissions_app`, so any test cleanup
  that deletes `apps` must delete `app_permissions` first (fixed
  in `AppSwitcherDbTests` / `AppSwitcherApiTests` here; Module 5's
  `StoreDbTests` cleanup needs the same fix on merge).
  The other parallel modules also used 005, so on final merge
  renumber them after 006: Module 6 to `007_company_setting.sql`,
  Module 8 to `008_named_credentials.sql` (Module 5 stays 005,
  this registry is 006). No `apps` table existed before this phase
  (Module 3 is not built yet), so Module 7 defines the registry
  the Module 3 Publisher and the Module 5 Store installer
  populate: they register apps and publish versions through
  `RegisterPublishedAppAsync` / `PublishAppVersionAsync`, which
  insert the app and its settings, then insert the version and flip
  the live pointer in one transaction (the old live publication
  becomes superseded). `RegisterPublishedAppAsync` also takes the
  optional Store fields (`name`, `publisherTenantId`,
  `sourcePackageId`, `sourcePackageVersion`); an own app defaults
  name to its slug and publisher to its own tenant. Publishing a
  version also sets the app-level `is_live` flag. App slugs are
  lowercase letters, digits and hyphens, starting with a letter or
  digit, at most 64 characters. Launch URL is `/apps/{slug}` (App
  Runner serves it later).
- WARNING, found while live-testing this merge (pre-existing,
  not caused by it): tenant isolation rests on RLS, and a
  PostgreSQL superuser bypasses RLS entirely, even when it is
  forced. Running the API as `postgres` (as `scripts/run-local.sh`
  did for local dev) made `GET /api/apps` list another tenant's
  app and made its get/launch answer 200 instead of 404. This is
  fixed: the API now refuses to start as a superuser
  (`StartupChecksHostedService`), and the scripts and connection
  strings use the limited app login `museengine_app` — see
  "Database logins" below. Run the API as the limited app role and
  it behaves correctly (other tenant's app: 404).
- The switcher itself: `GET /api/apps` lists the published apps the
  signed-in user may open for that tenant, `GET /api/apps/{id}` and
  `GET /api/apps/{id}/launch` return the launch target
  (`/apps/{slug}`), and `GET /api/apps/landing` returns the user's
  landing app, or `null` with `fallback: "setup"` and
  `setupUrl: "/setup"` when there is none. A landing app is set per
  user with `PUT /api/security/users/{userId}/landing-app`
  (`users.landing_app_id`, from Module 4); the caller may set their
  own, or an admin holding `manage_users` may set anyone's (while
  nobody holds `manage_users` yet, any signed-in user may, so the
  first admin can be set up). On login the user lands directly on
  their landing app instead of the normal home / platform settings
  page; with no landing app they land on the setup page.
- Who may open an app: a user holding the `manage_apps` system
  permission may open any app. If no `app_permissions` rows exist
  for an app at all, it is open to everyone in the tenant
  (default-open). Otherwise the user's effective app permissions
  must contain `"open"`. Landing resolution never errors on login:
  a missing, deleted, unpublished or not-openable landing app falls
  back to the setup page. An app the user may not open answers 404
  (the same as not found), so the list is the only place that
  reveals which apps exist.
- React shell (`client/src/AppSwitcher.tsx`): a single dropdown that
  fetches `/api/apps/landing` then `/api/apps` with the token from
  `localStorage['museengine_token']`. It redirects to the landing
  app only when the current path is `/` (so it cannot loop while
  `/apps/{slug}` is still served by this same app, until App Runner
  exists), shows a sign-in message with no token, and "No published
  apps yet" setup text when the list is empty.
- Tests: visibility and slug rules with no database
  (`AppSwitcherTests`), the service against PostgreSQL
  (`AppSwitcherDbTests`: migration, RLS, list, publish supersede,
  landing set/fallback/clear, restricted app hidden/shown,
  other-tenant isolation), and the endpoints over real HTTP
  (`AppSwitcherApiTests`). `dotnet test` still does not run in the
  small VM (vstest cannot connect to the test host), so the same
  checks were verified with a console verifier and a live HTTP test
  against local PostgreSQL instead: 21/21 console checks passed and
  the live test passed (login, list shows only this tenant's app,
  landing app returned, launch gives `/apps/orders`, the other
  tenant's app answers 404, no token answers 401). CI on GitHub is
  the real test check.

Not built yet (next phases, in plan order):

- Modules 3, 5, 6, 8 as working features
- The Data Resolver and Code Engine beyond their skeletons
- The converter (Publish), Publish Worker queue, App Runner loading
- Real key-vault and Redis wiring, blob storage, callout gateway

- The Data Resolver and Code Engine beyond their skeletons
- The converter (Publish), Publish Worker queue, App Runner loading
- Real key-vault and Redis wiring, blob storage, callout gateway

## Module 8 status — Named Credentials

Done in this step (isolated copy `museengine-mod8`, not yet merged
to main, not pushed to GitHub):

- Named Credentials, like Salesforce (`db/migrations/005_named_credentials.sql`):
  `named_credentials` (label, auth type, endpoint URL, token URL,
  authorization URL, scopes, API-key header), `credential_secrets`
  (one encrypted row per secret value), `credential_oauth_states`
  (in-flight authorization-code flows, single-use, 10-minute
  expiry, PKCE verifier stored encrypted). RLS is enabled and
  forced on all three, so tenant isolation holds even for the table
  owner. Secrets are never stored in `records.data`.
- API name from the label on create (Uber → `uber`), unique per
  tenant, and it is the call key: it can never change, so there is
  no rename path at all. Auth types: `oauth2_authorization_code`,
  `oauth2_client_credentials`, `api_key`, `basic`, `bearer`. The
  endpoint must be an absolute HTTPS URL. The credential is also a
  system table, like tenant: non-deletable as an object, with the
  same security as the tenant object.
- Secrets: envelope encryption, one data key per tenant, master key
  in the key vault (`AesGcmCredentialEncryption`, AES-256-GCM, one
  byte array per value — 12-byte nonce, 16-byte tag, ciphertext).
  Secrets never reach the browser: the endpoints return secret
  names only, and `GetSecretValueAsync` is server-side only, used
  by the callout gateway and OAuth flows. A tampered value or a
  value from another tenant fails to decrypt.
- Call by API ID: `@credential.uber` resolves to the credential.
  Anything after the credential name (`@credential.uber.api_key`)
  is refused — settings and secrets are server-side only and are
  never readable from a page. Usage is recorded in
  `metadata_dependencies` (target object `credential`, target field
  = the credential API name), written directly by the credential
  store: `MetadataService.RecordDependencyAsync` requires a
  `credential` row in the objects table, and there is none, because
  Named Credentials are a system table, not an Object Manager
  object.
- Safety rule: deleting a credential is refused with 409 while any
  app version uses it — old saved versions count, not just the live
  one. The error lists the apps and versions that use it, so the
  user can remove the reference first.
- Callout gateway (`CalloutGateway`): the only way out to external
  APIs. It injects the credential secret server-side (API-key
  header, Basic, Bearer, or OAuth2 with automatic token refresh
  and token storage). It only calls HTTPS, resolves the host and
  refuses every resolved address that is not public (loopback,
  RFC 1918, link-local, CGNAT, multicast, reserved, IPv6
  loopback/link-local/unique-local), never follows redirects, caps
  each call at 10 seconds and each reply at 1 MiB.
- OAuth flows: authorization-code with PKCE (S256, state stored
  single-use, marked used before the token exchange) and
  client-credentials with automatic refresh. The token endpoint is
  checked the same way as any callout (HTTPS, public address).
- Endpoints (`/api/named-credentials`, `NamedCredentialEndpoints`):
  list/create/get/update/delete, secret names/set/delete, usage
  get/record, OAuth begin/complete, and a callout test endpoint.
  Managing credentials needs the `manage_credentials` system
  permission, with the same nobody-holds-it-yet bootstrap as
  Module 2/4: while nobody in the tenant holds it, any signed-in
  user may manage credentials, so the first admin can be set up.
  As soon as someone holds it, only holders may.
- Tests: encryption rules with no database
  (`CredentialEncryptionTests`), the service and gateway against
  PostgreSQL (`CredentialDbTests`: migration, RLS, API names,
  secrets encrypted at rest and never returned, cross-tenant
  isolation, delete blocked, `@credential` paths, OAuth
  begin/complete; `CalloutGatewayTests`: header injection, SSRF
  blocks, OAuth2 refresh, reply cap, public-address checks), and
  the endpoints over real HTTP (`CredentialApiTests`: 401, the
  admin gate and bootstrap, secret values never returned, delete
  lock, OAuth begin/complete, blocked callout). `dotnet test` still
  does not run in the small VM (vstest cannot connect to the test
  host), so the same checks were verified with a console run
  (20/20 checks) and a live HTTP test against local PostgreSQL
  (14/14 checks). Note for the merge: Npgsql refuses several
  statements in one prepared command (42601), so test cleanup
  deletes use one statement per command; the same pattern in the
  older test files will fail the same way when their cleanup runs.

## UI status — macOS-style client (merged 2026-12-09)

- Home page at `/`: marketing website for MuseEngine, with a Coming Soon badge,
  how-it-works steps and a card for each of Modules 1–8.
- Login page at `/login`: two-step login against the existing API — `POST
  /api/login/step1` then `POST /api/login/step2`. The API stays at `/api`.
  The token is stored in `localStorage` and the user is sent to `/dashboard`.
  A wrong email, wrong password or disabled user all show the same message,
  `Invalid email or password`, as Module 1 requires.
- Dashboard at `/dashboard`: macOS look (light theme, rounded corners,
  traffic-light dots, sidebar, small text, lots of white space) with a
  sidebar for every module.
  - Dashboard overview: API health, `GET /api/me`, and `GET
    /api/security/me/permissions`.
  - Users & Permissions (Module 4, live): roles (`GET/POST /api/security/roles`),
    permission sets, assign, object / field / system permissions, set a
    user's role, and the landing app (`GET/PUT /api/security/me/landing-app`).
    There is no list-users or create-user API in this copy yet, so the screen
    says so instead of inventing one.
  - Object Manager (Module 2, live): list/create/delete objects, fields
    (all 14 types), rename/delete field (409 names the apps using it),
    field sets, and records (list/add/delete, JSON values).
  - Tenants: no tenant API exists in this copy, so the screen shows the
    signed-in tenant and explains what tenant management will do, instead
    of a form that goes nowhere.
  - App Store, Company Setting, App Switcher and Named Credentials: clean
    "Coming soon in this module" screens in this copy — their APIs live in
    the Modules 5–8 merge copies, not in this base copy, and no routes were
    invented. The App Switcher screen does have the real landing-app editor.
- Files: `client/src/api.ts`, `client/src/App.tsx`, `client/src/App.css`,
  `client/src/pages/Marketing.tsx`, `client/src/pages/Login.tsx`,
  `client/src/pages/Dashboard.tsx`. Backend (`src/`, `db/`, `tests/`) was
  not touched. `npm run build` passes.

## Phase 4 status — Module 2 Object Manager

Done in this step:

- Objects and fields (`db/migrations/004_metadata.sql`): `objects`,
  `fields`, `field_sets`, `field_set_members`, a shared `records`
  table (hash-partitioned by `tenant_id`, 4 partitions), a typed
  index table `record_index`, and `metadata_dependencies`. RLS is
  enabled and forced on every new table, so tenant isolation holds
  even for the table owner.
- API name from the label on create (Sale Item → `sale_item`),
  unique per tenant, and locked once anything uses the field. Field
  types: text, textarea, email, phone, url, number, currency,
  percent, date, datetime, boolean, picklist, lookup, secret.
  Fields carry required, unique, indexed, `lookup_object_id`,
  picklist values and `is_secret`.
- Record values live in JSONB keyed by a fixed field id
  (`f_17`, never by API name), so renaming a field never rewrites
  data. Searchable, unique and lookup fields also get a typed row
  in `record_index` (`val_text`, `val_number`, `val_date`,
  `val_bool`, `val_lookup_id`); unique fields are enforced by a
  partial unique index that only applies where `is_unique` is set,
  so ordinary indexed fields still allow duplicates.
- Safety rule: deleting a field or editing its API name is refused
  with 409 when any app version, field set or formula uses it — old
  saved versions count, not just the live one. The error lists the
  apps and versions that use it, so the user can remove the
  reference first. The Name field of an object and system objects
  cannot be deleted. `metadata_dependencies` records every use.
- Reserved names: `tenant` and `credential` can never be used as
  object API names; `@tenant` and `@credential.` stay reserved.
- Every object gets a REST API automatically:
  `GET/POST /api/objects/{apiName}/records`,
  `GET/PUT/DELETE /api/objects/{apiName}/records/{id}`, with
  paging, filtering and sorting on indexed fields only (a filter on
  a plain field is refused with 400). Empty lists return
  `"total": 0` and an empty `items` array.
- Permissions are enforced in the data layer with the Module 4
  checks: object read/create/edit/delete and field read/edit.
  Secret fields are stored but never returned in a read. No
  sharing rules — all records are visible for now, filters are
  used. Object/field/field-set management needs the
  `manage_objects` system permission; bootstrap: while nobody in
  the tenant holds `manage_objects` yet, any signed-in user may
  manage objects, so the first admin can be set up. As soon as
  someone holds it, only holders may.
- Tests: API-name rules with no database (`MetadataTests`), the
  service against PostgreSQL (`MetadataDbTests`: migration, RLS,
  API names, records, unique/lookup, delete/rename blocked, field
  sets, permission denial, filtered list), and the endpoints over
  real HTTP (`MetadataApiTests`). `dotnet test` still does not run
  in the small VM (vstest cannot connect to the test host), so the
  same checks were verified with a live HTTP test against local
  PostgreSQL instead: 15/15 checks passed (create object/fields,
  reserved name refused, record create/read, duplicate unique
  blocked, filtered list, delete/rename blocked with the using app
  named, delete of an unused field). CI on GitHub is the real test
  check.

Not built yet (next phases, in plan order):

- Modules 3, 5, 6, 7, 8 as working features
- The Data Resolver and Code Engine beyond their skeletons
- The converter (Publish), Publish Worker queue, App Runner loading
- Real key-vault and Redis wiring, blob storage, callout gateway

## Phase 3 status — Module 4 Users, roles, permissions

Done in this step:

- Roles: a tree (`roles`, `parent_role_id`). A role by itself grants
  no permission; permissions come only from permission sets. Creating
  a role with a missing parent is refused, and a cycle in the tree is
  refused.
- Permission sets: one set per user is marked as the base profile
  (the profile-like base); a user may also have extra sets. Assigning
  a second base profile to the same user is refused.
- Object permissions (read, create, edit, delete, view all, modify
  all) and field permissions (read, edit), per permission set, per
  object and per field. Effective permissions are the union of the
  base profile and every extra set — the most permissive value wins.
  A field is readable only when the object AND the field allow read;
  editable only when the object AND the field allow edit.
- System permissions (`manage_users`, `manage_roles`, `manage_apps`,
  `publish_apps`, `manage_store`, `manage_objects`,
  `manage_credentials`) and app custom permissions, granted through
  the same permission sets. One call,
  `GET /api/security/me/permissions`, loads a user's platform AND
  app permissions together, with no duplicates.
- Effective-permission cache: the cache key includes the tenant's
  permission version, so an edit takes effect at once. Redis when
  configured, in-memory (per process, local development only) when
  it is not.
- Permission checks live in the data layer (`PermissionService`),
  never in UI code, so a generated app cannot skip them. A denied
  check throws and the API answers 403.
- Per-user landing app (`users.landing_app_id`, `GET`/`PUT
  /api/security/me/landing-app`): null means the setup page. This is
  stored now for Module 7 (App Switcher).
- Admin endpoints under `/api/security` need the `manage_users`
  system permission — except for the bootstrap: until anyone in the
  tenant holds `manage_users`, the first user may create the first
  base profile and grant themself `manage_users`, because nobody
  could hold the permission yet. As soon as one holder exists, that
  path closes.
- No sharing rules and no sharing-permission tables. All records are
  visible for now; filters are used, and sharing rules can be added
  later.
- Tests: permission rules with no database (`PermissionModelTests`),
  the service against PostgreSQL (`SecurityDbTests`: migration,
  RLS, role tree, base + extra union, object/field denies, cache
  invalidation on edit, landing app, cross-tenant isolation), and
  the endpoints over real HTTP (`SecurityApiTests`).

Not built yet (next phases, in plan order):

- Modules 3, 5, 6, 7, 8 as working features
- The Data Resolver and Code Engine beyond their skeletons
- The converter (Publish), Publish Worker queue, App Runner loading
- Real key-vault and Redis wiring, blob storage, callout gateway

## Phase 2 status — Module 1 Login / Tenant (plus the start of Module 4)

Done in this step:

- Two-step login, one URL for all tenants. Step 1: the user types an
  email; `user_directory` maps it (case-folded) to exactly one tenant.
  The reply is the same for a known and an unknown email, so nobody can
  test which emails exist. Step 2: password, checked for that tenant
  only. Wrong password, unknown email and disabled user all get the
  same answer: `Invalid email or password.`
- Passwords are PBKDF2-SHA256 hashes (see `PasswordHasher`); a plain
  password is never stored. Passwords must be at least 8 characters.
  Superadmins start on a freshly generated temporary password (16
  random letters and digits, different per user) and must change it
  on first login: step 2 refuses them (401, "Password change
  required") and issues no token until they change it through
  `POST /api/login/change-password`.
- A successful login returns a platform token (HMAC-SHA256, no JWT
  package) that lives 4 hours and carries tenant_id, user_id and
  audience `"platform"`. Logout revokes it, so it stops working before
  its 4 hours run out. The revocation list lives in Redis when Redis
  is configured, and in memory (per process, local development only)
  when it is not.
- `users` table (`db/migrations/002_users.sql`) — the start of Module 4.
  It is a tenant table with RLS forced. `users.email_normalized` is
  unique across all tenants, so one email can never belong to two
  tenants. A user is created by inserting both a `users` row and a
  `user_directory` row in one transaction; Phase 3 added roles,
  permission sets and the landing app to Module 4, but creating users
  is still by hand — there is no user-management screen yet.
- Login writes an `audit_log` row (`user.login`) in the tenant's scope.
- SSO is not built yet: step 1 only ever reports `password`. When an
  SSO provider is added for a tenant it will be listed there instead.
- Tests: password hashing, token issue/validate/tamper/expiry, and
  revocation (no database needed), plus the full login flow against
  PostgreSQL and the same flow over real HTTP
  (`LoginTests.cs`, `LoginApiTests.cs`).

Not built yet (next phases, in plan order):

- Modules 2, 3, 5, 6, 7, 8 as working features
- The Data Resolver and Code Engine beyond their skeletons
- The converter (Publish), Publish Worker queue, App Runner loading
- Real key-vault and Redis wiring, blob storage, callout gateway

## Phase 1 status — foundations only

Done in this step:

- Solution layout above, with one project per module (skeletons only)
- PostgreSQL schema + migrations for `tenants`, `user_directory`
  (email, case-folded, to exactly one tenant) and `audit_log` (RLS forced)
- A test that proves tenant A can never read tenant B's rows, even with a
  query that forgets its tenant filter
- Key-vault encryption placeholder and Redis config placeholder
- CI (GitHub Actions: .NET build + test with PostgreSQL, client build)
- This README and `docs/architecture.md`

Not built yet (next phases, in plan order):

- Modules 2, 3, 5, 6, 7, 8 as working features
- The Data Resolver and Code Engine beyond their skeletons
- The converter (Publish), Publish Worker queue, App Runner loading
- Real key-vault and Redis wiring, blob storage, callout gateway

## Run locally on a Windows PC (localhost)

Prerequisites:

- .NET 10 SDK — https://dotnet.microsoft.com/download
- Node.js 24 — https://nodejs.org
- PostgreSQL 16, running locally, with a database called `museengine`
- Redis, running locally on port 6379 (optional in Phase 1 — the API
  starts without it, caching is off until Redis is configured)

## Database logins

Two logins, never `postgres` and never a superuser for the app:

- `museengine_app` — the app login. It only gets grants on the
  app's tables, never owns them, and must never be given `SUPERUSER`
  or `BYPASSRLS`. The API refuses to start as a superuser
  (`StartupChecksHostedService` checks `pg_roles` at startup),
  because a superuser bypasses row-level security and tenant
  isolation would be off.
- `museengine_migrations` — the migration login. It owns the schema
  and runs the migrations. Nothing else uses it.

Create them once with the setup script — it asks for the `postgres`
password once, creates both logins, and saves their passwords in
`.env.local` (git-ignored, never committed), where `run-local.ps1`
picks them up. Run from the repo root:

```powershell
powershell -ExecutionPolicy Bypass -File scripts/setup-db-logins.ps1
```

Or create them by hand in `psql` (not in PowerShell — PowerShell does
not understand SQL), as `postgres`, with real passwords — never put a
real password in the repo; the connection strings in `appsettings.json`
and the run scripts carry `<set-a-password>` placeholders, and the
`DATABASE_URL` / `MUSEENGINE_MIGRATION_DATABASE_URL` environment
variables override them:

```sql
CREATE ROLE museengine_app LOGIN PASSWORD '<app-password>';
CREATE ROLE museengine_migrations LOGIN PASSWORD '<migration-password>';
-- The migration login owns the schema; the app login only gets
-- grants on the tables it needs (migrations create the tables, so
-- grant after the first migrate, or grant on the schema):
GRANT USAGE, CREATE ON SCHEMA public TO museengine_migrations;
ALTER DATABASE museengine OWNER TO museengine_migrations;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO museengine_app;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO museengine_app;
ALTER DEFAULT PRIVILEGES FOR ROLE museengine_migrations IN SCHEMA public
  GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO museengine_app;
ALTER DEFAULT PRIVILEGES FOR ROLE museengine_migrations IN SCHEMA public
  GRANT USAGE, SELECT ON SEQUENCES TO museengine_app;
```

Migrations read their connection string from
`MUSEENGINE_MIGRATION_DATABASE_URL` first, then
`ConnectionStrings:MuseEngineMigrations`. In Development only, when
neither is set, the app connection string is used as a fallback;
outside Development a missing migration connection string fails
with a clear message instead of silently running migrations as the
app login.

1. Clone the repo and go into it:

   ```powershell
   git clone https://github.com/onesolutions-ahuja/MuseEngine.git
   cd MuseEngine
   ```

2. Apply the database migrations (as the migration login):

   ```powershell
   $env:MUSEENGINE_MIGRATION_DATABASE_URL = "Host=localhost;Port=5432;Database=museengine;Username=museengine_migrations;Password=<migration-password>"
   dotnet run --project src/Platform.Api -- --migrate
   ```

   Or with psql: `psql "$env:MUSEENGINE_MIGRATION_DATABASE_URL" -f db/migrations/001_initial.sql`

3. Run the Platform API (http://localhost:5000):

   ```powershell
   dotnet run --project src/Platform.Api
   ```

   Check it is up: open http://localhost:5000/health — it should say
   `{"status":"ok",...}`.

   Set a token signing key before anyone logs in (at least 32
   characters). Without one, login tokens use a throwaway key that
   stops working when the API restarts, and the API logs a warning
   about it:

   ```powershell
   $env:MUSEENGINE_TOKEN_SIGNING_KEY = "a-long-random-secret-at-least-32-chars"
   ```

   Login needs a user. On a fresh install, use the one-time
   platform bootstrap (see the Superadmin section above): it creates
   the platform tenant and `support@unesolutions.co.uk`, then change
   the temporary password and sign in. There is no user-management
   screen yet (Module 4), so to create a user by hand instead,
   first print a password hash, then insert the user and its
   directory row:

   ```powershell
   dotnet run --project src/Platform.Api -- --hash-password "change-me-123"
   ```

   ```sql
   -- Run in psql, connected to the museengine database. Replace the
   -- tenant id, user id and hash with your own values.
   INSERT INTO tenants (id, name) VALUES ('11111111-1111-1111-1111-111111111111', 'Acme Ltd');
   INSERT INTO users (tenant_id, id, email, password_hash, status)
     VALUES ('11111111-1111-1111-1111-111111111111',
             '22222222-2222-2222-2222-222222222222',
             'you@acme.example', '<hash from the command above>', 'active');
   INSERT INTO user_directory (email, tenant_id, user_id)
     VALUES ('you@acme.example',
             '11111111-1111-1111-1111-111111111111',
             '22222222-2222-2222-2222-222222222222');
   ```

   Then log in:

   ```powershell
   # Step 1 — same reply for a known and an unknown email.
   curl -X POST http://localhost:5000/api/login/step1 `
     -H "Content-Type: application/json" -d '{"email":"you@acme.example"}'
   # Step 2 — returns a platform token (4 hours).
   curl -X POST http://localhost:5000/api/login/step2 `
     -H "Content-Type: application/json" `
     -d '{"email":"you@acme.example","password":"change-me-123"}'
   # Check the token.
   curl http://localhost:5000/api/me -H "Authorization: Bearer <token>"
   # Log out (revokes the token).
   curl -X POST http://localhost:5000/api/login/logout `
     -H "Authorization: Bearer <token>"
   ```

   SSO is not built yet: step 1 only ever reports `password`.

4. Run the client (http://localhost:5173):

   ```powershell
   cd client
   npm install
   npm run dev
   ```

   The client is a skeleton in Phase 1: it shows the platform home page
   and the health of the API. App Studio comes in a later phase.

5. Run the tests (the RLS test needs PostgreSQL running):

   ```powershell
   $env:MUSEENGINE_TEST_CONNECTION_STRING = "Host=localhost;Port=5432;Database=museengine_test;Username=postgres;Password=postgres"
   dotnet test MuseEngine.sln
   ```

   If PostgreSQL is not running, the RLS test fails with a clear message
   telling you to start it. The other tests do not need a database.

There is also `scripts/run-local.ps1` (Windows) and
`scripts/run-local.sh` (Linux/macOS) which do steps 2–4 for you.

## Rules the code must keep

These come from the plan and the project decisions. Do not break them
when adding a phase:

- One URL for all tenants; tenant comes from the signed-in user's email.
- One email belongs to one tenant only.
- A field cannot be deleted and its API name cannot be changed while any
  app uses it.
- Save keeps at most 10 versions; version 0 is protected and never deleted.
- Publish blocks broken links; Save does not.
- App Store install uses upsert and never deletes anything.
- No sharing rules. Every object and every field has its own permission.
- Generated apps must read as hand-written: one file per page, one file
  per component, every CSS property written out, every function converted
  to the C# a developer would write.
- Secrets never reach the browser.
