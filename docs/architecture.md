# Architecture — Phase 1 foundations

Source of truth for the design: the architecture plan for Modules 1–8
(C# .NET 10 modular monolith, React 19 + TypeScript, PostgreSQL with
row-level security, Redis, blob storage). This file records how that plan
maps to this repo, and what Phase 1 deliberately leaves out.

## Decisions taken from the plan

- **One database, one schema.** Every tenant row carries `tenant_id`.
  PostgreSQL row-level security (RLS) is enabled and forced on tenant
  tables, so a query that forgets its tenant filter still only sees the
  current tenant. The data layer sets the tenant with
  `SET LOCAL app.tenant_id = '<id>'` inside each transaction.
- **Modular monolith.** `Platform.Api` is one ASP.NET Core host. Each
  module (Identity, Metadata, Studio, Security, Store, CompanySetting,
  AppSwitcher, NamedCredentials) is its own project and registers itself
  through `IModule`. Modules talk through interfaces, so one can be split
  into a service later without a redesign.
- **Three runtime services.** `Platform.Api` (setup, metadata, security,
  Studio), `PublishWorker` (the converter, run as a background job so a
  long publish never blocks the API) and `AppRunner` (loads published
  apps, checks app tokens and permissions).
- **Custom object data (later phases).** One shared `records` table, values
  in JSONB keyed by a fixed field id, plus a typed index table. Adding a
  field is a metadata insert, never an `ALTER TABLE`. Phase 1 does not
  create `records` yet — it creates the tenant, login and audit tables
  the later phases stand on.
- **User code (later phases).** A closed VB6-style language, parsed and
  compiled to C# by our own compiler. Users never write raw C#. Built-ins
  map to hand-written C# (`Today()` → `DateTime.Today`). Phase 1 only
  holds the skeleton (`CodeEngine`) and the mapping table.
- **Secrets.** Envelope encryption: one data key per tenant, master key in
  a key vault. Phase 1 has the `IKeyVault` interface and a local-dev
  implementation that refuses to run without an explicit dev key. Real
  vault wiring is a later phase.
- **Frontend.** React 19 + TypeScript with Vite. The user writes C# /
  VB6-style code only; the converter translates UI actions to TypeScript
  automatically. That split is why TypeScript appears in the plan at all:
  a browser only runs JavaScript, so the screen part has to be JavaScript
  underneath, even though the user never writes it.

## Decisions answered after the plan

These were open questions in the plan, answered before coding:

1. Named Credentials use the reserved prefix `@credential.<name>`,
   e.g. `@credential.uber`. Credentials are like a table.
2. All records are visible for now. Sharing rules can be added later;
   filters are used for now.
3. A field is locked even if only an old saved version uses it. The
   error lists the apps and versions that use it, and the user must
   remove the reference before deleting.
4. No global updates to a tenant's edited copy when the publisher
   releases a new App Store version.
5. A tenant's own app also keeps a protected version 0.
6. An app token may be longer than the 4-hour platform token — up to
   1 week. Revocation on logout / deactivation still applies.
7. User code and API work are C# only. No TypeScript for the user.
8. Page builder has 4 layouts: mobile, desktop, tablet and custom. If
   a layout is designed, load it; otherwise fit to the screen size.

## Phase 4 scope — Module 2 Object Manager

In: objects and fields (`objects`, `fields`, `field_sets`,
`field_set_members`, shared `records` table hash-partitioned by
`tenant_id` into 4 partitions, typed index table `record_index`,
`metadata_dependencies`; RLS enabled and forced on all of them),
API name generated from the label and locked once used, field
types (text, textarea, email, phone, url, number, currency,
percent, date, datetime, boolean, picklist, lookup, secret) with
required / unique / indexed / `lookup_object_id` / picklist values /
`is_secret`, record values in JSONB keyed by fixed field id
(`f_17`, never by API name), unique fields enforced by a partial
unique index on `record_index` (only where `is_unique`), delete or
API-name rename refused with 409 when any app version uses the
field — old saved versions included — with the error listing the
apps and versions, reserved object names `tenant` and `credential`,
auto REST API per object (`/api/objects/{apiName}/records`, paging
plus filter/sort on indexed fields only), Module 4 permission
checks in the data layer (object read/create/edit/delete, field
read/edit; secret fields never returned), `manage_objects` admin
gate with the nobody-holds-it-yet bootstrap. No sharing rules.
Out: Modules 3, 5, 6, 7, 8 as working features; the Data Resolver
and Code Engine beyond their skeletons; converter + Publisher +
App Runner.

How records are stored:

```
Object "Sale Item" (api_name sale_item) -> fields get fixed ids:
  name   -> f_1 (auto-created Name field, indexed)
  price  -> f_2 (number)
  sku    -> f_3 (text, unique)
records row: data = {"f_1": "First Sale", "f_2": 42.5, "f_3": "A-1"}
record_index rows (only for indexed/unique/lookup fields):
  (record_id, f_1, val_text "First Sale"), (record_id, f_3, val_text "A-1")
Renaming "price" to "amount" changes fields.api_name only; the
JSONB key f_2 never moves, so no data is rewritten.
```

## Phase 3 scope — Module 4 Users, roles, permissions

In: role tree (`roles`, `parent_role_id`; roles grant no permission
by themselves), permission sets (one base profile per user, plus
extra sets), object permissions (read/create/edit/delete/view all/
modify all) and field permissions (read/edit) per set, system
permissions (`manage_users`, `manage_roles`, `manage_apps`,
`publish_apps`, `manage_store`, `manage_objects`,
`manage_credentials`), app custom permissions through the same sets,
effective-permission cache keyed by the tenant's permission version
(Redis when configured, in-memory for local dev), data-layer
permission checks (`PermissionService`, 403 on deny), per-user
landing app (`users.landing_app_id`), admin endpoints under
`/api/security` with the `manage_users` gate and the first-set
bootstrap. No sharing rules and no sharing-rule tables: all records
are visible for now, filters are used. Out: Modules 3, 5, 6, 7, 8
as working features; the Data Resolver and Code Engine beyond their
skeletons; converter + Publisher + App Runner.

How permissions are checked:

```
Caller (platform token) -> IPermissionService.GetEffectivePermissionsAsync
  1. Read the tenant's permission version from permission_versions.
  2. Look up museengine:permissions:<tenant>:<user>:v<version>.
     A version bump from any permission change makes the old entry
     stale at once, so edits take effect immediately.
  3. On a miss, load the user's assigned sets and merge them:
     base profile + extra sets, most permissive wins.
  4. A field is readable only when object read AND field read both
     allow it; editable only when object edit AND field edit allow it.
```

## Phase 2 scope — Module 1 Login / Tenant (plus the start of Module 4)

In: two-step login (`POST /api/login/step1`, `POST /api/login/step2`),
platform token (4 hours, HMAC-SHA256, no JWT package), logout /
revocation (`POST /api/login/logout`, `GET /api/me`), PBKDF2-SHA256
password hashing, `users` table (`002_users.sql`, RLS forced), login
audit rows (`user.login`), login tests (service-level and over real
HTTP). Out: roles, permission sets, object/field permissions — Module 4
proper is the next phase; only the `users` table exists so far.

How login flows:

```
Browser
  -> POST /api/login/step1 { email }
       LoginService: user_directory lookup (global table, no RLS).
       Reply is always { nextStep: "password" } — known, unknown and
       disabled emails all get the same answer.
  -> POST /api/login/step2 { email, password }
       LoginService: tenant from user_directory, then the user row read
       inside that tenant's scope (RLS on users only allows that
       tenant's rows). Wrong password / unknown email / disabled user
       all get 401 { error: "Invalid email or password." }.
       Success: platform token (4 hours) + audit_log row user.login.
  -> Every later request: Authorization: Bearer <token>
       Token validated (signature, expiry, audience "platform") and
       checked against the revocation list (Redis when configured,
       in-memory for local development only).
```

The token signing key comes from `MUSEENGINE_TOKEN_SIGNING_KEY` or
`Security:TokenSigningKey` (at least 32 characters). Without one, a
random per-process key is used and the API logs a warning; tokens
then stop working on restart. Never ship a real key in a file.

## Phase 1 scope

In: solution layout, CI, PostgreSQL schema + migrations
(`tenants`, `user_directory`, `audit_log`), RLS, audit log, key-vault
and Redis placeholders, the tenant-isolation test, README and this file.

Out (later phases, in plan order): Module 1 login, Module 4 permissions,
Module 2 Object Manager, Module 6/8 system objects, Data Resolver,
Code Engine, Module 3 App Studio, converter + Publisher + App Runner,
Module 7 App Switcher, Module 8 callouts, Module 5 App Store,
hardening. Modules 9–12 are not planned yet at all.

## How a request flows (Phase 1)

```
Browser (React skeleton)
  -> Platform.Api  GET /health, GET /
  -> Infrastructure.TenantConnectionFactory
       opens a connection, begins a transaction,
       SET LOCAL app.tenant_id = '<id from token>'
  -> PostgreSQL (RLS filters every tenant table)
```

In Phase 1 the API has no login yet, so there is no token and no tenant
is set on normal requests. The tenant-scoped path is exercised by the
`TenantIsolationTests` and by `TenantConnectionFactory`, which the
later login phase will call.
