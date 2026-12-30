using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using Oracle.ManagedDataAccess.Client;
using DataTable = ETL_SQL.Data.DataTable;

namespace ETL_SQL.Connectors.Oracle;

public partial class OracleDataSource
{
    /// <summary>ORA-02091: the server refused the commit and rolled the transaction back.</summary>
    private const int TransactionRolledBack = 2091;

    /// <summary>
    /// #260: empties the table and writes the new rows in one transaction. TRUNCATE and OracleBulkCopy both commit by
    /// themselves, so this uses DELETE and array-bound inserts. The table lock keeps out rows that another session
    /// would otherwise add between the two; readers go on seeing the previous rows.
    /// </summary>
    private Task<WriteResult> ReplaceRowsAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck? check, CancellationToken cancellationToken) =>
        AllOrNothingAsync(async connection =>
        {
            var table = QuoteIdentifier(_tableName!);
            await RunAsync(connection, $"LOCK TABLE {table} IN EXCLUSIVE MODE", cancellationToken);
            if (check != null) await check(ReadRowsAsync(connection, 10000, cancellationToken), cancellationToken);
            await RunAsync(connection, $"DELETE FROM {table}", cancellationToken);
            return await InsertRowsAsync(connection, table, batches, cancellationToken);
        }, rowChanges: false, cancellationToken);

    private async Task<WriteResult> AllOrNothingAsync(Func<OracleConnection, Task<WriteResult>> write, bool rowChanges, CancellationToken cancellationToken)
    {
        using var connection = await OpenConnectionAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        WriteResult result;
        try
        {
            result = await write(connection);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            Undo(transaction);
            if (!ShouldWrapProviderException(ex)) throw;
            throw ConnectorExceptionWrapper.WrapOrCancel("Oracle", ex, cancellationToken);
        }

        try
        {
            transaction.Commit();
            return result;
        }
        catch (Exception ex) when (ShouldWrapProviderException(ex) || ex is System.IO.IOException)
        {
            if (ex is OracleException { Number: TransactionRolledBack }) throw ConnectorExceptionWrapper.Wrap("Oracle", ex);
            if (rowChanges) throw RowChangeSql.UnknownOutcome("Oracle");
            // No transient kind: a retry could replace the table a second time.
            throw new ExecutionException(
                "Oracle connector error: the connection was lost while the table replacement was being committed, so its outcome is unknown. "
                + "The table holds either the previous rows or the whole new result. Check it before you run the statement again.");
        }
    }

    public Task<WriteResult> ReplaceAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck check, CancellationToken cancellationToken)
    {
        if (_context?.IsWhatIf == true) return Task.FromResult(WriteResult.NotStated);
        if (string.IsNullOrEmpty(_tableName)) throw new ExecutionException("No table specified for Oracle data source write.");
        return ReplaceRowsAsync(batches, check, EffectiveCancellationToken(cancellationToken));
    }

    /// <summary>A failed undo means the connection is gone, and the server undoes the work itself. The first failure stays the reported one.</summary>
    private void Undo(OracleTransaction transaction)
    {
        try
        {
            transaction.Rollback();
        }
        catch (Exception ex) when (ShouldWrapProviderException(ex))
        {
            _logger.Warning("Oracle could not undo a failed write; the server discards it when the connection closes: {Message}", ErrorText.WithoutValues(ex.Message));
        }
    }

    private async Task RunAsync(OracleConnection connection, string sql, CancellationToken cancellationToken)
    {
        using var command = CreateCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Writes with array-bound inserts. OracleBulkCopy cut text that was too long for its column without an error.
    /// </summary>
    private async Task<WriteResult> InsertRowsAsync(OracleConnection connection, string table, IAsyncEnumerable<DataTable> batches, CancellationToken cancellationToken)
    {
        string? names = null;
        OracleDbType[] types = [];
        long sent = 0, confirmed = 0;
        await foreach (var batch in batches.WithCancellation(cancellationToken))
        {
            if (batch.Rows.Count == 0) continue;
            var columns = batch.ColumnNames;
            var batchNames = string.Join(", ", columns.Select(QuoteColumn));
            if (batchNames != names)
            {
                types = await ColumnTypesAsync(connection, table, batchNames, cancellationToken);
                names = batchNames;
            }

            using var insert = CreateCommand(
                $"INSERT INTO {table} ({names}) VALUES ({string.Join(", ", columns.Select((_, i) => $":p{i}"))})", connection);
            insert.ArrayBindCount = batch.Rows.Count;
            for (var i = 0; i < columns.Count; i++)
            {
                var (column, type) = (columns[i], types[i]);
                insert.Parameters.Add(new OracleParameter($"p{i}", type)
                {
                    Value = batch.Rows.Select(row => row.Columns.TryGetValue(column, out var value) ? ToColumnValue(value, type) : DBNull.Value).ToArray()
                });
            }
            confirmed += await insert.ExecuteNonQueryAsync(cancellationToken);
            sent += batch.Rows.Count;
        }
        var result = new WriteResult(confirmed);
        result.RequireAll(ConnectorType, sent);
        return result;
    }

    /// <summary>A column name is one identifier, even when it contains a dot.</summary>
    private static string QuoteColumn(string name) =>
        name.Length >= 2 && name[0] == '"' && name[^1] == '"'
            ? $"\"{name[1..^1].Replace("\"\"", "\"").Replace("\"", "\"\"")}\""
            : $"\"{name.ToUpperInvariant().Replace("\"", "\"\"")}\"";

    private async Task<OracleDbType[]> ColumnTypesAsync(OracleConnection connection, string table, string names, CancellationToken cancellationToken)
    {
        using var command = CreateCommand($"SELECT {names} FROM {table} WHERE 1 = 0", connection);
        using var reader = await command.ExecuteReaderAsync(CommandBehavior.SchemaOnly, cancellationToken);
        var schema = await reader.GetSchemaTableAsync(cancellationToken)
            ?? throw new InvalidOperationException("Oracle did not describe the destination table.");
        return schema.Rows.Cast<DataRow>().Select(row => (OracleDbType)Convert.ToInt32(row["ProviderType"], CultureInfo.InvariantCulture)).ToArray();
    }

    /// <summary>
    /// Converts to the destination column's type here, because a string that Oracle converts depends on the session's
    /// language settings.
    /// </summary>
    internal static object ToColumnValue(object? value, OracleDbType type)
    {
        if (value is null or DBNull or "") return DBNull.Value; // Oracle stores an empty string as NULL
        try
        {
            switch (type)
            {
                case OracleDbType.Byte or OracleDbType.Int16 or OracleDbType.Int32 or OracleDbType.Int64 or OracleDbType.Decimal:
                    return value is string number
                        ? decimal.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture)
                        : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                case OracleDbType.Single or OracleDbType.BinaryFloat:
                    return Convert.ToSingle(value, CultureInfo.InvariantCulture);
                case OracleDbType.Double or OracleDbType.BinaryDouble:
                    return Convert.ToDouble(value, CultureInfo.InvariantCulture);
                case OracleDbType.Date or OracleDbType.TimeStamp:
                    return value switch
                    {
                        DateOnly date => date.ToDateTime(TimeOnly.MinValue),
                        DateTimeOffset offset => offset.DateTime,
                        string text => DateTime.Parse(text, CultureInfo.InvariantCulture),
                        _ => value
                    };
                case OracleDbType.TimeStampTZ or OracleDbType.TimeStampLTZ:
                    var moment = value switch
                    {
                        DateOnly date => new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        DateTime dateTime => new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Unspecified), TimeSpan.Zero),
                        string text => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
                        DateTimeOffset offset => offset,
                        _ => throw new InvalidCastException()
                    };
                    return type == OracleDbType.TimeStampTZ
                        ? new global::Oracle.ManagedDataAccess.Types.OracleTimeStampTZ(moment.DateTime, FormatOffset(moment.Offset))
                        : new global::Oracle.ManagedDataAccess.Types.OracleTimeStampLTZ(moment.LocalDateTime);
                case OracleDbType.Varchar2 or OracleDbType.NVarchar2 or OracleDbType.Char or OracleDbType.NChar
                    or OracleDbType.Clob or OracleDbType.NClob or OracleDbType.Long:
                    return value switch
                    {
                        string text => text,
                        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!
                    };
                default:
                    return value;
            }
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException)
        {
            // The value itself may be sensitive, so the message names only the types.
            throw new ExecutionException($"Oracle connector error: a {value.GetType().Name} value cannot be written to a {type} column.");
        }
    }

    private static string FormatOffset(TimeSpan offset) =>
        (offset < TimeSpan.Zero ? "-" : "+") + offset.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
}
