# Backups and data export

`/settings/backup` (`ResetBusinessData`) lets the owner take the data away and go back after a mistake. It needs PostgreSQL.

## Copies to go back

`WorkspaceBackup` holds every row of the business, compressed, in the same database. It protects from mistakes, **not from losing the database**: that needs the backups of the database provider, or the commands below.

- A copy is made by hand, before **Reiniciar datos** (in the same transaction, so nothing is deleted without it) and before going back to another copy. The latest `WorkspaceBackup.MaxPerBusiness` are kept.
- `TenantSnapshot` takes the tables and columns from the EF model, so a new table is included without changing it. A table without `BusinessId` belongs to the business through its cascading foreign keys. What is left out is listed in `TenantSnapshot.Excluded`: sessions, cart drafts, idempotency records, and the plan and payments of the service.
- Going back deletes the current rows and inserts the copied ones with their identifiers, in one transaction, and then reloads the shared workspace. Users that still exist keep their current password and role; deleted ones return. Electronic documents authorized after the copy stop being listed, although ARCA keeps them.
- Tables and columns added after a copy keep their default values. A new required column needs a database default.
- Identifiers of a copy are never given to another row: `ReadGlobalMaxIds` counts `MaxIdsJson`, and the sequences never go backwards.

## Export

`BackupService.ExportAsync` writes a zip with one spreadsheet of each kind of record, account payments still pending included, with a semicolon and a decimal comma. It carries no passwords or PINs. It cannot be loaded back.

## Copies of the whole database

For whoever runs the server. Restore into an empty database and check it before pointing the application to it:

```
pg_dump --format=custom --no-owner --file=gastroapp.dump "$DATABASE_URL"
createdb gastroapp_restored
pg_restore --no-owner --exit-on-error --dbname=gastroapp_restored gastroapp.dump
```
