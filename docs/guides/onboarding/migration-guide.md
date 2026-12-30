# ETL-SQL Migration Guide (v0.25.0)

This guide covers migration checks for the current release candidate. Review the
[release notes](../../releases/README.md) and
[BREAKING_CHANGES.md](../../../BREAKING_CHANGES.md) before validating scripts and deployment.
Earlier version notes below remain historical guidance; they do not establish support for retired
storage or encryption formats.

For current syntax, prefer [Getting Started](getting-started.md), the [Syntax Index](../../syntax-index.md), [Statement Reference](../../reference/statements/README.md), [Data Connectors](../../reference/connectors/README.md), and [Report SQL](../feature-guides/report-sql.md).

---

> **Applies to:** every deployment profile. Script-level changes affect everyone; the Portal and Orchestrator sections apply only where you run them.

## Upgrade Checklist

1. Run the script through the current linter.
2. Replace old report layout experiments with the current `CREATE PAGE`, `CREATE CONTAINER`, `CREATE BUTTON`, and `CREATE VISUAL` forms.
3. Replace page, container, or visual visibility options with `VISIBLE = ON|OFF`.
4. Confirm portal deployments have a `Portal:Jwt:Secret` value of at least 32 characters.
5. Confirm portal-to-orchestrator URLs use the current service ports: Portal `5000`/`5002`, Orchestrator `5001`/`5003`.
6. Run the relevant smoke lane from [Testing.md](../../../Testing.md).

---

## v0.24.0 Upgrade Notes

Test the upgrade on a copy of your deployment, with the same service account, tenants and connection
permissions. [BREAKING_CHANGES.md](../../../BREAKING_CHANGES.md) has the exact error text for each change below.

### Back up before you upgrade

1. Finish or cancel interrupted runs. They can't be resumed after the upgrade.
2. Back up the Portal and Orchestrator databases, the snapshot storage, `Session:Root`, the configuration
   files and the encryption keys. Keep them together as one set.
3. Restore the set somewhere isolated and check that it opens.

**To roll back**, reinstall the previous version and restore the whole set. Older Portal builds can't read
`ETLSNAP2` snapshots or `dp2:` and `ps2:` secrets, which v0.24.0 writes. Secrets and reports changed after
the backup have to be entered or run again.

### Program files

- **Copy the whole `bin` folder of the portable download.** The programs share .NET and the engine in that folder, so
  an executable copied on its own doesn't start.
- **For a job that copies one file, use the separate CLI download** `ETL-SQL-CLI-v0.24.0-<platform>.zip`.

### Protected values

- **Protection follows the value.** Anything computed from a `SECRET`, `ENCRYPTED`, `SENSITIVE` or
  `PASSWORD` value is protected too. It shows as `********` and is refused in tables (including `#temp`),
  files, messages, native SQL, external programs and `EXEC` text. Use protected values only to authenticate
  and as encryption keys. If a script must store or show a value, don't declare it protected.
- **`SET SHOW_SECRETS ON` and `SET SHOW_PASSWORD ON` are syntax errors.** Delete them. `OFF` still parses
  with a warning and is rejected from v0.25.0.
- **`SECRET` and `SENSITIVE` now behave as `ENCRYPTED`.** Comparisons see the real value, not the `ENC:` text.
  Put `USE PASSWORD` above protected declarations, or set `ETL_SQL_MASTER_PASSWORD`. Values last until the
  session ends.
- **Unattended runs stop on plaintext credentials** when no script password is available to seal them. Use
  `SECRET:` or `SHARED:` references, sealed `ENC:` values or runtime parameters, or run the script once
  interactively to seal it.
- **Comments are never sealed or scrubbed.** Remove credentials from comments. The linter warns about them.
  An `enc:` prefix now counts as sealed in any letter case.

### Child scripts

- **Script passwords aren't shared.** A child no longer uses its caller's `USE PASSWORD`. Set
  `ETL_SQL_MASTER_PASSWORD`, or pass the password to a protected parameter and run
  `USE PASSWORD @parameter` in the child.
- **`OUTPUT` keeps the child's protection.** The caller's variable becomes protected, so it can't be printed,
  selected or stored.
- **`RUN SCRIPT @path` refuses an unprotected value for a protected parameter.** Declare the source protected
  in the caller.
- **A child named by a literal path can't change during the run.** If the script writes the child first, put
  the path in a variable.

### Resuming and checkpoints

- **`--resume` needs unchanged scripts** and a session saved by v0.24.0. Start a new run after an edit or the
  upgrade. See [Moving from v0.23](../pipelines/script-resilience-and-checkpoints.md#moving-from-v023-failed-jobs-you-used-to-edit-and-resume).
- **Without a key provider, checkpoints hold no protected values or connection credentials.** Pass protected
  inputs again with `--var`. Put `CREATE CONNECTION` and `ALTER CONNECTION` at the top level of the script,
  and run `USE DOCKER` after the checkpoint label.
- **Old session folders can still hold credentials.** Once you no longer need to roll back, delete them from
  `Session:Root`.
- **Don't read `metadata.db` directly.** Protected values in it are encrypted or absent.

### Orchestrator jobs

- **Workers don't inherit service secrets.** A job that opened `ENC:` values with the service's
  `ETL_SQL_MASTER_PASSWORD` now stops. Publish the script as a bundle, or use `SECRET:` or `SHARED:` references.
- **`SHARED:` entries need an access list.** Give each local catalog entry an owner, principals, groups or a
  tenant, or admit it with `Governance:Connections:LegacyUnrestricted`.
- **Jobs without an owner can't use direct `SECRET:` references.** Assign one with
  `etl-sql admin orchestrator set-owner` and grant that owner a catalog connection.
- **In-process jobs need a declared trusted host.** Set `Jobs:UseProcessSpawning=true`, which is required for
  more than one tenant. Otherwise declare `Execution:TrustDomain=SingleTrusted` with its custodian, scope and
  expiry. This also applies to the Portal without a remote Orchestrator, and to the TUI.
- **Tenant sessions moved to `Session:TenantRoot`.** Add it to external backup and cleanup jobs. Rerun
  interrupted tenant jobs from the start. A custom `Jobs:ArgumentsTemplate` must start the ETL-SQL executable.
- **Incremental jobs now continue from their last run.** Since v0.18.0, scheduled jobs lost their `WATERMARK` and
  `SET_JOB_STATE` values and loaded all rows each time. The first run after the upgrade loads everything once
  more. Check your targets for duplicate rows, and remove a workaround that relies on a full load.
  Users who run a changed incremental pipeline from the Portal need `MANAGE` on its Orchestrator job.
- **A script that you run yourself, outside the Orchestrator, now fails if its saved state can't be read or saved.** It
  used to end as a success and could load the same rows again. Give the account write access to the script's folder,
  where the `.etlstate` file is. If a log has the warning `Failed to commit local job state` or
  `Failed to read local job state`, check the target for duplicate rows.
- **A job that started isn't retried.** `MAX_RETRIES` now covers only failures before the script starts. Set up
  an alert for failed runs, check what the run wrote, then start it again.
- **Set `Orchestrator:TenantId` when one Portal owns the Orchestrator.** Use the Portal's tenant (default
  `portal-host`). Without it, Portal admins can't stop the scheduler or manage host-wide secrets.
- **Docker Compose reads its secrets from `.env`.** Create it before you start the new files. See the
  [installation guide](../../administration/platform/installation.md).
- **Hardened tools need gVisor or Kata.** Other container runtimes are refused.
- **Hardened and Dedicated sandbox profiles need 256 MB.** The Orchestrator doesn't start if `MaxMemoryBytes` is
  below 268435456.
- **Check the `Security` settings.** An empty `AllowedHosts` list now denies every host, and invalid entries stop
  startup.
- **OpenLineage job names no longer use the operating-system user.** Declare `@job` in the script header to
  choose the name.
- **Subscriptions follow job permissions.** Give authors the OrchestratorManager role. In each tenant, create
  earlier subscriptions again, then drop the old `SUB:` jobs.

[Governance](../../administration/platform/governance.md) covers the catalog, ownership and trusted-host settings.

### Portal, reports and tenant bundles

- **A report's parameters are the variables it declares.** Add a declaration, such as
  `DECLARE @region VARCHAR(50) INPUT;`, for each value a host or an exported filter list reads.
- **Snapshots and Portal secrets can't be copied** to another key, name or tenant. Run the report again, or
  enter the secret again.
- **Tenant bundles need a verified signature.** Pass `--operator-key` with the operator's published key.
  `--allow-unsigned` skips the check for a bundle you moved yourself.
- **Forwarded client certificates need a trusted proxy.** List the TLS proxy addresses in
  `Portal:PolicyAuthority:TrustedProxies` before you upgrade, or enrolled machines get a 403.

### SQLite connections

- **`UPDATE`, `DELETE` and `INSERT OR REPLACE` on SQLite are refused.** Run them in
  `EXECUTE local_db BEGIN ... END`.
- **SQLite tables can't be replaced by ETL-SQL statements.** `SELECT ... INTO`, `TRANSFORM`, `GENERATE`,
  `COMPARE DATASETS` and `EXEC ... INTO` a SQLite table fail. Use `INSERT INTO`, which appends.
- **Load other destinations through a `#temp` table.** A query that reads SQLite can't write directly to a
  file or another database.
- **Check queries over text columns.** ETL-SQL's comparison rules now apply, not SQLite's.
- **Look for `SQLITE_TYPE_MISMATCH` in the run's output.** It names the columns that hold another kind of value than
  they declare. See [Values that don't fit their column](../../reference/connectors/databases/sqlite.md#values-that-dont-fit-their-column).

[What is refused](../../reference/connectors/databases/sqlite.md#what-is-refused) has the full list, with
alternatives.

### Queries

Version 0.24.0 corrects many queries that gave a wrong result without an error. Run your scripts on test data, and
compare the results with the ones of the old version. A difference is usually a correction.

**Now an error** (the message says what to change):

- **A column name that two joined tables have.** Name the table, as in `d.v`.
- **A subquery used as one value that returns more than one row or column.** Use an aggregate, or `TOP 1` with `ORDER BY`.
- **A column that the target table does not have** in `INSERT`, `BULK INSERT` or `MERGE`. Its values were lost.
- **`INSERT INTO #x` when nothing created `#x`.** Use `CREATE TABLE`, or `SELECT ... INTO #x`.
- **A procedure or function call that does not match the parameters**, and an unknown date part, as in `DATEPART`.
- **`T` and `S` in a `MERGE` without aliases.** Write `MERGE INTO #a AS T USING #b AS S`.
- **`SET @t = @t + 1` in several branches of `PARALLEL`.** Insert the values into a `#temp` table and add them up later.
- **`|`, `&`, `^` and `~` as operators.** They were removed from the script. Use `BITOR`, `BITAND`, `BITXOR` and `BITNOT`.

**Another result:**

- **Spaces at the end do not count in a comparison**, so `'ab ' = 'ab'` is true. `CHAR(n)` always has `n` characters.
- **Regular expressions match case.** Add the flag `'i'` to ignore case.
- **`SELECT @a = x FROM t` sets the variable.** It compared the two values.
- **`SET @x = value` converts the value** to the declared type of `@x`, or fails.
- **`COMPARE DATASETS` reports a change of case only**, and refuses a key that is there twice.
- **`ROLLBACK` undoes `ALTER TABLE` on a temp table.**

### Numbers and times

- **Integer casts check the range.** `CAST(300 AS TINYINT)` fails, and `TRY_CAST` returns `NULL`. New Parquet
  files store `INT` as `INT32`. Cast to `BIGINT` if a reader needs `INT64`.
- **`AVG` over integers keeps the fraction.** Cast the result where a whole number is wanted.
- **A whole result of `AVG`, `ROUND`, `FLOOR` or a division of decimals prints as `3.0`**, and a division after it keeps
  the fraction. Use `CAST(... AS INT)` where the text must be `3`.
- **`MONEY` rounds to 4 decimals.** Use `DECIMAL(p, s)` for more.
- **`1,5` is not a number.** It was read as 15. Use `REPLACE(v, ',', '.')` for a decimal comma.
- **`24:00:00` is not a `TIME`.** It was read as 24 days. Write `1.00:00:00` for one day.
- **`TIME` values below zero or of 24 hours and more sort by duration**, not as text.

### Connections, files and keys

- **Deleting local folders needs `RECURSIVE = ON`.** `DELETE DIRECTORY` refuses a non-empty directory, and
  `DELETE DIRECTORY_CONTENTS` refuses one with subdirectories. Add `WITH (RECURSIVE = ON)` where the script
  means to delete everything.
- **Replacing a PARQUET or XML file takes the query's columns.** `SELECT … INTO` no longer keeps the old file's
  columns. List the columns you need, or use `TRUNCATE TABLE` followed by `INSERT INTO` to keep the old ones.
- **Reading a missing file is an error.** Guard an optional source with `IF FILE_EXISTS('<path>') BEGIN … END`.
  Create a file with `INSERT` or `SELECT … INTO` before you update it. An empty file keeps its columns, and
  naming a column it doesn't have can fail.
- **File connectors reject options they don't support**, and values they don't know. Remove or correct them, in `SHARED:`
  entries too. `BULK INSERT` does the same.
- **A line break inside a quoted CSV field stays in the field.** It ended the row. Remove code that repaired such rows.
- **A directory listing has nine columns**, with names such as `file_name`. Correct code that uses `SELECT *` from it.
- **An unknown `SSL_MODE` fails** for PostgreSQL and MySQL. The error lists the valid modes.
- **SMTP and FTP logins need TLS.** Add `USE_SSL = TRUE` for SMTP or `USE_SSL = 'EXPLICIT'` for FTP. For a
  server without TLS, `ALLOW_PLAINTEXT_AUTH = ON` allows the login and logs a warning.
- **SQL Server: use `ROLLBACK` in `CATCH`.** After an error that makes the server end the transaction, later
  statements fail until `ROLLBACK`. They used to be saved outside the transaction.
- **Replacing a MySQL table no longer restarts `AUTO_INCREMENT`,** and it runs delete triggers. Run
  `TRUNCATE TABLE` first if you need the counter to restart. After a deadlock, use `ROLLBACK` in `CATCH`.
- **Oracle writes refuse text that is too long for its column.** They used to cut it without an error. Widen the
  column or shorten the value. Scripts that replace an Oracle table need the `DELETE` privilege.
- **ODBC, Neo4j and MongoDB destinations are replaced all or nothing.** After a replacement fails inside an ODBC or
  Neo4j transaction, use `ROLLBACK`; `COMMIT` now fails. Neo4j writes are no longer repeated automatically after a
  temporary error such as a deadlock. An ODBC table that is not known to support rollback is refused; use
  `TRUNCATE TABLE` and then `INSERT INTO`.
- **Snowflake and BigQuery tables, and MySQL tables without transactions, can't be replaced.** `SELECT … INTO` and
  `MERGE` fail with `REPLACE_UNSAFE`, because a failure could lose the old rows. Use `TRUNCATE TABLE` and then
  `INSERT INTO` if that is acceptable, or let the database do the work inside `EXECUTE … BEGIN … END`.
- **`MERGE` can fail when others write to the same table.** If another session changed the table while the statement ran
  (from v0.25.0, only if it changed one of the matching rows of a table with a primary key), it fails with `DESTINATION_CHANGED` and changes nothing. It used to undo the other change. Run it again, or schedule
  the two jobs apart. The same applies to an `UPDATE` or `DELETE` that the engine computes itself, and to a `TRANSFORM`
  that reads its own target.
- **`TRANSFORM ... USING SCD2` refuses loads that would damage the history:** an `EFFECTIVE_DATE` before the latest date
  of a changed key, a time in it for a `DATE` column, and a target with several current rows for a key. The target now
  keeps its own column types. Earlier versions took those of the snapshot, so check temporary-table and file dimensions
  for shortened values, and all dimensions for versions that end before they start or overlap.
- **Statements for a whole folder follow the rules for its files.** `COMPRESS`, `MOVE`, `RENAME` and `DELETE DIRECTORY`
  fail if the script may not use everything in the folder. All except `COMPRESS` also fail if it contains scripts, such
  as `.sql` or `.py` files. Keep generated `.sql` files out of folders that a script cleans up.
- **`TRANSFORM` refuses** a result column with the name of a source column, `REJECT_INTO` with the source table, and an
  option that is given twice.
- **`UPDATE`, `DELETE` and `MERGE` on a single MongoDB server can be refused** with `REWRITE_LOSES_DATA`. In v0.24 that also applies to Neo4j and to MongoDB replica sets. Earlier versions
  silently removed relationships, labels and fields, and turned nested values into text. Check graphs and collections
  that such scripts changed.
- **File writes are staged in the target's folder.** The account needs permission to create files there. Tools that
  watch the folder should ignore `*.etl-stage-*`.
- **SFTP no longer offers SHA-1 and CBC algorithms.** Test connections to old servers before you upgrade. If one
  can't be updated, set `LEGACY_ALGORITHMS = ON` on its connection.
- **RSA keys have a minimum size.** New SSH and PGP keys default to 4096 bits and can't be under 3072.
  Replacing an existing key needs `OVERWRITE = ON`.
- **Encrypted files are standard PGP, with new names.** `ENCRYPT FILE ... PASSWORD` writes `.pgp` instead of `.enc`,
  and a file connection to `sales.csv` writes `sales.zip` with `COMPRESS` (it was `sales.csv.zip`) and
  `sales.zip.pgp` when it also encrypts. `COMPRESS FILE 'sales.csv'` without `TO` writes `sales.zip` too.
  Change scripts and jobs that name these files. `KEYFILE` encrypts no new files; use `PGP_KEY`. Old files still open.
- **PGP output uses AES-256 and SHA-512.** Check that partners can read it. If not, set `PGP_CIPHER` and
  `PGP_HASH` on the statement.

### Lineage

- **With `SET NO_SAVE_CONNECTION = ON`, lineage shows the alias of a connection and not its database**, such as
  `dw.dbo.Orders` instead of `Sales.dbo.Orders`. Give the connection a
  [`LINEAGE_NAME`](../../reference/statements/ddl/lineage-name.md) to choose what is shown.

### Native SQL and generated scripts

- **Native SQL joins an open ETL-SQL transaction**, so `ROLLBACK` undoes it. Move SQL that must persist outside
  the transaction, and remove native `COMMIT` and `ROLLBACK` from inside it. Oracle is unchanged.
- **`INTO` from native SQL loads only the last rowset.** Run one query per `INTO`, or combine them with
  `UNION ALL`.
- **`WITH` values that cannot be used are an error.** Remove `WITH` from MongoDB commands and from a local
  `EXEC (@sql)`, and give each Neo4j marker a value.
- **Native SQL on a file connection runs only `SELECT * FROM FILE`** (`ROOT` for XML). A `WHERE` after it was
  ignored, and is an error now. Use an ordinary query, such as `SELECT * INTO #t FROM f WHERE id = 1`.
- **`gen-script` enforces the published specification.** Use either the single-dataset or the multi-dataset
  shape, set `nullable` on every column, and leave out optional fields that have no value. Without a
  `naming_pattern`, `path` is now the output file, not a directory. Scripts you already generated keep working.

---

## v0.23.1 Upgrade Notes

- **Federated external tools.** Upgrade the Orchestrator and its configured CLI workers together before
  accepting federated jobs. Back up the tool catalog before editing it. Use `etl-sql admin machine tool list`
  to inventory affected tools. Use the original registered casing when modifying a legacy entry. For example,
  `etl-sql admin machine tool grant --name MaskSales --tenant portal-host --principal-kind GROUP --principal <group-key>`
  grants the group in the dedicated Portal's default tenant. Use the tenant ID and stable principal key
  from your deployment. For unattended jobs, configure the Portal lookup and have the job owner
  approve the current saved inline script version. Configure the machine catalog on
  the Orchestrator host so spawned workers use the same settings. Edited entries use the new catalog
  format. Restore the catalog backup if rolling back the worker binaries.
  [Tool grant reference](../../reference/cli/admin-machine-tool-grant.md) · [Scheduled job approval](../../administration/orchestration/orchestrator-portal.md#refresh-tool-identity-for-saved-jobs)

- **Linux native artifact approval.** Set up a restricted worker and an administrator-owned version
  store before requiring native tool approval. Inventory native aliases, publish reviewed executables
  or fixed dash script pairs, and retain older versions for in-flight runs and checkpoints. Back up the catalog before pinning
  aliases. [Native tool approval procedure](../../administration/orchestration/orchestrator-portal.md#approve-native-tools-on-a-restricted-linux-host)

- **Windows native artifact approval.** Configure the Orchestrator to run under a dedicated
  restricted virtual service account. Provision service-specific secrets and place writable state,
  logs, and scratch outside the protected catalog and artifact roots.
  [Restricted Windows service profile](../../administration/orchestration/orchestrator-portal.md#configure-the-restricted-windows-native-tool-profile)

## v0.23.0 Upgrade Notes

- **Windows MSI configuration (`appsettings.defaults.json`):** The MSI no longer runs script custom actions (`configure-portal-jwt.ps1` and `installer-actions.js` are removed) and no longer overwrites `appsettings.json`. Release defaults live in `appsettings.defaults.json` (do not edit); `appsettings.json` holds only operator overrides, and the services bootstrap `appsettings.secrets.json` on first start. Upgrades from v0.22.0 strip values equal to v0.22.0 defaults from `appsettings.json` once. Uninstall keeps runtime data; use `etl-sql admin restore --in-place` for rollback and `etl-sql admin purge-data --confirm` for cleanup.
- **Portal `ScriptIngress` and Studio permissions:** `POST /api/reports` (`PUBLISH REPORT` / script-path publish in `SourceControlled` mode) now requires `ScriptIngress` in addition to `ReportPublish` and folder Manage. Provisioning Orchestrator jobs from Studio pipelines requires read access to the Studio document.
- **Cached report snapshot ACLs:** Refresh older cached snapshots that use `SHARED:` connections so runtime connection dependencies are persisted, and grant connection `Use` permission to readers.
- **Remote orchestration & Gateway bindings:** Re-synchronize remote Orchestrator Gateway connections previously exported without their Gateway binding; tenant-scoped callers must use their own run IDs.
- **Remote file listing schema:** Select columns explicitly from `REMOTE_FILE_LIST` and remote file connections if a downstream consumer expects the previous five-column result.
- **Script and connector behavior:** Add `WITH (RECURSIVE = ON)` to `DELETE DIRECTORY ... AT conn` for non-empty remote folders; run `ENCRYPT`/`DECRYPT`/`COMPRESS`/`DECOMPRESS` locally before transferring; remove `USER`/`PASSWORD` from `MSSQL` connections using `TRUSTED_CONNECTION=TRUE`; attach an explicit schedule to `CREATE JOB` for recurring runs; and run `LocalMachine` vault administration elevated (or use `CurrentUser`).

---

## v0.14.0 Baseline Notes

### Temp File Extension Policy (.tmp Blocked)

For security hardening, `.tmp` files have been removed from the default path whitelist inside the `SecurityService` security guardrails. Scripts performing local temp operations must migrate to `.txt`, `.dat`, `.csv`, or other allowed file extensions.

### High Availability State (PostgreSQL Provider)

Portal and Orchestrator now support a shared PostgreSQL state store instead of local SQLite database files.
To migrate an existing SQLite database to PostgreSQL, run the admin migration CLI:

```bash
etl-sql admin migrate-database --provider postgres --connection-string "Host=localhost;Database=etlsql;Username=admin;Password=..."
```

See [Administration](../../administration/platform/README.md) for database-backed heartbeats, lease fencing, and load balancer session-affinity configurations.

### Row-Level Security (RLS)

Added native session identity variables (`@@CURRENT_USER`, `@@CURRENT_USER_ID`, `@@REAL_USER`, `@@IS_ADMIN`) and helper functions (`HAS_GROUP()`, `USER_GROUPS()`) to filter visual query datasets based on the logged-in viewer's credentials.

---

## v0.7.0 Baseline Notes

### Report Object Visibility

Report pages, containers, visuals, and buttons use `VISIBLE = ON|OFF` for initial visibility.

```sql
CREATE PAGE DetailPage AS DASHBOARD (
    TITLE = 'Detail',
    VISIBLE = OFF,
    STRUCTURE = 'A',
    MAP ('A' = DetailTable)
);
```

Use `VISIBLE = OFF` when an object should be hidden from the initial navigation or delayed until a user action makes it relevant.

### Report Buttons

Buttons use the page-style form:

```sql
CREATE BUTTON OpenDetail AS (
    LABEL = 'Open Detail',
    ACTIONS (ON_CLICK = NAVIGATE_TO_PAGE(DetailPage))
);
```

Do not use typed button aliases or older layout-specific button forms in new scripts.

### Portal JWT Secret Enforcement

The Portal refuses to start if `Portal:Jwt:Secret` is missing or shorter than 32 characters.

Generate and install a portal secret with the CLI:

```bash
ETL-SQL config setup-jwt --update
```

Or generate a secret inside an ETL-SQL session. The statement returns `secret` and `encrypted_config_value`. Copy `secret` into your deployment secret store. The secret is not written to the log.

```sql
GENERATE JWT_SECRET;
```

### `FOR` Loop Implicit Start

`FOR` loops can omit the explicit start value. The implicit start is `1`.

```sql
FOR @i TO 10
BEGIN
    PRINT 'Iteration ' + CAST(@i AS STRING);
END
```

The explicit form remains valid:

```sql
FOR @i = 1 TO 10
BEGIN
    PRINT 'Iteration ' + CAST(@i AS STRING);
END
```

### `GO` Batch Separator

`GO` separates script batches. This is useful when a script needs one batch to define objects or state before a later batch consumes them.

```sql
CREATE CONNECTION src AS MOCKDB();
GO

SELECT * FROM src.Users;
```

### `QUALIFY`

Use `QUALIFY` to filter on window function results without wrapping the query in a CTE.

```sql
SELECT
    DeptID,
    Name,
    Salary,
    RANK() OVER (PARTITION BY DeptID ORDER BY Salary DESC) AS rnk
FROM Employee
QUALIFY rnk <= 2;
```

---

## Validation

Use the fast smoke lanes for local upgrade checks:

```powershell
.\scripts\test-smoke.ps1 -Lane all
```

The SQL Logic Test corpus is deployment-only and intentionally excluded from normal local runs. See [Testing.md](../../../Testing.md) before running it.
