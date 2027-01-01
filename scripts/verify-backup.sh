#!/usr/bin/env bash
# Round trip of backup-database.sh and restore-database.sh against a local server and a fake bucket.
# Needs the PostgreSQL client, age, the AWS client, moto_server and the application already built.
# Usage: verify-backup.sh <URL of a local PostgreSQL server, without database>
set -euo pipefail

server=${1:?Usage: $0 <URL of a local PostgreSQL server, without database>}
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
pids=()
names=(backup_source backup_check backup_restored backup_none)
drop() { for name in "${names[@]}"; do psql "$server/postgres" -Xqc "DROP DATABASE IF EXISTS $name WITH (FORCE)" 2> /dev/null; done; }
trap 'kill "${pids[@]}" 2> /dev/null || true; drop; rm -rf "$work"' EXIT
fail() { echo "FAIL: $1" >&2; exit 1; }
wait_for() { for _ in $(seq 120); do "$@" > /dev/null 2>&1 && return; sleep 0.5; done; fail "timeout: $*"; }

drop
for name in "${names[@]}"; do psql "$server/postgres" -Xqc "CREATE DATABASE $name"; done

(cd "$here/.." && DATABASE_URL="$server/backup_source" ASPNETCORE_URLS=http://127.0.0.1:5098 exec dotnet bin/Debug/net10.0/GastroApp.dll) > "$work/app.log" 2>&1 &
pids+=($!)
moto_server -p 5567 > "$work/moto.log" 2>&1 &
pids+=($!)
wait_for grep -q "Now listening" "$work/app.log"
wait_for curl -s http://127.0.0.1:5567/
psql "$server/backup_source" -Xqc "INSERT INTO \"ProductCategories\" (\"BusinessId\", \"Name\", \"NormalizedName\") SELECT \"Id\", E'Ñandú \"asado\"\\t\\n\\\\', 'x' FROM \"Businesses\""

age-keygen -o "$work/key" 2> /dev/null
export BACKUP_DATABASE_URL="$server/backup_source" BACKUP_VERIFY_URL="$server/backup_check" BACKUP_AGE_RECIPIENT
BACKUP_AGE_RECIPIENT=$(age-keygen -y "$work/key")
export BACKUP_S3_ENDPOINT=http://127.0.0.1:5567 BACKUP_S3_BUCKET=copies AWS_ACCESS_KEY_ID=test AWS_SECRET_ACCESS_KEY=test AWS_DEFAULT_REGION=us-east-1
aws s3 mb --endpoint-url "$BACKUP_S3_ENDPOINT" s3://copies > /dev/null

"$here/backup-database.sh"
aws s3 cp --only-show-errors --recursive --endpoint-url "$BACKUP_S3_ENDPOINT" s3://copies/database "$work/stored"
copy=$(ls "$work"/stored/*.age)
"$here/restore-database.sh" "$copy" "$work/key" "$server/backup_restored"

content() { pg_dump --no-owner --inserts "$server/$1" | grep -v '^\\\(un\)\?restrict'; }
diff <(content backup_source) <(content backup_restored) > /dev/null || fail "the restored database is different."

"$here/restore-database.sh" "$copy" "$work/key" "$server/backup_restored" 2> /dev/null && fail "it restored over existing data."
BACKUP_DATABASE_URL="$server/backup_none" BACKUP_VERIFY_URL="$server/backup_none" "$here/backup-database.sh" 2> /dev/null && fail "it stored an empty database."
[[ $(aws s3 ls --endpoint-url "$BACKUP_S3_ENDPOINT" s3://copies/database/ | wc -l) -eq 1 ]] || fail "a refused copy was stored."

echo "Backup round trip: OK"
