# Backups and data export

`/settings/backup` (`ResetBusinessData`) lets the owner take the data away and go back after a mistake. It needs PostgreSQL.

## Copies to go back

`WorkspaceBackup` holds every row of the business, compressed, in the same database. It protects from mistakes, **not from losing the database**: that is what the copies outside the database are for.

- A copy is made by hand, before **Reiniciar datos** (in the same transaction, so nothing is deleted without it) and before going back to another copy. The latest `WorkspaceBackup.MaxPerBusiness` are kept.
- `TenantSnapshot` takes the tables and columns from the EF model, so a new table is included without changing it. A table without `BusinessId` belongs to the business through its cascading foreign keys. What is left out is listed in `TenantSnapshot.Excluded`: sessions, cart drafts, idempotency records, and the plan and payments of the service.
- Going back deletes the current rows and inserts the copied ones with their identifiers, in one transaction, and then reloads the shared workspace. Users that still exist keep their current password and role; deleted ones return. Electronic documents authorized after the copy stop being listed, although ARCA keeps them.
- Tables and columns added after a copy keep their default values. A new required column needs a database default.
- Identifiers of a copy are never given to another row: `ReadGlobalMaxIds` counts `MaxIdsJson`, and the sequences never go backwards.

## Export

`BackupService.ExportAsync` writes a zip with one spreadsheet of each kind of record, account payments still pending included, with a semicolon and a decimal comma. It carries no passwords or PINs. It cannot be loaded back.

## Copies outside the database

`.github/workflows/backup.yml` runs every day at 04:17 (Argentina) and can also be started by hand. `scripts/backup-database.sh`:

1. Copies the whole database with `pg_dump`, without going through the application: it works even if the application is down.
2. Restores the copy into a throwaway database and checks that it has a business. A copy that cannot be restored is not stored, and the run fails.
3. Encrypts it with [age](https://age-encryption.org) for a public key. Neither GitHub nor the storage provider can read it.
4. Stores it in a private S3 bucket (Cloudflare R2, Backblaze B2 or similar) as `database/gastroapp-<UTC date>.dump.age`, and checks its size.

What is lost if the database is lost is what was loaded since the last copy: up to one day.

**The private key is the only way to open the copies.** Keep it in two places outside GitHub, the storage provider and the database provider. Without it the copies are useless.

The repository is public, so the log of a run never prints rows or connection data, and no copy is left as an artifact. GitHub sends an email when a scheduled run fails, and turns the schedule off after 60 days without activity in the repository.

### Setup

It stays off until `BACKUP_ENABLED` is `true`.

1. Create the key with `age-keygen -o gastroapp-backup.key` and store the file safely. It prints the public key (`age1…`).
2. Create a private bucket. Keep public access off, lock the objects for 30 days so that a stolen credential cannot delete them, and delete them after 90.
3. Create a credential that can only read and write objects of that bucket.
4. In GitHub, **Settings → Secrets and variables → Actions**:

| Kind | Name | Value |
| --- | --- | --- |
| Secret | `BACKUP_DATABASE_URL` | Direct connection to the database, without the pooler (in Neon, turn off **Connection pooling** to copy it) |
| Secret | `BACKUP_S3_ENDPOINT` | `https://<account>.r2.cloudflarestorage.com`, or the one of the provider |
| Secret | `BACKUP_S3_BUCKET` | Name of the bucket |
| Secret | `BACKUP_S3_ACCESS_KEY_ID`, `BACKUP_S3_SECRET_ACCESS_KEY` | The credential |
| Variable | `BACKUP_AGE_RECIPIENT` | The public key |
| Variable | `BACKUP_ENABLED` | `true` |

5. Start **Actions → Database backup → Run workflow** and restore that first copy as below.

### Restoring

It always goes to a new, empty database; the script refuses any other. It needs `age` and a PostgreSQL client at least as new as the one of the workflow, and the new database must be PostgreSQL 17 or newer. On Windows, run it in WSL.

```
scripts/restore-database.sh gastroapp-20270101T071700Z.dump.age gastroapp-backup.key "postgresql://…/restored"
```

It prints how many businesses and sales there are and the date of the last sale. Then point `DATABASE_URL` of the application to the restored database: on startup it applies the migrations that are missing. Try it every few months, not only when it is needed.

`scripts/verify-backup.sh` tests the whole round trip with a local server and a fake bucket. It runs on pull requests that change the copies or the migrations.
