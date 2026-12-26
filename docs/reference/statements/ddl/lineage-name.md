# LINEAGE_NAME

Gives a connection a name that lineage shows instead of its server and database. Use the same name in every script that
reads the same database, and their lineage connects, also if the scripts use different aliases.

## Syntax

```text
CREATE [OR ALTER] CONNECTION <alias> AS <type>(..., LINEAGE_NAME = '<name>');
ALTER CONNECTION <alias> WITH (LINEAGE_NAME = '<name>');
```

It works on every connection type.

## What lineage shows

The first rule that fits decides what is shown for `dw.dbo.Orders`:

| Situation | Shown |
| :--- | :--- |
| The connection has a lineage name | `Sales Warehouse.dbo.Orders` |
| No name, and servers may be shown | `prod-sql01:Sales.dbo.Orders` |
| No name, and [`SET NO_SAVE_CONNECTION = ON`](../../set-commands/set-no-save-connection.md) hides servers | `dw.dbo.Orders` |

- If a script reads another database through the connection, such as `dw.Archive.dbo.Orders`, lineage shows
  `Sales Warehouse.Archive.dbo.Orders`.
- For a file, the name replaces the path. Without a name, the path is shown, also when servers are hidden.
- The rule applies to Markdown and Mermaid reports, `target_physical` and `source_physical` in
  [`eng.lineage`](../../eng/lineage.md), and OpenLineage exports. `target_table` and `source_tables` in `eng.lineage`
  keep the name that the script uses.
- [`eng.lineage_history`](../../eng/lineage-history.md) and the Portal store `Sales Warehouse.dbo.Orders` instead of
  `dw.dbo.Orders`.

## Example

```sql
CREATE CONNECTION dw AS MSSQL(SERVER='prod-sql01', DATABASE='Sales', LINEAGE_NAME='Sales Warehouse');
CREATE CONNECTION feed AS FLATFILE(PATH='C:\feeds\orders.csv', LINEAGE_NAME='Order Feed');

INSERT INTO dw.dbo.Orders (OrderId, Amount)
SELECT OrderId, Amount FROM feed.FILE;

EXPORT LINEAGE FOR dw.dbo.Orders AS MARKDOWN TO 'exports/orders.md';
```

## Notes

- A name has 1 to 200 characters, without `.`, `:`, `/`, `\` or control characters. Upper and lower case are the same in
  ETL-SQL. Other lineage tools can tell them apart, so write the name the same way everywhere.
- The name is meant to be seen. `SET NO_SAVE_CONNECTION = ON` doesn't hide it, and a saved script keeps it as
  plain text, also with [`SET CONNECTION_ENCRYPTION = ON`](../../set-commands/set-connection-encryption.md). An
  encrypted value or a protected variable is an error.
- Use a general name that tells your users where the data comes from, such as `Sales Warehouse`. There is a warning, in
  the editor and in the run, if the name contains the server name or looks like a connection string. The warning doesn't
  compare a server that comes from a protected value or a shared connection, because that would confirm it.
- Two databases can share a name, for example development and production. If one script uses a name for two databases,
  there is a warning, because lineage shows them as one.
- `CREATE OR ALTER CONNECTION` without the option keeps the name.
- On a [shared connection](../../../administration/platform/governance.md#shared-connections-connection-catalog), an administrator can set the name, and
  scripts can't change it. If the shared connection has no name, a script can add one. For a connection through a
  Gateway, only the administrator can set it.
- **Adding a name starts a new history.** Rows that were stored before keep the alias.
- When a script is published, its lineage uses a name that is written in the script. A name from a shared connection or
  a variable is known only when the script runs.

## References

- [Statement Reference](../README.md)
- [CREATE](create.md)
- [ALTER](alter.md)
- [LINEAGE](../session-control/lineage.md)
- [EXPORT LINEAGE](../session-control/export-lineage.md)
