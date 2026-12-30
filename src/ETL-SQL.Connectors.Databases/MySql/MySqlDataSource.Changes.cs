using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using MySqlConnector;

namespace ETL_SQL.Connectors.MySql;

// COMPAT_BREAK: 0.25 - these statements emptied the table and wrote every row back
/// <summary>#635: UPDATE, DELETE and MERGE change only the matching rows, found again by the primary key.</summary>
public partial class MySqlDataSource
{
    private async Task<KeyedTable> DescribeKeyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var table = WriteTable();
            var (connection, shared) = await GetConnectionAsync(cancellationToken);
            await using var owned = shared ? null : connection;

            var key = new SortedDictionary<long, string>();
            await using (var command = WriteCommand(connection, $"SHOW KEYS FROM {table} WHERE Key_name = 'PRIMARY'"))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                    key.Add(Convert.ToInt64(reader["Seq_in_index"], System.Globalization.CultureInfo.InvariantCulture), (string)reader["Column_name"]);
            }

            // The driver reads CHAR(36) as a Guid and forgets which letters were large. Only some collations find the row then.
            var exact = new HashSet<string>(StringComparer.Ordinal);
            await using (var command = WriteCommand(connection, $"SHOW FULL COLUMNS FROM {table}"))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                    if (reader["Collation"] is string collation && !collation.Contains("_ci", StringComparison.OrdinalIgnoreCase)) exact.Add((string)reader["Field"]);
            }

            await using var select = WriteCommand(connection, $"SELECT * FROM {table} LIMIT 0");
            return await KeyedTable.DescribeAsync(select, [.. key.Values], cancellationToken,
                (reader, i) => reader.GetFieldType(i) != typeof(Guid) || !exact.Contains(reader.GetName(i)));
        }
        catch (Exception ex) when (ShouldWrapProviderException(ex))
        {
            NoteTransactionEnd(ex);
            throw ConnectorExceptionWrapper.WrapOrCancel("MySql", ex, cancellationToken);
        }
    }

    public async Task<bool> CanChangeByRowAsync(CancellationToken cancellationToken)
    {
        var token = EffectiveCancellationToken(cancellationToken);
        // Without transactions, the rewrite is refused with the reason.
        return await SupportsTransactionsAsync(token) && (await DescribeKeyAsync(token)).Key.Count > 0;
    }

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
        if (_context?.IsWhatIf == true) return WriteResult.NotStated;
        var token = EffectiveCancellationToken(cancellationToken);
        return await AllOrNothingAsync(source => source.ChangeRowsAsync(changes, token), rowChanges: true, token);
    }

    private async Task<WriteResult> ChangeRowsAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken)
    {
        var table = await DescribeKeyAsync(cancellationToken);
        var (connection, _) = await GetConnectionAsync(cancellationToken);
        try
        {
            return await new RowChangeSql(ConnectorType, _tableName!, table)
            {
                Table = WriteTable(),
                Quote = name => $"`{name.Replace("`", "``")}`",
                Command = sql => WriteCommand(connection, sql),
                Parameter = (_, value) => new MySqlParameter { Value = BindValue(value) },
                Prepare = (command, token) => PrepareAsync((MySqlCommand)command, token),
                Read = (reader, i) => reader.IsDBNull(i) ? null : reader.GetValue(i),
                Insert = rows => WriteRowsAsync(rows, null, atomic: true, cancellationToken),
                CountsEveryUpdatedRow = !new MySqlConnectionStringBuilder(_connectionString).UseAffectedRows,
                CountsEachStatement = false
            }.ApplyAsync(changes, cancellationToken);
        }
        catch (Exception ex) when (ShouldWrapProviderException(ex) || ex is NotSupportedException or FormatException or OverflowException or InvalidCastException)
        {
            NoteTransactionEnd(ex);
            cancellationToken.ThrowIfCancellationRequested();
            var reason = ex is MySqlException { Number: > 0 } server ? $"MySQL error {server.Number}: {ErrorText.WithoutValues(server.Message)}" : ex.GetType().Name;
            throw new ExecutionException($"MySQL write [MYSQL_CHANGE_FAILED]: the rows could not be changed, so all of them stay as they were. {reason}");
        }
    }
}
