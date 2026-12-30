using System;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace ETL_SQL.Connectors.Postgres
{
    /// <summary>
    /// #633: how many rows a COPY added. The driver drops the server's own count. A COPY saves every row or none, unless a
    /// trigger leaves rows out or puts them elsewhere, so only then is the server asked.
    /// </summary>
    public partial class PostgresDataSource
    {
        private enum RowCounting { EveryRowOrNone, AskServer, NotKnown }

        /// <summary>The table and everything below it: partitions, and the child tables that an older kind of partitioning fills by trigger.</summary>
        private const string TableAndChildren =
            "WITH RECURSIVE tables(id) AS (SELECT to_regclass(@name)::oid UNION SELECT i.inhrelid FROM pg_inherits i JOIN tables t ON i.inhparent = t.id) ";

        private async Task<RowCounting> HowToCountAsync(NpgsqlConnection conn, CancellationToken cancellationToken)
        {
            // tgtype: 1 = for each row, 2 = before, 4 = insert.
            await using var command = CreateCommand(TableAndChildren
                + "SELECT (SELECT relkind = 'v' FROM pg_class WHERE oid = to_regclass(@name)), "
                + "EXISTS (SELECT 1 FROM pg_trigger g JOIN tables t ON g.tgrelid = t.id WHERE NOT g.tgisinternal AND g.tgtype & 7 = 7), "
                + "current_setting('track_counts') = 'on'", conn);
            command.Transaction = _activeTransaction;
            command.Parameters.AddWithValue("name", QuoteIdentifier(_tableName!));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (!reader.IsDBNull(0) && reader.GetBoolean(0)) return RowCounting.NotKnown; // the rows of a view land in other tables
            if (!reader.GetBoolean(1)) return RowCounting.EveryRowOrNone;
            return reader.GetBoolean(2) ? RowCounting.AskServer : RowCounting.NotKnown;
        }

        /// <summary>The rows that the open transaction has added so far.</summary>
        private async Task<long> InsertedRowsAsync(NpgsqlConnection conn, NpgsqlTransaction? own, CancellationToken cancellationToken)
        {
            await using var command = CreateCommand(
                TableAndChildren + "SELECT COALESCE(SUM(pg_stat_get_xact_tuples_inserted(id)), 0)::bigint FROM tables", conn);
            command.Transaction = own ?? _activeTransaction;
            command.Parameters.AddWithValue("name", QuoteIdentifier(_tableName!));
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
        }
    }
}
