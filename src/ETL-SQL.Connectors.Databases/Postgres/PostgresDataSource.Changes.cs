using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using Npgsql;
using NpgsqlTypes;

namespace ETL_SQL.Connectors.Postgres;

// COMPAT_BREAK: 0.25 - these statements emptied the table and wrote every row back
/// <summary>#635: UPDATE, DELETE and MERGE change only the matching rows, found again by the primary key.</summary>
public partial class PostgresDataSource
{
    /// <summary>
    /// The columns of the primary key. A parent of inherited tables is left out, because its key says nothing about the
    /// rows of its children.
    /// </summary>
    private const string PrimaryKeySql = """
        SELECT a.attname::text FROM pg_catalog.pg_index i JOIN pg_catalog.pg_class c ON c.oid = i.indrelid
        CROSS JOIN LATERAL unnest(i.indkey::int2[]) WITH ORDINALITY AS k(attnum, place)
        JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum = k.attnum
        WHERE i.indrelid = to_regclass(@table) AND i.indisprimary
          AND (c.relkind = 'p' OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_inherits h WHERE h.inhparent = c.oid))
        ORDER BY k.place
        """;

    private const string KeySavepoint = "etlsql_key";

    private async Task<KeyedTable> DescribeKeyAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_tableName)) throw new ExecutionException("No table specified for Postgres data source write.");
        try
        {
            var (conn, isShared) = await GetConnectionAsync(cancellationToken);
            await using var owned = isShared ? null : conn;
            IReadOnlyList<string> key = [];
            if (_activeTransaction is { } open) await open.SaveAsync(KeySavepoint, cancellationToken);
            try
            {
                await using var command = OnConnection(PrimaryKeySql, conn);
                command.Parameters.Add(new NpgsqlParameter<string>("table", QuoteIdentifier(_tableName)));
                key = await KeyedTable.NamesAsync(command, cancellationToken);
            }
            catch (PostgresException ex) when (ex.SqlState.StartsWith("42", StringComparison.Ordinal))
            {
                // A database that only speaks PostgreSQL's protocol may not have these catalogs. Its tables are written back as a whole.
                _logger.Debug("PostgreSQL could not name the primary key of a table: {Message}", ex.MessageText);
                if (_activeTransaction is { } failed) await failed.RollbackAsync(KeySavepoint, cancellationToken);
            }
            if (_activeTransaction is { } done) await done.ReleaseAsync(KeySavepoint, cancellationToken);

            await using var select = OnConnection($"SELECT * FROM {QuoteIdentifier(_tableName)} LIMIT 0", conn);
            return await KeyedTable.DescribeAsync(select, key, cancellationToken);
        }
        catch (Exception ex) when (ShouldWrapProviderException(ex))
        {
            throw ConnectorExceptionWrapper.WrapOrCancel("PostgreSQL", ex, cancellationToken);
        }
    }

    private NpgsqlCommand OnConnection(string sql, NpgsqlConnection connection)
    {
        var command = CreateCommand(sql, connection);
        command.Transaction = _activeTransaction;
        return command;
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
        if (_context != null && _context.IsWhatIf) return Task.FromResult(WriteResult.NotStated);
        var token = EffectiveCancellationToken(cancellationToken);
        return AllOrNothingAsync(source => source.ChangeRowsAsync(changes, token), rowChanges: true, token);
    }

    private async Task<WriteResult> ChangeRowsAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken)
    {
        var table = await DescribeKeyAsync(cancellationToken);
        var (conn, _) = await GetConnectionAsync(cancellationToken);
        try
        {
            return await new RowChangeSql(ConnectorType, _tableName!, table)
            {
                Table = QuoteIdentifier(_tableName!),
                Quote = name => $"\"{name.Replace("\"", "\"\"")}\"",
                Command = sql => OnConnection(sql, conn),
                // As text, which the server reads as the column's type. COPY sends the same text for an INSERT.
                Parameter = (_, value) => new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Unknown, Value = value is null or DBNull ? DBNull.Value : FormatCopyValue(value) },
                Read = (reader, i) => reader.IsDBNull(i) ? null : MapPostgresValue(reader, i),
                Insert = rows => AppendRowsAsync(rows, cancellationToken)
            }.ApplyAsync(changes, cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.SerializationFailure)
        {
            // With REPEATABLE READ the server itself refuses a row that changed after the transaction began.
            throw new DestinationChangedException(_tableName!);
        }
        catch (PostgresException ex) when (ex.SqlState.StartsWith("22", StringComparison.Ordinal))
        {
            throw ConnectorExceptionWrapper.Wrap("PostgreSQL", new InvalidOperationException($"{ex.SqlState}: {QuotedValue().Replace(ex.MessageText, "(value not shown)")}"));
        }
        catch (Exception ex) when (ShouldWrapProviderException(ex))
        {
            throw ConnectorExceptionWrapper.WrapOrCancel("PostgreSQL", ex, cancellationToken);
        }
    }
}
