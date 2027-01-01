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

age --decrypt --identity "$key" --output "$work/dump" "$file"
pg_restore --no-owner --no-privileges --exit-on-error --single-transaction --dbname="$target" "$work/dump"
psql "$target" -XAt <<'SQL'
SELECT 'Businesses: ' || COUNT(*) FROM "Businesses";
SELECT 'Sales: ' || COUNT(*) || ', the last one on ' || COALESCE(MAX("Date")::text, '-') FROM "Sales";
SQL
