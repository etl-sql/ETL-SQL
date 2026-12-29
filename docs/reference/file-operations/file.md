# FILE Operations
File-level management commands for copying, moving, renaming, deleting, compressing, encrypting, and decrypting individual files.

Syntax:
```text
COPY     FILE 'src_path' TO 'dest_path' [WITH (OVERWRITE = ON|OFF, DATE_SUFFIX = 'format', SUFFIX_SEPARATOR = '_')];
COPY     FILE 'src_path' TO DIRECTORY 'dest_dir' [WITH (OVERWRITE = ON|OFF, DATE_SUFFIX = 'format', SUFFIX_SEPARATOR = '_')];
MOVE     FILE 'src_path' TO 'dest_path' [WITH (OVERWRITE = ON|OFF, DATE_SUFFIX = 'format', SUFFIX_SEPARATOR = '_')];
MOVE     FILE 'src_path' TO DIRECTORY 'dest_dir' [WITH (OVERWRITE = ON|OFF, DATE_SUFFIX = 'format', SUFFIX_SEPARATOR = '_')];
RENAME   FILE 'old_path' TO 'new_name';
DELETE   FILE [IF EXISTS] 'path' [AT <connection>];
COMPRESS FILE 'src_path' TO 'dest.zip';
ENCRYPT  FILE 'src_path' TO 'dest_path' PASSWORD('passphrase');
DECRYPT  FILE 'src_path' TO 'dest_path' PASSWORD('passphrase');
```

Options:
- **OVERWRITE** - Replaces an existing destination file when `ON`.
- **DATE_SUFFIX** - Appends today's date to the destination file name before the extension using a .NET date format such as `yyyyMMdd`.
- **SUFFIX_SEPARATOR** - Separator placed between the base file name and `DATE_SUFFIX`; defaults to `_`.

Deleting safely:
- **IF EXISTS** - Logs that a local file is missing and continues. Without it, a missing local file logs a warning and the script still continues. `IF EXISTS` isn't applied with `AT <connection>`: whether a missing remote file is an error depends on the connector.
- **SET WHAT_IF ON** - Logs the file each statement would copy, move or delete and changes nothing.
- **Path policy** - Script files and blocked file types can't be deleted.

```sql
-- Preview the delete, then run it
SET WHAT_IF ON;
DELETE FILE IF EXISTS 'C:\exports\stale.csv';
SET WHAT_IF OFF;
DELETE FILE IF EXISTS 'C:\exports\stale.csv';
```

```sql
-- Archive today's report as C:\archive\daily_20260722.csv on July 22, 2026
COPY FILE 'C:\reports\daily.csv'
TO DIRECTORY 'C:\archive'
WITH (DATE_SUFFIX = 'yyyyMMdd');

-- Archive yesterday's report with explicit naming when a different date is needed
DECLARE @src VARCHAR = 'C:\reports\daily.csv';
DECLARE @arc VARCHAR = 'C:\archive\daily_' + FORMAT(DATEADD(DAY,-1,GETDATE()),'yyyyMMdd') + '.csv';
COPY FILE @src TO @arc;
COMPRESS FILE @arc TO @arc + '.gz';
DELETE FILE @arc;

-- Encrypt a sensitive export before transfer
ENCRYPT FILE 'C:\export\payroll.csv' TO 'C:\export\payroll.csv.pgp' PASSWORD(@enc_key);
SEND FILE 'C:\export\payroll.csv.pgp' TO 'secure/payroll.csv.pgp' AT PartnerSFTP;
DELETE FILE 'C:\export\payroll.csv.pgp';
```

References:
- [DIRECTORY Operations](directory.md)
- [SET WHAT_IF](../set-commands/set-what-if.md)
- [Specialized Operations](../../administration/platform/README.md)
