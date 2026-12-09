# Database migrations

Plain SQL files, applied in filename order. One file per change; never edit
a file that has already been applied — add a new one instead.

Apply locally with psql:

```powershell
$env:DATABASE_URL = "Host=localhost;Port=5432;Database=museengine;Username=postgres;Password=postgres"
psql "$env:DATABASE_URL" -f db/migrations/001_initial.sql
```

Or let the Platform API apply them (it records each file in
`schema_migrations`, so it never applies one twice):

```powershell
dotnet run --project src/Platform.Api -- --migrate
```

`001_initial.sql` creates `tenants`, `user_directory` (email, case-folded,
to exactly one tenant) and `audit_log` with row-level security forced on.
