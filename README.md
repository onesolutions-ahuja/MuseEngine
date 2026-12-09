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
  and a user `postgres` (change the connection string if yours differs)
- Redis, running locally on port 6379 (optional in Phase 1 — the API
  starts without it, caching is off until Redis is configured)

1. Clone the repo and go into it:

   ```powershell
   git clone https://github.com/onesolutions-ahuja/MuseEngine.git
   cd MuseEngine
   ```

2. Apply the database migrations:

   ```powershell
   $env:DATABASE_URL = "Host=localhost;Port=5432;Database=museengine;Username=postgres;Password=postgres"
   dotnet run --project src/Platform.Api -- --migrate
   ```

   Or with psql: `psql "$env:DATABASE_URL" -f db/migrations/001_initial.sql`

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

   Login needs a user. There is no user-management screen yet
   (Module 4), so create the first user by hand. First print a
   password hash, then insert the user and its directory row:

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
