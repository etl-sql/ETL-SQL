using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using Oracle.ManagedDataAccess.Client;

namespace ETL_SQL.Connectors.Oracle;

// COMPAT_BREAK: 0.25 - these statements emptied the table and wrote every row back
/// <summary>#635: UPDATE, DELETE and MERGE change only the matching rows, found again by the primary key.</summary>
public partial class OracleDataSource
{
    /// <summary>With NOVALIDATE, rows from before the constraint may share a key.</summary>
    internal const string PrimaryKeySql = """
        SELECT cc.column_name FROM all_constraints c
        JOIN all_cons_columns cc ON cc.owner = c.owner AND cc.constraint_name = c.constraint_name AND cc.table_name = c.table_name
        WHERE c.constraint_type = 'P' AND c.status = 'ENABLED' AND c.validated = 'VALIDATED'
          AND c.owner = {0} AND c.table_name = {1}
        ORDER BY cc.position
        """;

    private async Task<KeyedTable> DescribeKeyAsync(OracleConnection connection, CancellationToken cancellationToken)
    {
        var parts = QuoteIdentifier(_tableName!).Split('.').Select(part => part[1..^1].Replace("\"\"", "\"")).ToArray();
        IReadOnlyList<string> key = [];
        if (parts.Length <= 2)
        {
            using var command = CreateCommand(string.Format(PrimaryKeySql, parts.Length == 2 ? ":owner" : "SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA')", ":name"), connection);
            if (parts.Length == 2) command.Parameters.Add(new OracleParameter("owner", parts[0]));
            command.Parameters.Add(new OracleParameter("name", parts[^1]));
            key = await KeyedTable.NamesAsync(command, cancellationToken);
        }
        using var select = CreateCommand($"SELECT * FROM {QuoteIdentifier(_tableName!)} WHERE 1 = 0", connection);
        // A TIMESTAMP can have more digits than a DateTime.
        return await KeyedTable.DescribeAsync(select, key, cancellationToken,
            (reader, i) => reader.GetFieldType(i) != typeof(DateTime) || reader.GetDataTypeName(i).Equals("DATE", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<KeyedTable> DescribeKeyAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_tableName)) throw new ExecutionException("No table specified for Oracle data source write.");
        try
        {
            using var connection = await OpenConnectionAsync(cancellationToken);
            return await DescribeKeyAsync(connection, cancellationToken);
        }
        catch (Exception ex) when (ShouldWrapProviderException(ex))
        {
            throw ConnectorExceptionWrapper.WrapOrCancel("Oracle", ex, cancellationToken);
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

    public Task<WriteResult> ApplyAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken)
    {
        if (_context?.IsWhatIf == true) return Task.FromResult(WriteResult.NotStated);
        var token = EffectiveCancellationToken(cancellationToken);
        return AllOrNothingAsync(connection => ChangeRowsAsync(connection, changes, token), rowChanges: true, token);
    }

    private async Task<WriteResult> ChangeRowsAsync(OracleConnection connection, IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken)
    {
        // The reader has the stored spelling, so a name is quoted as it is.
        static string Exact(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

        var name = QuoteIdentifier(_tableName!);
        var table = await DescribeKeyAsync(connection, cancellationToken);
        var types = (await ColumnTypesAsync(connection, name, string.Join(", ", table.Columns.Select(Exact)), cancellationToken))
            .Zip(table.Columns).ToDictionary(pair => pair.Second, pair => pair.First, StringComparer.Ordinal);

        async IAsyncEnumerable<DataTable> WithExactNames(IAsyncEnumerable<DataTable> batches)
        {
            await foreach (var batch in batches.WithCancellation(cancellationToken))
            {
                var exact = new DataTable();
                exact.SetColumns(batch.ColumnNames.Select(Exact));
                foreach (var row in batch.Rows) await exact.AddRowAsync(new Row(exact.Schema, [.. batch.ColumnNames.Select(column => row[column])]));
                yield return exact;
            }
        }

        OracleDataReader? current = null;
        Func<int, object?>? valueOf = null;
        return await new RowChangeSql(ConnectorType, _tableName!, table)
        {
            Table = name,
            Quote = Exact,
            Marker = place => $":p{place}",
            Command = sql => CreateCommand(sql, connection),
            Parameter = (column, value) => new OracleParameter { OracleDbType = types[column], Value = ToColumnValue(value, types[column]) },
            Read = (reader, i) =>
            {
                if (!ReferenceEquals(current, reader)) valueOf = ValuesOf(current = (OracleDataReader)reader);
                return valueOf!(i);
            },
            Insert = rows => InsertRowsAsync(connection, name, WithExactNames(rows), cancellationToken),
            RunForRows = async (sql, columns, rows, token) =>
            {
                using var command = CreateCommand(sql, connection);
                command.ArrayBindCount = rows.Count;
                for (var i = 0; i < columns.Count; i++)
                {
                    var type = types[columns[i]];
                    command.Parameters.Add(new OracleParameter($"p{i}", type) { Value = rows.Select(row => ToColumnValue(row[i], type)).ToArray() });
                }
                return await command.ExecuteNonQueryAsync(token);
            }
        }.ApplyAsync(changes, cancellationToken);
    }
}
