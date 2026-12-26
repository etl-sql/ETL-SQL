# Lineage names for connections

**Status:** approved by the Product Owner on 26 December 2026, implemented for v0.24.0.
Part of [#266](https://github.com/etl-sql/ETL-SQL/issues/266).

## Why

Lineage should connect scripts that were written separately, without showing servers or cloud accounts. Today it can't
do both:

- An alias such as `dw` only means something inside one script. The lineage history in the Portal stores only the alias,
  so two scripts that use different aliases for one database don't connect.
- The real location connects scripts, but shows the server.
- With `SET NO_SAVE_CONNECTION = ON`, an OpenLineage export keeps only the type and database. Two servers that both have
  a `Sales` database then look like one.

## Goals

- A connection can have a name that means the same in every script.
- Every place that shows lineage uses the same rule.
- Scripts without a name work as before.

**Not goals:** a description for a connection, a central list of names, rules about who may see which name, and real
locations for more connectors. They stay in #266.

**It has failed if** a hidden server, account or project appears in shared lineage, if the path of a named file
connection does, or if a script gives two databases the same name without a warning.

## Approaches

| Approach | Trade-off |
| :--- | :--- |
| **A. A name on the connection (chosen)** | Works in any script. An administrator sets it once on a shared connection. Without shared connections, each script must use the same name |
| B. A central list in the settings | No script changes. Every machine needs the same list, and the list contains the real servers |

The Product Owner chose A on 26 December 2026, and decided that the name replaces the server **and** the database.

## How it works

```sql
CREATE CONNECTION dw AS MSSQL(SERVER='prod-sql01', DATABASE='Sales', LINEAGE_NAME='Sales Warehouse');
```

The first rule that fits decides what is shown for `dw.dbo.Orders`:

| | Situation | Shown |
| :-- | :--- | :--- |
| 1 | The connection has a lineage name | `Sales Warehouse.dbo.Orders` |
| 2 | No name, and servers may be shown | `prod-sql01:Sales.dbo.Orders` |
| 3 | No name, and servers are hidden or not known | `dw.dbo.Orders` |

- **Another database:** if a script reads `dw.Archive.dbo.Orders`, the name alone would be wrong. Lineage shows
  `Sales Warehouse.Archive.dbo.Orders`.
- **Files:** the name replaces the path. `pats.FILE` becomes `Patient Feed`. Without a name, the path is shown as today,
  also when servers are hidden.
- **BigQuery projects** in a table name are left out when servers are hidden, now in every place and not only in exports.

### Where the rule applies

| Place | Change |
| :--- | :--- |
| `eng.lineage` | `target_physical` and `source_physical` follow the rule. `target_table` and `source_tables` stay as the script wrote them, so queries keep working |
| Markdown and Mermaid reports | Follow the rule |
| OpenLineage export | See below |
| History and Portal | A table on a named connection is stored as `Sales Warehouse.dbo.Orders` instead of `dw.dbo.Orders` |

### OpenLineage

| Situation | Namespace | Name |
| :--- | :--- | :--- |
| With a name | `etl-sql://connection/Sales%20Warehouse` | `dbo.Orders` |
| Servers hidden, no name | `etl-sql://alias/dw` | `dbo.Orders` |
| Otherwise | As today, for example `mssql://prod-sql01:1433/Sales` | `dbo.Orders` |

The database type is not in the namespace, so the history goes on when a database moves to another system.

An import finds the connection with the same lineage name. An alias from another script is not matched to a connection,
because it can mean something else here. Files that were exported before still import as they do now.

### Rules for the name

- 1 to 200 characters. `.`, `:`, `/`, `\` and control characters are an error, because they separate the parts of a
  table's name.
- Upper and lower case are the same, and spaces at the ends are removed.
- If two connections in a script have the same name but a different server or database, there is a warning. It is allowed,
  because a development and a production database can share a name. The same warning comes if servers are hidden and an
  alias without a name stands for two databases.
- On a shared connection, a name that the administrator set can't be changed in a script. If there is none, a script can
  add one. The existing rule for shared options already does this.
- The name is meant to be seen. `SET NO_SAVE_CONNECTION = ON` neither hides it nor replaces it with a placeholder when
  the script is saved, and `SET CONNECTION_ENCRYPTION = ON` leaves it as plain text.
- An encrypted or protected value is an error, because it would have to be opened to be shown.
- A name that contains the server name or looks like a connection string gives a warning, in the editor and in the run.
  It is not an error, because a server can be called `sales`. A server from a protected value or a shared connection is
  not compared: the warning would confirm a guess.

## What changes for users

- **Adding a name starts a new history.** Rows that were stored earlier keep the alias and are not renamed.
- **Hidden servers without a name:** an export no longer has the database name, so scripts connect only if the
  connections have a name. The form with only the type and database was never released.
- **Publishing:** lineage that is stored when a script is published uses a name written in the script. A name that comes
  from a shared connection or a variable is known only when the script runs. Until then, the alias is shown.

## Left to the builder

- The engine removes `LINEAGE_NAME` before the connector gets its options, so no connector changes.
- One function decides the place of a connection. Trackers, exports and history all use it.
- `CREATE OR ALTER CONNECTION` and `--resume` keep the name.
- The option is known to the linter, the editor's suggestions and the help.

## Tests

- Each row of the tables above, for SQL Server, Snowflake, BigQuery and a file, with servers shown and hidden.
- Two scripts with different aliases and one name connect through an export and an import, and through the history.
- No server, account, project or path of a named connection appears in any of the places above.
- The name survives saving a script, `CREATE OR ALTER`, `--resume` and a worker process.
- The rules for the name, including the shared connection and the warning.

## Release

v0.24.0. The change to exports with hidden servers is in the same release, so that the form never changes twice.
