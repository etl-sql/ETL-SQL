using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using MySqlConnector;

namespace ETL_SQL.Connectors.MySql;

public partial class MySqlDataSource
{
    public async Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
    {
        if (_context?.IsWhatIf == true) return;
        var token = EffectiveCancellationToken(cancellationToken);
        token.ThrowIfCancellationRequested();
        if (!append && _activeTransaction != null)
            throw new ExecutionException("MySQL write [MYSQL_REPLACE_TRANSACTION]: replacement requires TRUNCATE, which implicitly commits. Use transactional append or end the transaction first.");

        var table = string.Join(".", (_tableName ?? "").Split('.').Select(WriteIdentifier));
        bool dispatched = false;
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
                await using var clear = WriteCommand(connection, $"TRUNCATE TABLE {table}");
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
                    if (!append && !dispatched) await ClearAsync();
                    dispatched = true;
                    if (bulk)
                        await BulkAsync(connection, table, batch, columns, start, end, token);
                    else
                        await InsertAsync(connection, prefix, batch, columns, start, end, token);
                    start = end;
                }
            }
            if (!append && !dispatched) await ClearAsync();
        }
        catch (OperationCanceledException) { throw; }
        catch (ProtectedValueException) { throw; }
        catch (Exception ex) when (ex is MySqlException or InvalidOperationException or ArgumentException
            or NotSupportedException or ExecutionException or System.Data.DataException or FormatException or OverflowException
            or InvalidCastException or System.IO.IOException or System.Net.Sockets.SocketException)
        {
            token.ThrowIfCancellationRequested();
            throw new ExecutionException(dispatched
                ? "MySQL write [MYSQL_WRITE_PARTIAL]: partial completion is possible. Check the destination and transaction before retrying."
                : "MySQL write [MYSQL_WRITE_PREFLIGHT]: no changes made. Check connectivity, permissions, column mappings and packet limits.");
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
