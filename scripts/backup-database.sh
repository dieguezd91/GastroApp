#!/usr/bin/env bash
# Copies the whole database, proves that the copy can be restored, encrypts it and stores it in a private S3 bucket.
# See Docs/Architecture/Backups.md. The log of a run is public: nothing here prints rows or connection data.
set -euo pipefail

: "${BACKUP_DATABASE_URL:?}" "${BACKUP_VERIFY_URL:?}" "${BACKUP_AGE_RECIPIENT:?}" "${BACKUP_S3_ENDPOINT:?}" "${BACKUP_S3_BUCKET:?}"

fail() { echo "ERROR: $1" >&2; exit 1; }

umask 077
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

[[ $BACKUP_DATABASE_URL != *-pooler.* ]] || fail "BACKUP_DATABASE_URL goes through the connection pooler: use the direct connection."

pg_dump --format=custom --no-owner --no-privileges --file="$work/dump" "$BACKUP_DATABASE_URL" 2> "$work/errors" || {
    grep -q "server version mismatch" "$work/errors" && fail "pg_dump is older than the server: raise the PostgreSQL version in the workflow."
    fail "pg_dump could not copy the database."
}

# A rejected row would appear in the message of pg_restore, so it stays out of the log.
pg_restore --no-owner --no-privileges --exit-on-error --dbname="$BACKUP_VERIFY_URL" "$work/dump" 2> "$work/errors" \
    || fail "The copy could not be restored into the verification database."
businesses=$(psql "$BACKUP_VERIFY_URL" -XAtc 'SELECT COUNT(*) FROM "Businesses"' 2> "$work/errors") \
    || fail "The copy is not a GastroApp database."
[[ $businesses -gt 0 ]] || fail "The copy has no business: check which database it is."

name="gastroapp-$(date -u +%Y%m%dT%H%M%SZ).dump.age"
age --recipient "$BACKUP_AGE_RECIPIENT" --output "$work/$name" "$work/dump"

# R2 and B2 do not accept every checksum that the client adds by default.
export AWS_REQUEST_CHECKSUM_CALCULATION=when_required AWS_RESPONSE_CHECKSUM_VALIDATION=when_required
aws s3 cp --only-show-errors --endpoint-url "$BACKUP_S3_ENDPOINT" "$work/$name" "s3://$BACKUP_S3_BUCKET/database/$name" 2> "$work/errors" \
    || fail "The copy could not be uploaded."
stored=$(aws s3api head-object --endpoint-url "$BACKUP_S3_ENDPOINT" --bucket "$BACKUP_S3_BUCKET" --key "database/$name" --query ContentLength --output text 2> "$work/errors") \
    || fail "The uploaded copy was not found."
[[ $stored == "$(stat -c %s "$work/$name")" ]] || fail "The uploaded copy is incomplete."

echo "Stored database/$name ($stored bytes), restored and checked."
