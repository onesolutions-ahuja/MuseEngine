#!/usr/bin/env bash
# Run MuseEngine locally (localhost).
# Prerequisites: .NET 10 SDK, Node.js 24, PostgreSQL 16 running locally,
# Redis running locally (optional in Phase 1).
# Run from the repo root:  bash scripts/run-local.sh
set -euo pipefail

export DATABASE_URL="${DATABASE_URL:-Host=localhost;Port=5432;Database=museengine;Username=postgres;Password=postgres}"
export MUSEENGINE_TEST_CONNECTION_STRING="${MUSEENGINE_TEST_CONNECTION_STRING:-Host=localhost;Port=5432;Database=museengine_test;Username=postgres;Password=postgres}"

echo "Applying database migrations..."
dotnet run --project src/Platform.Api -- --migrate

echo ""
echo "Starting Platform.Api on http://localhost:5000 ..."
echo "In a second terminal, run: cd client && npm install && npm run dev   (http://localhost:5173)"
echo ""
dotnet run --project src/Platform.Api
