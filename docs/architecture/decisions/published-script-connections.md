# Hidden connections for published scripts

**Status:** approved by the Product Owner on 31 December 2026, planned for v0.25.0. It needs a security review.
Part of [#770](https://github.com/etl-sql/ETL-SQL/issues/770).

## Why

A script on a workstation or in a shared folder can give away a server name or a password. `NO_SAVE_CONNECTION` and
`NO_SAVE_SENSITIVE` protect those files. A published script is not such a file: the Orchestrator keeps it in its database.
But the published copy still holds the server names and the encrypted passwords, and everyone who may read bundles can read
it. `EXPORT SCRIPT` also writes it back into a folder.

## Goals

- A published script holds only references. Somebody who gets a copy learns no server, user or password.
- Publishing does this by itself. The author changes nothing, and the source file stays as it is.
- A job runs as before, without a password and without a question.
- A new password needs no new version.

**Not goals:** hiding values from an administrator of the Orchestrator's computer, who has the database and its key.
Protecting jobs that point to a script file: they stay for development, and a run warns about them. Replacing the shared
connections of the Portal.

**It has failed if** a hidden value appears in a stored script, an export, a log or an error message, if another bundle can
use it, or if a job that ran before publishing stops running.

## Approaches

| Approach | Trade-off |
| :--- | :--- |
| **A. A hidden store for each bundle (chosen)** | Nobody has to create or name anything, and it works without a Portal. It needs new tables, and rules about who may publish a new version |
| B. Create shared connections in the Portal | Uses what exists. But the list fills with entries that nobody made, names collide, and an Orchestrator without a Portal has no list |
| C. Encrypt the values in the script | Small, and v0.25.0 does it as a first step. Server names stay readable, and each copy can be attacked |

The Product Owner chose A on 31 December 2026.

## How it works

The author writes, and the file keeps:

```sql
CREATE CONNECTION dw AS MSSQL(HOST = 'prod-sql01', DATABASE = 'Sales', USER = 'etl', PASSWORD = 'ENC:…');
```

The published copy holds:

```sql
CREATE CONNECTION dw AS MSSQL('SHARED:finance-load/dw');
```

A normal shared connection can't have `/` in its name, so the two never collide.

### What moves

| In the script | In the published copy |
| :--- | :--- |
| Target and options of `CREATE CONNECTION` | One hidden connection |
| `LINEAGE_NAME` | Stays, because it is made to be seen |
| `SHARED:` connections and `SECRET:` references | Stay as they are |
| A protected `DECLARE` with a value | `SECRET:finance-load/<name>` |
| A password option of another statement | `SECRET:finance-load/<name>` |

Some things can't move: a server name in a comment or a normal text, network paths, web addresses, and a connection that
the script builds from variables. Publishing lists them with file and line, without the value. If one of them is a
plaintext password, publishing stops.

### Who can use a hidden value

- Only a run of a script from the same bundle. The Orchestrator decides that, not the script and not the worker process.
  In another script, the reference is an error that says so.
- A script can't change the server of a hidden connection. The rule for shared connections already does this.
- An administrator sees the name, the type and when it was last changed. They can replace or delete a value, never read
  it. Both are recorded.

### Who can publish a new version

Today a bundle has no owner, so everyone who may publish can add a version to every bundle. That version could use the
hidden connections and copy the data elsewhere. So:

- A bundle has an owner: a group, a user or a service account. With a group, the bundle still has an owner when a person
  leaves. The Product Owner asked for that.
- The first publisher can name a group that they belong to. Otherwise they own the bundle themselves.
- Only the owner, somebody with the `MANAGE` right or an administrator can publish a new version. For everyone else it is
  an error. For a group, every member who may publish counts as the owner.
- Bundles use the same rights as jobs, so an owner can give a user, a group or a service account a right to their bundle.
  Only an administrator can change the owner, as for jobs.
- Each version records the person who published it, also when a group owns the bundle.
- If the owner leaves or the group is deleted, jobs keep running. An administrator then names a new owner.
- Existing bundles have no owner. Until an administrator names one, only administrators can publish to them. The existing
  commands for jobs without an owner get bundles too.
- An Orchestrator that has only an API key has no users. There, the key is the owner.

Jobs stay as they are: a group can have the `MANAGE` right for a job, but not own it, because a job can run with the
rights of its owner.

### New versions and new passwords

- Each version remembers which hidden values it uses. A version that a job is pinned to keeps its server.
- If a value in the source didn't change since the last version, the new version uses the stored one. So a password that an
  administrator replaced is not undone by an old source file.
- If it changed, the new version gets a new hidden value, and older versions keep theirs.
- A placeholder that `NO_SAVE_CONNECTION` or `NO_SAVE_SENSITIVE` wrote also means the stored value. Without a stored value,
  publishing stops and names the connection.
- Hidden values that no version uses are deleted with the last version that used them.

### Storage and other hosts

- Values are encrypted with the Orchestrator's key, like the encrypted values in bundles today. Several Orchestrators on one
  database need the same key file (`ETLSQL_MACHINE_KEY_FILE`).
- An export of a tenant to another host has the names, but not the values. After the import, an administrator enters them.
- `ENCRYPT = KEYFILE` encrypts with a key that a run doesn't read. With hidden values it has no purpose, so it is removed,
  and the message names the key file setting of the host.

### What people see

- Logs, error messages, lineage and `eng.` tables show the reference. The server name and the user of a hidden connection
  are removed from messages like a password is.
- Versions that were published earlier stay as they are and still run. A list shows which ones still hold values, so that
  they can be published again.

## Left to the builder

- Names of the tables, and the statements and screens for replacing a value.
- How a second connection with the same name in one bundle is numbered.

## Steps

Each step is complete on its own.

1. Publishing encrypts plaintext passwords, without new tables ([#769](https://github.com/etl-sql/ETL-SQL/issues/769), done).
2. Owners and rights of bundles.
3. The hidden store, connections, and the check on the Orchestrator.
4. Protected variables and password options.
5. Replacing and deleting values, the list of old versions, and the export to other hosts.
6. The same for reports in the Portal.

## Tests

- Each row of "What moves", published from the same computer and to a remote Orchestrator, then run as a job.
- A stored version, an export, the log, a failed connection and `eng.bundle_files` hold no server, user or password.
- A reference in another bundle, in a script file and in another tenant is refused.
- Somebody without rights to the bundle can't publish to it. A member of the group that owns it can, and no longer can
  after leaving the group.
- Jobs keep running when the owner is deleted.
- A replaced password works for a pinned job, and stays after publishing from an unchanged source.
- A version from before the upgrade still runs.
