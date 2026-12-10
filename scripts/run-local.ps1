# Run MuseEngine locally on Windows (localhost).
# Works in Windows PowerShell 5.1 and PowerShell 7.
# Prerequisites: .NET 10 SDK, Node.js 24, PostgreSQL 16 running locally,
# Redis running locally (optional in Phase 1).
# Run from the repo root:  powershell -ExecutionPolicy Bypass -File scripts/run-local.ps1

$ErrorActionPreference = "Stop"

# Local passwords created once by scripts/setup-db-logins.ps1 live in
# .env.local at the repo root (git-ignored, never committed). Load them
# if present, so nobody has to paste passwords into this script.
$localEnv = Join-Path $PSScriptRoot "..\.env.local"
if (Test-Path $localEnv) {
    Get-Content $localEnv | ForEach-Object {
        $line = $_.Trim()
        if ($line -and -not $line.StartsWith("#")) {
            $parts = $line.Split("=", 2)
            if ($parts.Count -eq 2) {
                $name = $parts[0].Trim()
                $value = $parts[1].Trim()
                if ($name -and $value -and -not (Test-Path "env:$name")) {
                    Set-Item "env:$name" $value
                }
            }
        }
    }
}

if (-not $env:DATABASE_URL) {
    # The app login. It must be a limited login, never postgres and
    # never a superuser: the API refuses to start as a superuser, and
    # a superuser bypasses row-level security. Run
    # scripts/setup-db-logins.ps1 once to create it, or set DATABASE_URL
    # yourself before running this script.
    $env:DATABASE_URL = "Host=localhost;Port=5432;Database=museengine;Username=museengine_app;Password=<set-a-password>"
}
if (-not $env:MUSEENGINE_MIGRATION_DATABASE_URL) {
    # The separate migration login. Migrations run as this login, never
    # as the app login: it owns the schema. Created by
    # scripts/setup-db-logins.ps1, or set MUSEENGINE_MIGRATION_DATABASE_URL
    # yourself. The --migrate path reads this through MigrationRunner.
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
