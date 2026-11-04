#!/usr/bin/env bash
# Starts an isolated PostgreSQL 16 database for CI.
# A container binds 127.0.0.1:55433 so it does not collide with a server
# PostgreSQL already listening on 5432. If docker is unavailable, the script
# creates a throwaway database on that local server instead.
set -euo pipefail

if command -v docker >/dev/null 2>&1 && docker info >/dev/null 2>&1; then
  docker rm -f catstream-pg-test >/dev/null 2>&1 || true
  docker run -d --name catstream-pg-test \
    -e POSTGRES_USER=catstream \
    -e POSTGRES_PASSWORD=catstream \
    -e POSTGRES_DB=catstream_test \
    -p 127.0.0.1:55433:5432 \
    postgres:16
  ready=0
  for _ in $(seq 1 60); do
    if docker exec catstream-pg-test pg_isready -U catstream -d catstream_test >/dev/null 2>&1; then
      ready=1
      break
    fi
    sleep 1
  done
  if [[ "$ready" -ne 1 ]]; then
    echo "postgres container did not become ready" >&2
    docker logs catstream-pg-test >&2 || true
    exit 1
  fi
  {
    echo "CATSTREAM_TEST_DATABASE_URL=Host=127.0.0.1;Port=55433;Username=catstream;Password=catstream;Database=catstream_test;Timeout=5;SSL Mode=Disable"
  } >> "$GITHUB_ENV"
  exit 0
fi

echo "docker is unavailable; creating a database on the local PostgreSQL server" >&2
if ! sudo -n -u postgres psql -v ON_ERROR_STOP=1 -c "SELECT 1" >/dev/null 2>&1; then
  echo "neither docker nor local postgres admin access is available" >&2
  exit 1
fi

db_name="catstream_ci_${GITHUB_RUN_ID:-manual}"
sudo -n -u postgres psql -v ON_ERROR_STOP=1 <<'SQL'
DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'catstream') THEN
    CREATE ROLE catstream LOGIN PASSWORD 'catstream';
  END IF;
END
$$;
SQL
if ! sudo -n -u postgres psql -tAc "SELECT 1 FROM pg_database WHERE datname = '${db_name}'" | grep -q 1; then
  sudo -n -u postgres psql -v ON_ERROR_STOP=1 -c "CREATE DATABASE ${db_name} OWNER catstream"
fi
sudo -n -u postgres psql -v ON_ERROR_STOP=1 -d "$db_name" -c "GRANT ALL ON SCHEMA public TO catstream"
{
  echo "CATSTREAM_TEST_DATABASE_URL=Host=127.0.0.1;Port=5432;Username=catstream;Password=catstream;Database=${db_name};Timeout=5;SSL Mode=Disable"
} >> "$GITHUB_ENV"
