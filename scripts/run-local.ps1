# Run MuseEngine locally on Windows (localhost).
# Works in Windows PowerShell 5.1 and PowerShell 7.
# Prerequisites: .NET 10 SDK, Node.js 24, PostgreSQL 16 running locally,
# Redis running locally (optional in Phase 1).
# Run from the repo root:  powershell -ExecutionPolicy Bypass -File scripts/run-local.ps1

$ErrorActionPreference = "Stop"

if (-not $env:DATABASE_URL) {
    $env:DATABASE_URL = "Host=localhost;Port=5432;Database=museengine;Username=postgres;Password=postgres"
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
