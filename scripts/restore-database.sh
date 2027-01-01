#!/usr/bin/env bash
# Decrypts a copy made by backup-database.sh and restores it into an empty database.
# Usage: restore-database.sh <file.dump.age> <key file> <connection URL of the empty database>
set -euo pipefail

[[ $# -eq 3 ]] || { echo "Usage: $0 <file.dump.age> <key file> <connection URL of the empty database>" >&2; exit 2; }
file=$1 key=$2 target=$3

umask 077
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

tables=$(psql "$target" -XAtc "SELECT COUNT(*) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')")
[[ $tables -eq 0 ]] || { echo "ERROR: the database is not empty. Nothing was changed." >&2; exit 1; }

# From version 17 on, pg_restore sets an option that older servers do not know.
server=$(psql "$target" -XAtc "SELECT current_setting('server_version_num')::int / 10000")
client=$(pg_restore --version | grep -oE '[0-9]+' | head -1)
[[ $client -lt 17 || $server -ge 17 ]] || { echo "ERROR: restore into PostgreSQL 17 or newer; this server is $server. Nothing was changed." >&2; exit 1; }

age --decrypt --identity "$key" --output "$work/dump" "$file"
pg_restore --no-owner --no-privileges --exit-on-error --single-transaction --dbname="$target" "$work/dump"
psql "$target" -XAt <<'SQL'
SELECT 'Businesses: ' || COUNT(*) FROM "Businesses";
SELECT 'Sales: ' || COUNT(*) || ', the last one on ' || COALESCE(MAX("Date")::text, '-') FROM "Sales";
SQL
