# Run MuseEngine locally on Windows (localhost).
# Works in Windows PowerShell 5.1 and PowerShell 7.
# Prerequisites: .NET 10 SDK, Node.js 24, PostgreSQL 16 running locally,
# Redis running locally (optional in Phase 1).
# Run from the repo root:  powershell -ExecutionPolicy Bypass -File scripts/run-local.ps1

$ErrorActionPreference = "Stop"

if (-not $env:DATABASE_URL) {
    # The app login. It must be a limited login, never postgres and
    # never a superuser: the API refuses to start as a superuser, and
    # a superuser bypasses row-level security. Create it first (see
    # README, database logins) and put its real password here, or set
    # DATABASE_URL yourself before running this script.
    $env:DATABASE_URL = "Host=localhost;Port=5432;Database=museengine;Username=museengine_app;Password=<set-a-password>"
}
if (-not $env:MUSEENGINE_MIGRATION_DATABASE_URL) {
    # The separate migration login. Migrations run as this login, never
    # as the app login: it owns the schema. Create it first (see README,
    # database logins) and put its real password here. The --migrate
    # path reads this through MigrationRunner.
    $env:MUSEENGINE_MIGRATION_DATABASE_URL = "Host=localhost;Port=5432;Database=museengine;Username=museengine_migrations;Password=<set-a-password>"
}
if (-not $env:MUSEENGINE_TEST_CONNECTION_STRING) {
    $env:MUSEENGINE_TEST_CONNECTION_STRING = "Host=localhost;Port=5432;Database=museengine_test;Username=postgres;Password=postgres"
}

Write-Host "Applying database migrations..."
dotnet run --project src/Platform.Api -- --migrate

Write-Host ""
Write-Host "Starting Platform.Api on http://localhost:5000 ..."
Write-Host "In a second terminal, run: cd client; npm install; npm run dev   (http://localhost:5173)"
Write-Host ""
dotnet run --project src/Platform.Api
