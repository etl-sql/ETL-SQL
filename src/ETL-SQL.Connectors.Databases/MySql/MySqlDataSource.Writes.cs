using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using MySqlConnector;

namespace ETL_SQL.Connectors.MySql;

public partial class MySqlDataSource
{
    public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
        WriteAsync(batches, append, cancellationToken);

    public async Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
    {
        if (_context?.IsWhatIf == true) return WriteResult.NotStated;
        var token = EffectiveCancellationToken(cancellationToken);
        token.ThrowIfCancellationRequested();
        return append ? await WriteRowsAsync(batches, null, atomic: false, token) : await ReplaceRowsAsync(batches, null, token);
    }

    public Task<WriteResult> ReplaceAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck check, CancellationToken cancellationToken)
    {
        if (_context?.IsWhatIf == true) return Task.FromResult(WriteResult.NotStated);
        var token = EffectiveCancellationToken(cancellationToken);
        token.ThrowIfCancellationRequested();
        return ReplaceRowsAsync(batches, check, token);
    }

    /// <summary>
    /// The read locks the whole table until the transaction ends: the driver starts one
    /// with REPEATABLE READ, whatever the server's default, and that also keeps new rows out.
    /// </summary>
    private Task CheckCurrentRowsAsync(CurrentRowsCheck check, CancellationToken token) =>
        check(ConnectorExceptionWrapper.WrapAsync(ReadBatchesCore(10000, token, forUpdate: true), "MySql", ShouldWrapProviderException), token);

    // COMPAT_BREAK: 0.24 — such a table was truncated and then filled, so a failure could lose its rows (#260).
    private static readonly WriteNotice NoTransactions = new(WriteAction.Replace | WriteAction.Change, NoticeLevel.Refused, "MYSQL_REPLACE_UNSAFE",
        "the table's storage engine has no transactions, so a failure could lose the old rows.",
        "Convert the table to InnoDB, or use TRUNCATE TABLE and then INSERT INTO if the table may be empty after a failure.");

    public async Task<IReadOnlyList<WriteNotice>> CheckAsync(WritePlan plan, CancellationToken cancellationToken) =>
        plan.Action == WriteAction.Add || string.IsNullOrEmpty(_tableName) || await SupportsTransactionsAsync(EffectiveCancellationToken(cancellationToken))
            ? [] : [NoTransactions];

    private const string ReplaceSavepoint = "etlsql_replace";
    private const int SavepointMissing = 1305;
    private const int LockWaitTimeout = 1205;
    private const int LockTableFull = 1206;
    private const int Deadlock = 1213;

    /// <summary>
    /// #260: empties the table and writes the new rows as one unit. It uses DELETE, because TRUNCATE commits at once.
    /// Without an open transaction it uses its own connection and transaction; inside the script's transaction a
    /// savepoint brings the previous rows back. A storage engine without transactions, such as MyISAM, cannot do
    /// either, so the replacement is refused.
    /// </summary>
    private Task<WriteResult> ReplaceRowsAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck? check, CancellationToken token) =>
        AllOrNothingAsync(async source =>
        {
            if (check != null) await source.CheckCurrentRowsAsync(check, token);
            return await source.WriteRowsAsync(batches, $"DELETE FROM {WriteTable()}", atomic: true, token);
        }, rowChanges: false, token);

    private async Task<WriteResult> AllOrNothingAsync(Func<MySqlDataSource, Task<WriteResult>> write, bool rowChanges, CancellationToken token)
    {
        WriteTable(); // refuses a name that is not valid
        if (!await SupportsTransactionsAsync(token)) throw new ExecutionException(NoTransactions.ErrorFor(ConnectorType));

        WriteResult result;
        if (_activeTransaction is { } open)
        {
            await SetReplaceSavepointAsync(open, token);
            try
            {
                result = await write(this);
            }
            catch
            {
                await UndoReplacementAsync(() => open.RollbackAsync(ReplaceSavepoint, CancellationToken.None));
                throw;
            }
            await open.ReleaseAsync(ReplaceSavepoint, token);
            return result;
        }

        await using var own = (MySqlDataSource)WithTable(_tableName!);
        try
        {
            await own.BeginTransactionAsync();
            result = await write(own);
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            await UndoReplacementAsync(own.RollbackAsync);
            throw;
        }
        await own.CommitReplacementAsync(rowChanges);
        return result;
    }

    /// <summary>
    /// CREATE TABLE and other DDL commits the script's transaction without telling the driver. A savepoint set after
    /// that is silently ignored, so returning to it once proves that the transaction is still open.
    /// </summary>
    private async Task SetReplaceSavepointAsync(MySqlTransaction open, CancellationToken token)
    {
        await GetConnectionAsync(token); // refuses a transaction that the server ended
        try
        {
            await open.SaveAsync(ReplaceSavepoint, token);
            await open.RollbackAsync(ReplaceSavepoint, token);
        }
        catch (MySqlException ex) when (ex.Number == SavepointMissing)
        {
            throw new ExecutionException("MySQL write [MYSQL_REPLACE_TRANSACTION]: an earlier statement, such as CREATE TABLE, already committed this transaction, so this statement could not be rolled back. No changes were made. Use COMMIT or ROLLBACK, then start a new transaction.");
        }
        catch (Exception ex) when (ShouldWrapProviderException(ex))
        {
            throw ConnectorExceptionWrapper.Wrap("MySql", ex);
        }
    }

    private async Task<bool> SupportsTransactionsAsync(CancellationToken token)
    {
        var parts = _tableName!.Split('.').Select(part => WriteIdentifier(part)[1..^1].Replace("``", "`")).ToArray();
        string? kind = null, transactions = null;
        try
        {
            var (connection, shared) = await GetConnectionAsync(token);
            await using var owned = shared ? null : connection;
            await using var cmd = WriteCommand(connection,
                "SELECT t.TABLE_TYPE, e.TRANSACTIONS FROM information_schema.TABLES t LEFT JOIN information_schema.ENGINES e ON e.ENGINE = t.ENGINE "
                + "WHERE t.TABLE_SCHEMA = COALESCE(@schema, DATABASE()) AND t.TABLE_NAME = @name");
            cmd.Parameters.AddWithValue("@schema", parts.Length > 1 ? parts[^2] : DBNull.Value);
            cmd.Parameters.AddWithValue("@name", parts[^1]);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
            {
                kind = reader.GetString(0);
                transactions = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }
        catch (Exception ex) when (ShouldWrapProviderException(ex))
        {
            throw new ExecutionException(PreflightFailure);
        }

        // Its rows live in other tables, whose storage engines are not known here.
        if (kind is not null and not "BASE TABLE")
            throw new ExecutionException("MySQL write [MYSQL_REPLACE_VIEW]: a view cannot be replaced. No changes were made. Name the table itself.");
        if (kind is null)
        {
            // Only a temporary table of this session is usable and not listed. Outside a transaction the write has its
            // own session and cannot see one, so there the server reports the missing table.
            if (_activeTransaction == null) return true;
            throw new ExecutionException("MySQL write [MYSQL_REPLACE_TRANSACTION]: the table is missing, or is a temporary table, whose storage engine cannot be checked. No changes were made.");
        }
        return string.Equals(transactions, "YES", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The first failure stays the reported one. If the savepoint is gone, the server ended the whole transaction. If
    /// the connection is gone, the server discards the work itself.
    /// </summary>
    private async Task UndoReplacementAsync(Func<Task> undo)
    {
        try
        {
            await undo();
        }
        catch (Exception ex) when (ex is ExecutionException || ShouldWrapProviderException(ex))
        {
            if (ex is MySqlException { Number: SavepointMissing }) MarkTransactionEnded();
            _logger.Warning("MySQL could not undo a failed write; the server discards it itself: {Message}", ErrorText.WithoutValues(ex.Message));
        }
    }

    private async Task CommitReplacementAsync(bool rowChanges)
    {
        var transaction = _activeTransaction!;
        var connection = _transactionalConnection!;
        _activeTransaction = null;
        _transactionalConnection = null;
        try
        {
            await transaction.CommitAsync();
        }
        catch (Exception ex) when (ShouldWrapProviderException(ex) || ex is System.IO.IOException)
        {
            if (IsServerRefusal(ex)) throw ConnectorExceptionWrapper.Wrap("MySql", ex);
            if (rowChanges) throw RowChangeSql.UnknownOutcome("MySQL");
            // No transient kind: a retry could replace the table a second time.
            throw new ExecutionException(
                "MySQL connector error: the connection was lost while the table replacement was being committed, so its outcome is unknown. "
                + "The table holds either the previous rows or the whole new result. Check it before you run the statement again.");
        }
        finally
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    /// <summary>The server answered and said no, so nothing was committed. Shutdowns (1053, 1077, 1079) and 1180, an error during the commit itself, do not say that.</summary>
    private static bool IsServerRefusal(Exception ex) =>
        ex is MySqlException { SqlState: { Length: 5 } state, Number: not (1053 or 1077 or 1079 or 1180) }
        && !state.StartsWith("08", StringComparison.Ordinal);

    private enum TransactionState { Open, Doubtful, Ended }

    // Clones share the transaction, so what is known about it is kept with the transaction.
    private static readonly ConditionalWeakTable<MySqlTransaction, StrongBox<TransactionState>> TransactionStates = [];

    private void MarkTransaction(TransactionState state)
    {
        if (_activeTransaction is { } open) TransactionStates.GetOrCreateValue(open).Value = state;
    }

    private void MarkTransactionEnded() => MarkTransaction(TransactionState.Ended);

    /// <summary>
    /// MySQL answers a deadlock by rolling back the whole transaction, and then saves each later statement at once. A
    /// lock timeout does the same only under innodb_rollback_on_timeout, so that is checked before the next statement.
    /// </summary>
    private void NoteTransactionEnd(Exception ex)
    {
        if (ex is MySqlException { Number: Deadlock }) MarkTransactionEnded();
        else if (ex is MySqlException { Number: LockWaitTimeout or LockTableFull }) MarkTransaction(TransactionState.Doubtful);
    }

    /// <summary>Whether the server ended <paramref name="open"/>. In doubt it asks: a savepoint exists only inside a transaction.</summary>
    private static async Task<bool> HasEndedAsync(MySqlTransaction open, CancellationToken token)
    {
        if (!TransactionStates.TryGetValue(open, out var state) || state.Value == TransactionState.Open) return false;
        if (state.Value == TransactionState.Ended) return true;
        try
        {
            await open.SaveAsync("etlsql_probe", token);
            await open.RollbackAsync("etlsql_probe", token);
            state.Value = TransactionState.Open;
            return false;
        }
        catch (MySqlException ex) when (ex.Number == SavepointMissing)
        {
            state.Value = TransactionState.Ended;
            return true;
        }
    }

    private static ExecutionException EndedTransactionError() => new(
        "MySQL ended the transaction because of an earlier error, and nothing in it was saved. Use ROLLBACK before you continue.");

    private const string PreflightFailure =
        "MySQL write [MYSQL_WRITE_PREFLIGHT]: no changes made. Check connectivity, permissions, column mappings and packet limits.";

    private string WriteTable() => string.Join(".", (_tableName ?? "").Split('.').Select(WriteIdentifier));

    /// <param name="clearSql">Empties the table before the first row, or null to append.</param>
    /// <param name="atomic">The caller undoes everything when this fails.</param>
    /// <summary>Stops at the first statement for which the server does not confirm every row.</summary>
    private async Task<WriteResult> WriteRowsAsync(IAsyncEnumerable<DataTable> batches, string? clearSql, bool atomic, CancellationToken token)
    {
        var table = WriteTable();
        bool dispatched = false;
        long confirmed = 0;
        try
        {
            var (connection, shared) = await GetConnectionAsync(token);
            await using var owned = shared ? null : connection;
            var settings = new MySqlConnectionStringBuilder(_connectionString);
            bool bulk = settings.AllowLoadLocalInfile && TrustedForLocal(settings)
                && await LocalEnabledAsync(connection, token);
            await using var probe = WriteCommand(connection, "SELECT @@session.max_allowed_packet");
            long packet = Convert.ToInt64(await probe.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
            if (packet < 1024) throw new InvalidOperationException();

            async Task ClearAsync()
            {
                token.ThrowIfCancellationRequested();
                await using var clear = WriteCommand(connection, clearSql!);
                dispatched = true;
                await clear.ExecuteNonQueryAsync(token);
            }

            await foreach (var batch in batches.WithCancellation(token))
            {
                token.ThrowIfCancellationRequested();
                if (batch.Rows.Count == 0) continue;
                var columns = batch.ColumnNames;
                if (columns.Count is 0 or > 4096 || columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Count)
                    throw new InvalidOperationException();
                var prefix = $"INSERT INTO {table} ({string.Join(",", columns.Select(WriteIdentifier))}) VALUES ";
                long overhead = Encoding.UTF8.GetByteCount(prefix) + 256L;
                int start = 0;
                while (start < batch.Rows.Count)
                {
                    token.ThrowIfCancellationRequested();
                    long bytes = overhead;
                    int end = start;
                    int capacity = Math.Min(128, 8192 / columns.Count);
                    while (end < batch.Rows.Count && end - start < capacity)
                    {
                        var row = batch.Rows[end];
                        long size = 4;
                        foreach (var col in columns)
                            size += ValueSize(row[col]);
                        if (bytes + size > packet) break;
                        bytes += size;
                        end++;
                    }
                    if (end == start) throw new InvalidOperationException();
                    if (clearSql != null && !dispatched) await ClearAsync();
                    dispatched = true;
                    if (bulk)
                        await BulkAsync(connection, table, batch, columns, start, end, token);
                    else
                        await InsertAsync(connection, prefix, batch, columns, start, end, token);
                    confirmed += end - start;
                    start = end;
                }
            }
            if (clearSql != null && !dispatched) await ClearAsync();
            return new WriteResult(confirmed);
        }
        catch (OperationCanceledException) { throw; }
        catch (ProtectedValueException) { throw; }
        catch (Exception ex) when (ex is MySqlException or InvalidOperationException or ArgumentException
            or NotSupportedException or ExecutionException or System.Data.DataException or FormatException or OverflowException
            or InvalidCastException or System.IO.IOException or System.Net.Sockets.SocketException)
        {
            NoteTransactionEnd(ex);
            token.ThrowIfCancellationRequested();
            if (_activeTransaction is { } current && TransactionStates.TryGetValue(current, out var state) && state.Value == TransactionState.Ended)
                throw EndedTransactionError();
            throw new ExecutionException(
                !dispatched ? PreflightFailure
                : atomic ? "MySQL write [MYSQL_REPLACE_FAILED]: the new rows could not be written, so the table keeps its previous rows. Check permissions, column types, lengths and constraints."
                : "MySQL write [MYSQL_WRITE_PARTIAL]: partial completion is possible. Check the destination and transaction before retrying.");
        }
    }

    private MySqlCommand WriteCommand(MySqlConnection connection, string text) =>
        new(text, connection, _activeTransaction) { CommandTimeout = _commandTimeout };

    private static bool TrustedForLocal(MySqlConnectionStringBuilder settings) =>
        settings.SslMode == MySqlSslMode.VerifyFull ||
        IPAddress.TryParse(settings.Server, out var address) && IPAddress.IsLoopback(address);

    private async Task<bool> LocalEnabledAsync(MySqlConnection connection, CancellationToken token)
    {
        await using var cmd = WriteCommand(connection, "SELECT @@global.local_infile");
        return await ProbeLocalAsync(cmd, token);
    }

    internal static async Task<bool> ProbeLocalAsync(MySqlCommand cmd, CancellationToken token)
    {
        try
        {
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) == 1;
        }
        catch (MySqlException ex) when (ex.Number is 1193 or 1227 && cmd.Connection?.State == System.Data.ConnectionState.Open)
        {
            token.ThrowIfCancellationRequested();
            return false;
        }
    }

    private static string WriteIdentifier(string name)
    {
        if (name.Length >= 2 && name[0] == '`' && name[^1] == '`') name = name[1..^1].Replace("``", "`");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64 || name.Any(char.IsControl))
            throw new ExecutionException("MySQL write [MYSQL_IDENTIFIER]: use a valid table and column name.");
        return $"`{name.Replace("`", "``")}`";
    }

    // Budget for escaping, parameter names and separators before allocating a command.
    private static long ValueSize(object? value) => value switch
    {
        ProtectedValue => throw new InvalidOperationException(),
        byte[] bytes => 32L + 2L * bytes.Length,
        string text => 32L + 2L * Encoding.UTF8.GetByteCount(text),
        _ => 128L
    };

    private static object BindValue(object? value) => value switch
    {
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        null => DBNull.Value,
        // The short text of the largest REAL, 3.4028235E+38, is above the limit of a FLOAT column.
        float number => (double)number,
        _ => value
    };

    private async Task InsertAsync(MySqlConnection connection, string prefix, DataTable batch,
        List<string> columns, int start, int end, CancellationToken token)
    {
        await using var cmd = WriteCommand(connection, prefix);
        var sql = new StringBuilder(prefix);
        for (int i = start; i < end; i++)
        {
            if (i != start) sql.Append(',');
            sql.Append('(');
            foreach (var col in columns)
            {
                if (cmd.Parameters.Count % columns.Count != 0) sql.Append(',');
                string parameter = $"@p{cmd.Parameters.Count}";
                sql.Append(parameter);
                cmd.Parameters.AddWithValue(parameter, BindValue(batch.Rows[i][col]));
            }
            sql.Append(')');
        }
        cmd.CommandText = sql.ToString();
        if (await cmd.ExecuteNonQueryAsync(token) != end - start)
            throw new InvalidOperationException();
    }

    private async Task BulkAsync(MySqlConnection connection, string table, DataTable batch,
        List<string> columns, int start, int end, CancellationToken token)
    {
        var copy = new MySqlBulkCopy(connection, _activeTransaction)
        {
            DestinationTableName = table,
            BulkCopyTimeout = _commandTimeout
        };
        using var data = new System.Data.DataTable();
        for (int i = 0; i < columns.Count; i++)
        {
            data.Columns.Add(columns[i], typeof(object));
            copy.ColumnMappings.Add(new MySqlBulkCopyColumnMapping(i, columns[i]));
        }
        for (int i = start; i < end; i++)
            data.Rows.Add(columns.Select(col => BindValue(batch.Rows[i][col])).ToArray());
        var result = await copy.WriteToServerAsync(data, token);
        if (result.RowsInserted != end - start || result.Warnings.Count != 0)
            throw new InvalidOperationException();
    }
}
