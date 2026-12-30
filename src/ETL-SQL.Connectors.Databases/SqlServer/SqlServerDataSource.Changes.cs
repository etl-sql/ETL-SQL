using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using Microsoft.Data.SqlClient;

namespace ETL_SQL.Connectors.SqlServer;

// COMPAT_BREAK: 0.25 - these statements truncated the table and wrote every row back
/// <summary>#635: UPDATE, DELETE and MERGE change only the matching rows, found again by the primary key.</summary>
public partial class SqlServerDataSource
{
    /// <summary>The row changed after a transaction with SNAPSHOT isolation began.</summary>
    private const int SnapshotConflict = 3960;

    private async Task<(KeyedTable Table, Dictionary<string, DestinationColumn> Columns)> DescribeKeyAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_tableName)) throw new ExecutionException("No table specified for SQL Server data source write.");
        try
        {
            var (conn, isShared) = await GetConnectionAsync(cancellationToken);
            await using var owned = isShared ? null : conn;
            var columns = await ReadDestinationColumnsAsync(conn, cancellationToken);
            var key = columns.Values.Where(column => column.KeyPlace > 0).OrderBy(column => column.KeyPlace).Select(column => column.Name).ToList();
            await using var select = CreateCommand($"SELECT * FROM {QuoteIdentifier(_tableName)} WHERE 1 = 0", conn);
            select.Transaction = _activeTransaction;
            return (await KeyedTable.DescribeAsync(select, key, cancellationToken), columns);
        }
        catch (Exception ex) when (ShouldWrapProviderException(ex))
        {
            throw ConnectorExceptionWrapper.WrapOrCancel("SQL Server", ex, cancellationToken);
        }
    }

    public async Task<bool> CanChangeByRowAsync(CancellationToken cancellationToken) =>
        (await DescribeKeyAsync(EffectiveCancellationToken(cancellationToken))).Table.Key.Count > 0;

    public async Task<IReadOnlyList<string>> GetColumnsForChangeAsync(CancellationToken cancellationToken) =>
        (await DescribeKeyAsync(EffectiveCancellationToken(cancellationToken))).Table.Columns;

    public async IAsyncEnumerable<KeyedBatch> ReadForChangeAsync(
        IReadOnlyList<string> columns, int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (table, _) = await DescribeKeyAsync(EffectiveCancellationToken(cancellationToken));
        await foreach (var batch in table.WithKeysAsync(ReadBatches(batchSize, cancellationToken), _tableName!, columns, cancellationToken)) yield return batch;
    }

    public Task<WriteResult> ApplyAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken)
    {
        if (_context != null && _context.IsWhatIf) return Task.FromResult(WriteResult.NotStated);
        var token = EffectiveCancellationToken(cancellationToken);
        return AllOrNothingAsync(source => source.ChangeRowsAsync(changes, token), rowChanges: true, token);
    }

    private async Task<WriteResult> ChangeRowsAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken)
    {
        var (table, columns) = await DescribeKeyAsync(cancellationToken);
        var (conn, _) = await GetConnectionAsync(cancellationToken);
        try
        {
            return await new RowChangeSql(ConnectorType, _tableName!, table)
            {
                Table = QuoteIdentifier(_tableName!),
                Quote = QuoteColumn,
                Command = sql =>
                {
                    var command = CreateCommand(sql, conn);
                    command.Transaction = _activeTransaction;
                    return command;
                },
                Parameter = (name, value) => ParameterFor(columns.GetValueOrDefault(name), value),
                // The parameter is NVARCHAR, and comparing that with a VARCHAR column would read the whole index.
                KeyMarker = (name, marker) => columns[name] is { TypeName: "char" or "varchar", Collation: { } collation }
                    ? $"CAST({marker} COLLATE {collation} AS varchar(8000))" : marker,
                Read = (reader, i) => reader.IsDBNull(i) ? null : reader.GetValue(i),
                // A row that the statement adds must not be left out as a duplicate.
                Insert = rows => AppendRowsAsync(rows, cancellationToken, mayLeaveOutDuplicates: false),
                LockHint = " WITH (UPDLOCK, ROWLOCK)",
                LockSuffix = ""
            }.ApplyAsync(changes, cancellationToken);
        }
        catch (SqlException ex) when (ex.Number == SnapshotConflict)
        {
            throw new DestinationChangedException(_tableName!);
        }
        // The driver throws the last three for a value that does not fit the column's type. Its message names only the types.
        catch (Exception ex) when (ShouldWrapProviderException(ex) || ex is FormatException or OverflowException or InvalidCastException)
        {
            throw ConnectorExceptionWrapper.WrapOrCancel("SQL Server", ex, cancellationToken);
        }
    }

    private static string QuoteColumn(string name) => $"[{name.Replace("]", "]]")}]";

    /// <summary>The value as SqlBulkCopy would send it: the driver converts it to the column's type and refuses what does not fit.</summary>
    private static SqlParameter ParameterFor(DestinationColumn? column, object? value)
    {
        var kind = column?.Kind ?? SqlServerBulkValueStaging.DestinationKind.Text;
        if (kind != SqlServerBulkValueStaging.DestinationKind.Text)
        {
            var staged = SqlServerBulkValueStaging.Stage(value, kind);
            // The one type that a parameter, unlike SqlBulkCopy, does not read from text.
            if (kind == SqlServerBulkValueStaging.DestinationKind.UniqueIdentifier && staged is string guid) staged = Guid.Parse(guid);
            return new SqlParameter { SqlDbType = Enum.Parse<SqlDbType>(column!.TypeName == "numeric" ? "decimal" : column.TypeName!, ignoreCase: true), Value = staged };
        }
        if (SqlServerBulkValueStaging.StageAsText(value) is not { } given || given.ToString() is not { } text || given is DBNull) return new SqlParameter { SqlDbType = SqlDbType.NVarChar, Value = DBNull.Value };
        if (column?.TypeName == "xml") return new SqlParameter { SqlDbType = SqlDbType.Xml, Value = text };
        // One size for all texts, or the server would plan the statement again for each length.
        return new SqlParameter { SqlDbType = SqlDbType.NVarChar, Size = text.Length <= 4000 ? 4000 : -1, Value = text };
    }
}
