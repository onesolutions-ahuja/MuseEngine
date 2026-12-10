# One-time database setup for MuseEngine on Windows.
# Creates the two limited PostgreSQL logins the API needs
# (museengine_app and museengine_migrations) and saves their
# passwords in .env.local at the repo root (git-ignored, never
# committed). Afterwards, scripts/run-local.ps1 just works.
#
# Run once from the repo root:
#   powershell -ExecutionPolicy Bypass -File scripts/setup-db-logins.ps1
# It asks for the 'postgres' password once, then does the rest.
# Safe to run again: it reuses the same two logins and writes fresh
# passwords into .env.local.

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot

function Find-Psql {
    $fromPath = Get-Command psql -ErrorAction SilentlyContinue
    if ($fromPath) { return $fromPath.Source }
    $candidates = @(
        (Get-ChildItem "C:\Program Files\PostgreSQL\*\bin\psql.exe" -ErrorAction SilentlyContinue),
        (Get-ChildItem "C:\Program Files (x86)\PostgreSQL\*\bin\psql.exe" -ErrorAction SilentlyContinue)
    ) | Sort-Object FullName -Descending | Select-Object -First 1
    if ($candidates) { return $candidates.FullName }
    return $null
}

function New-RandomPassword {
    param([int]$Length = 20)
    $chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789".ToCharArray()
    $bytes = New-Object byte[] $Length
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $password = ""
    foreach ($byte in $bytes) { $password += $chars[$byte % $chars.Length] }
    return $password
}

function Read-PlainPassword {
    param([string]$Prompt)
    $secure = Read-Host $Prompt -AsSecureString
    $ptr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try {
        return [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
    }
    finally {
        [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr)
    }
}

$psql = Find-Psql
if (-not $psql) {
    Write-Host ""
    Write-Host "Could not find psql.exe. PostgreSQL does not look installed"
    Write-Host "in the usual place (C:\Program Files\PostgreSQL)."
    Write-Host "Install PostgreSQL 16, then run this script again."
    exit 1
}
Write-Host "Found psql: $psql"

$postgresPassword = Read-PlainPassword "Password for the PostgreSQL 'postgres' user"
if (-not $postgresPassword) {
    Write-Host "No password given. Nothing was changed."
    exit 1
}

$appPassword = New-RandomPassword
$migrationPassword = New-RandomPassword

$sql = @"
DO `$`$ BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'museengine_app') THEN
    CREATE ROLE museengine_app LOGIN PASSWORD '$appPassword';
  ELSE
    ALTER ROLE museengine_app LOGIN PASSWORD '$appPassword';
  END IF;
END `$`$;
DO `$`$ BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'museengine_migrations') THEN
    CREATE ROLE museengine_migrations LOGIN PASSWORD '$migrationPassword';
  ELSE
    ALTER ROLE museengine_migrations LOGIN PASSWORD '$migrationPassword';
  END IF;
END `$`$;
GRANT USAGE, CREATE ON SCHEMA public TO museengine_migrations;
ALTER DATABASE museengine OWNER TO museengine_migrations;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO museengine_app;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO museengine_app;
ALTER DEFAULT PRIVILEGES FOR ROLE museengine_migrations IN SCHEMA public
  GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO museengine_app;
ALTER DEFAULT PRIVILEGES FOR ROLE museengine_migrations IN SCHEMA public
  GRANT USAGE, SELECT ON SEQUENCES TO museengine_app;
"@

$sqlFile = [System.IO.Path]::GetTempFileName()
try {
    Set-Content -Path $sqlFile -Value $sql -Encoding UTF8
    $env:PGPASSWORD = $postgresPassword
    & $psql -U postgres -d museengine -v ON_ERROR_STOP=1 -q -f $sqlFile
    if ($LASTEXITCODE -ne 0) {
        Write-Host ""
        Write-Host "That did not work. The postgres password may be wrong,"
        Write-Host "or PostgreSQL may not be running. Nothing was changed."
        Write-Host "Run this script again once that is fixed."
        exit 1
    }
}
finally {
    Remove-Item $sqlFile -ErrorAction SilentlyContinue
    Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
}

# Check the new app login really works, and is not a superuser.
$env:PGPASSWORD = $appPassword
try {
    $check = & $psql -U museengine_app -d museengine -t -A -c "SELECT rolsuper FROM pg_roles WHERE rolname = current_user;" 2>$null
}
finally {
    Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
}
if ($LASTEXITCODE -ne 0 -or $check -eq $null -or $check.Trim() -eq "") {
    Write-Host ""
    Write-Host "The logins were created but the check as museengine_app failed."
    Write-Host "Run this script again, or check PostgreSQL is running."
    exit 1
}
if ($check.Trim() -eq "t") {
    Write-Host ""
    Write-Host "Something is wrong: museengine_app came out as a superuser."
    Write-Host "Do not run the API like that. Tell Muse what happened."
    exit 1
}

# Save the passwords where run-local.ps1 picks them up. .env.local is
# git-ignored, so it never goes on GitHub.
$envFile = Join-Path $repoRoot ".env.local"
$lines = @(
    "# Created by scripts/setup-db-logins.ps1. Do not commit this file.",
    "DATABASE_URL=Host=localhost;Port=5432;Database=museengine;Username=museengine_app;Password=$appPassword",
    "MUSEENGINE_MIGRATION_DATABASE_URL=Host=localhost;Port=5432;Database=museengine;Username=museengine_migrations;Password=$migrationPassword"
)
Set-Content -Path $envFile -Value $lines -Encoding UTF8

Write-Host ""
Write-Host "Done. Both logins are created and the app login is not a superuser."
Write-Host "Passwords are saved in .env.local (only on this PC, never on GitHub)."
Write-Host "Now run:  powershell -ExecutionPolicy Bypass -File scripts/run-local.ps1"
