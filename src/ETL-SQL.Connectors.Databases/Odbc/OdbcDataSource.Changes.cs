using System;
using System.Collections.Generic;
using System.Data.Odbc;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Connectors.Oracle;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Odbc;

// COMPAT_BREAK: 0.25 - these statements emptied the table and wrote every row back
/// <summary>#635: UPDATE, DELETE and MERGE change only the matching rows, found again by the primary key.</summary>
public partial class OdbcDataSource
{
    /// <summary>ODBC does not say which index is the primary key, so each database that allows changes is asked in its own way.</summary>
    private async Task<IReadOnlyList<string>> PrimaryKeyAsync(OdbcConnection conn, OdbcTransaction? transaction, string product, CancellationToken cancellationToken)
    {
        var table = OdbcSyntax.QuoteIdentifier(_tableName!);
        var name = table[1..^1].Replace(table[0] == '[' ? "]]" : "\"\"", table[0] == '[' ? "]" : "\"");
        var (sql, value) = product switch
        {
            "MICROSOFT SQL SERVER" => ("""
                SELECT c.name FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE i.is_primary_key = 1 AND i.object_id = OBJECT_ID(?) ORDER BY ic.key_ordinal
                """, $"[{name.Replace("]", "]]")}]"),
            "POSTGRESQL" => ("""
                SELECT a.attname FROM pg_index i JOIN pg_class c ON c.oid = i.indrelid
                CROSS JOIN LATERAL unnest(CAST(i.indkey AS int2[])) WITH ORDINALITY AS k(attnum, place)
                JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum = k.attnum
                WHERE c.relname = ? AND pg_table_is_visible(c.oid) AND i.indisprimary
                  AND (c.relkind = 'p' OR NOT EXISTS (SELECT 1 FROM pg_inherits h WHERE h.inhparent = c.oid)) ORDER BY k.place
                """, name),
            "ORACLE" => (string.Format(OracleDataSource.PrimaryKeySql, "SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA')", "?"), name),
            "MYSQL" or "MARIADB" => ($"SHOW KEYS FROM {table} WHERE Key_name = 'PRIMARY'", null),
            _ => ((string?)null, (string?)null)
        };
        if (sql == null) return [];

        using var command = CreateCommand(sql, conn);
        command.Transaction ??= transaction;
        if (value != null)
        {
            command.Parameters.Add(new OdbcParameter("name", value));
            return await KeyedTable.NamesAsync(command, cancellationToken);
        }
        var key = new SortedDictionary<long, string>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            key.Add(Convert.ToInt64(reader["Seq_in_index"], System.Globalization.CultureInfo.InvariantCulture), $"{reader["Column_name"]}");
        return [.. key.Values];
    }

    private async Task<KeyedTable> DescribeKeyAsync(OdbcConnection conn, OdbcTransaction? transaction, CancellationToken cancellationToken)
    {
        var product = ProductName(conn).ToUpperInvariant();
        var key = await PrimaryKeyAsync(conn, transaction, product, cancellationToken);
        using var select = CreateCommand($"SELECT * FROM {OdbcSyntax.QuoteIdentifier(_tableName!)} WHERE 1 = 0", conn);
        select.Transaction ??= transaction;
        return await KeyedTable.DescribeAsync(select, key, cancellationToken, (reader, i) =>
        {
            // The driver guesses a parameter's type from its value, so a date could lose digits.
            var type = reader.GetFieldType(i);
            if (type == typeof(DateTime) || type == typeof(DateOnly) || type == typeof(DateTimeOffset) || type == typeof(byte[])) return false;
            // PostgreSQL does not compare text with a UUID or an enum, which the driver also reads as text.
            return product != "POSTGRESQL" || type != typeof(string) || reader.GetDataTypeName(i) is "varchar" or "text";
        });
    }

    private async Task<KeyedTable> DescribeKeyAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_tableName)) throw new ExecutionException("No table specified for ODBC data source write.");
        var (conn, isShared) = await GetConnectionAsync(cancellationToken);
        try
        {
            return await DescribeKeyAsync(conn, null, cancellationToken);
        }
        catch (Exception ex) when (ShouldWrapProviderException(ex))
        {
            if (isShared) _transactionState.MustRollBack = true; // the server may have ended it
            throw ConnectorExceptionWrapper.WrapOrCancel("ODBC", ex, cancellationToken);
        }
        finally
        {
            if (!isShared) conn.Dispose();
        }
    }

    public async Task<bool> CanChangeByRowAsync(CancellationToken cancellationToken) =>
        (await DescribeKeyAsync(EffectiveCancellationToken(cancellationToken))).Key.Count > 0;

    public async Task<IReadOnlyList<string>> GetColumnsForChangeAsync(CancellationToken cancellationToken) =>
        (await DescribeKeyAsync(EffectiveCancellationToken(cancellationToken))).Columns;

    public async IAsyncEnumerable<KeyedBatch> ReadForChangeAsync(
        IReadOnlyList<string> columns, int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var table = await DescribeKeyAsync(EffectiveCancellationToken(cancellationToken));
        await foreach (var batch in table.WithKeysAsync(ReadBatches(batchSize, cancellationToken), _tableName!, columns, cancellationToken)) yield return batch;
    }

    public async Task<WriteResult> ApplyAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken)
    {
        if (_context != null && _context.IsWhatIf) return WriteResult.NotStated;
        var token = EffectiveCancellationToken(cancellationToken);
        var (conn, isShared) = await GetConnectionAsync(token);
        OdbcTransaction? own = null;
        RowChangeSql? sql = null;
        var committing = false;
        try
        {
            if (await WhyNotUndoableAsync(conn, token) is { } refusal) throw new ExecutionException(refusal.ErrorFor("ODBC"));
            if (_transactionState.Transaction == null) own = conn.BeginTransaction();
            var table = await DescribeKeyAsync(conn, own, token);
            var kinds = await ReadWriteColumnsAsync(conn, own, token);
            var product = ProductName(conn).ToUpperInvariant();
            sql = new RowChangeSql(ConnectorType, _tableName!, table)
            {
                Table = OdbcSyntax.QuoteIdentifier(_tableName!),
                Quote = name => $"\"{name.Replace("\"", "\"\"")}\"",
                Marker = _ => "?",
                Command = text =>
                {
                    var command = CreateCommand(text, conn);
                    command.Transaction ??= own;
                    return command;
                },
                Parameter = (name, value) => ParameterFor(value, name, kinds),
                Read = ReadValue,
                Insert = rows => InsertRowsAsync(rows, conn, own, token),
                LockHint = product == "MICROSOFT SQL SERVER" ? " WITH (UPDLOCK, ROWLOCK)" : "",
                LockSuffix = product == "MICROSOFT SQL SERVER" ? "" : " FOR UPDATE",
                // Its driver leaves out a row that already had the new values, unless an option says otherwise.
                CountsEveryUpdatedRow = product is not ("MYSQL" or "MARIADB")
            };
            var result = await sql.ApplyAsync(changes, token);
            token.ThrowIfCancellationRequested();
            committing = true;
            own?.Commit();
            return result;
        }
        catch (Exception ex) when (committing && ShouldWrapProviderException(ex) && !IsServerRefusal(ex))
        {
            throw RowChangeSql.UnknownOutcome("ODBC");
        }
        catch (Exception ex)
        {
            if (own != null) Undo(own);
            // Until the first change, only a refusal by ETL-SQL itself leaves the script's transaction intact.
            else if (sql?.Started == true || ex is not ExecutionException) _transactionState.MustRollBack = true;
            if (!ShouldWrapProviderException(ex)) throw;
            throw ConnectorExceptionWrapper.WrapOrCancel("ODBC", ex, token);
        }
        finally
        {
            own?.Dispose();
            if (!isShared) conn.Dispose();
        }
    }
}
