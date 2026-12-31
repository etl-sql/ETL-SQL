using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using MySqlConnector;

namespace ETL_SQL.Connectors.MySql
{
    /// <summary>
    /// Data source implementation for MySQL & MariaDB.
    /// Supports parameterized inserts, opt-in bulk loading and caller-owned transactions.
    /// </summary>
    public partial class MySqlDataSource : IDatabaseSource, ITransactionalDataSource, ICheckedReplacement, IRowChanges, IStoredProcedureSource
    {
        private readonly string _connectionString;
        private readonly string? _tableName;
        private readonly Dictionary<string, string>? _options;
        private readonly ILogger _logger;
        private readonly IExecutionContext? _context;
        private readonly int _commandTimeout;
        private MySqlConnection? _transactionalConnection;
        private MySqlTransaction? _activeTransaction;

        /// <summary>
        /// Initializes a new instance of the <see cref="MySqlDataSource"/> class.
        /// </summary>
        public MySqlDataSource(IExecutionContext context, string connectionString, string? tableName = null, Dictionary<string, string>? options = null)
        {
            _context = context;
            _logger = context.Logger;
            _connectionString = connectionString;
            _tableName = tableName;
            _options = options;
            _commandTimeout = ConnectorTimeouts.ResolveCommandTimeoutSeconds(context, options);

            // Security Hardening: egress control
            var host = MySqlConnector.GetHostStatic(connectionString, options);
            if (host != null) ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer.EnforceEnterpriseHost(context, host);
        }

        public string ConnectionString => _connectionString;
        public string Path => "MYSQL";

        /// <summary>Server and database for lineage labelling. Credentials are never read out.</summary>
        public (string? Server, string? Database) GetLineageLocation()
        {
            try
            {
                var builder = new MySqlConnectionStringBuilder(_connectionString);
                return (
                    string.IsNullOrEmpty(builder.Server) ? null : builder.Server,
                    string.IsNullOrEmpty(builder.Database) ? null : builder.Database);
            }
            catch { return (null, null); }
        }

        public string Dialect => "MYSQL";
        public ETL_SQL.Core.Dialects.SqlDialect SqlDialect { get; } = new MySqlDialect();
        public bool SupportsSqlPushdown => true;
        public Dictionary<string, string>? Options => _options;
        public string ConnectorType => "MYSQL";
        public WriteContract Writes => MySqlConnector.Contract;
        public ICatalogMetadataProvider? GetCatalogProvider() => new MySqlCatalogProvider(_connectionString);

        public IDataSource WithTable(string tableName)
        {
            var ds = new MySqlDataSource(_context!, _connectionString, tableName, _options);
            ds._transactionalConnection = _transactionalConnection;
            ds._activeTransaction = _activeTransaction;
            return ds;
        }

        public async Task<string> GetVersionAsync()
        {
            var (conn, isShared) = await GetConnectionAsync();
            try
            {
                await using var cmd = CreateCommand("SELECT VERSION()", conn);
                if (_activeTransaction != null) cmd.Transaction = _activeTransaction;
                var result = await cmd.ExecuteScalarAsync();
                return result?.ToString() ?? "Unknown MySql/MariaDB Version";
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MySql", ex);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        public HashSet<string> GetSupportedFunctions() => MySqlSyntax.Functions;

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(
                ReadBatchesCore(batchSize, cancellationToken),
                "MySql",
                ShouldWrapProviderException,
                NoteAndClassify);

        private async IAsyncEnumerable<DataTable> ReadBatchesCore(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken = default,
            bool forUpdate = false)
        {
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for MySql data source read.");

            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                // FOR UPDATE reads the latest rows, not those from the start of the transaction, and locks them.
                await using var cmd = CreateCommand($"SELECT * FROM {QuoteIdentifier(_tableName)}{(forUpdate ? " FOR UPDATE" : "")}", conn);
                if (_activeTransaction != null) cmd.Transaction = _activeTransaction;
                await PrepareAsync(cmd, effectiveCancellationToken);
                await using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);

                var columns = new List<string>();
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    columns.Add(reader.GetName(i));
                }

                var types = DeclaredColumns.Of(reader);
                var currentBatch = new DataTable();
                currentBatch.SetColumns(columns);
                currentBatch.Schema.SetTypes(types);

                var noRows = true;
                while (await reader.ReadAsync(effectiveCancellationToken))
                {
                    noRows = false;
                    var row = currentBatch.NewRow();
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    }
                    await currentBatch.AddRowAsync(row);

                    if (currentBatch.Rows.Count >= batchSize)
                    {
                        yield return currentBatch;
                        currentBatch = new DataTable();
                        currentBatch.SetColumns(columns);
                        currentBatch.Schema.SetTypes(types);
                    }
                }

                // An empty result still names its columns, so an outer join can name an empty side.
                if (currentBatch.Rows.Count > 0 || noRows)
                {
                    yield return currentBatch;
                }
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null) =>
            ExecuteRawSql(sql, parameters, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql,
            IEnumerable<object?>? parameters,
            CancellationToken cancellationToken) =>
            ExecuteRawSql(sql, parameters, new RawSqlExecutionOptions(), cancellationToken);

        public IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql,
            IEnumerable<object?>? parameters,
            RawSqlExecutionOptions options,
            CancellationToken cancellationToken = default) =>
            ConnectorExceptionWrapper.WrapAsync(
                ExecuteRawSqlCore(sql, parameters, options.TimeoutSeconds, cancellationToken),
                "MySql",
                ShouldWrapProviderException,
                NoteAndClassify);

        private TransientFailureKind NoteAndClassify(Exception ex)
        {
            NoteTransactionEnd(ex);
            return ClassifyTransientException(ex);
        }

        private static TransientFailureKind ClassifyTransientException(Exception ex)
        {
            if (ex is MySqlException myEx && myEx.ErrorCode is
                MySqlErrorCode.UnableToConnectToHost
                or MySqlErrorCode.ConnectionCountError
                or MySqlErrorCode.ServerShutdown
                or MySqlErrorCode.AbortingConnection)
            {
                return TransientFailureKind.ConnectionLost;
            }
            return ConnectorExceptionWrapper.ClassifyTransportLoss(ex);
        }

        [GeneratedRegex(@"^[\s(]*(SELECT|WITH)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex IsQuery();

        // COMPAT_BREAK: 0.25 — a FLOAT was read with six digits (#636)
        /// <summary>MySQL sends a FLOAT as text with only six digits. The result of a prepared statement is binary, and has them all.</summary>
        private async Task PrepareAsync(MySqlCommand command, CancellationToken cancellationToken)
        {
            try
            {
                await command.PrepareAsync(cancellationToken);
            }
            catch (MySqlException ex) when (ex.Number is 1295 or 1461)
            {
                // The server can't prepare this statement, or has no room for another. Any other error, such as a deadlock,
                // must reach the caller, because it can end the transaction.
                _logger.Debug("MySQL could not prepare a query, so it runs as text: error {Number}", ex.Number);
            }
        }

        private async IAsyncEnumerable<DataTable> ExecuteRawSqlCore(
            string sql,
            IEnumerable<object?>? parameters = null,
            int? timeoutSeconds = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);

            using var warnings = new ServerWarnings(conn, _context!);
            try
            {
                await using var cmd = CreateCommand(sql, conn);
                if (timeoutSeconds.HasValue) cmd.CommandTimeout = timeoutSeconds.Value;
                if (_activeTransaction != null) cmd.Transaction = _activeTransaction;

                int paramCount = 0;
                if (parameters != null)
                {
                    foreach (var param in parameters)
                    {
                        cmd.Parameters.AddWithValue($"@p{paramCount++}", param ?? DBNull.Value);
                    }
                }

                if (paramCount > 0)
                {
                    cmd.CommandText = ETL_SQL.Core.Common.ParameterUtility.ProcessParameters(
                        cmd.CommandText, "@", ETL_SQL.Core.Common.SqlParameterDialect.MySql, paramCount);
                }

                if (IsQuery().IsMatch(cmd.CommandText)) await PrepareAsync(cmd, effectiveCancellationToken);
                await using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);

                int resultSetIndex = 0;
                bool endsWithRows;
                do
                {
                    endsWithRows = reader.FieldCount > 0;
                    var columns = new List<string>();
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        columns.Add(reader.GetName(i));
                    }

                    var types = DeclaredColumns.Of(reader);
                    var currentBatch = new DataTable { ResultSetIndex = resultSetIndex };
                    currentBatch.SetColumns(columns);
                    currentBatch.Schema.SetTypes(types);

                    while (await reader.ReadAsync(effectiveCancellationToken))
                    {
                        var row = currentBatch.NewRow();
                        for (int i = 0; i < reader.FieldCount; i++)
                        {
                            row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                        }
                        await currentBatch.AddRowAsync(row);

                        if (currentBatch.Rows.Count >= 10000)
                        {
                            yield return currentBatch;
                            currentBatch = new DataTable { ResultSetIndex = resultSetIndex };
                            currentBatch.SetColumns(columns);
                            currentBatch.Schema.SetTypes(types);
                        }
                    }

                    if (currentBatch.Rows.Count > 0 || resultSetIndex == 0 || reader.FieldCount > 0)
                    {
                        currentBatch.RowsAffected = (int)reader.RecordsAffected;
                        yield return currentBatch;
                    }
                    else if (resultSetIndex == 0 && reader.RecordsAffected >= 0)
                    {
                        currentBatch.RowsAffected = (int)reader.RecordsAffected;
                        yield return currentBatch;
                    }
                    resultSetIndex++;
                } while (await reader.NextResultAsync(effectiveCancellationToken));

                await reader.DisposeAsync();
                if (endsWithRows) await warnings.LogAfterRowsAsync(_activeTransaction, effectiveCancellationToken);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        public Task<IEnumerable<string>> GetColumnsAsync()
            => GetColumnsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (string.IsNullOrEmpty(_tableName)) return Enumerable.Empty<string>();

            try
            {
                return await ReadMetadataAsync($"SELECT * FROM {QuoteIdentifier(_tableName)} LIMIT 0", (reader, _) =>
                {
                    var columns = new List<string>();
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        columns.Add(reader.GetName(i));
                    }
                    return Task.FromResult<IEnumerable<string>>(columns);
                }, effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MySql", ex);
            }
        }

        public Task<IEnumerable<string>> GetTablesAsync()
            => GetTablesAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetTablesAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            try
            {
                var connBuilder = new MySqlConnectionStringBuilder(_connectionString);
                var defaultDb = connBuilder.Database;

                return await ReadMetadataAsync("SELECT TABLE_SCHEMA, TABLE_NAME FROM information_schema.tables WHERE TABLE_SCHEMA NOT IN ('information_schema', 'mysql', 'performance_schema', 'sys') AND TABLE_TYPE = 'BASE TABLE'", async (reader, ct) =>
                {
                    var tables = new List<string>();
                    while (await reader.ReadAsync(ct))
                    {
                        var schema = reader.GetString(0);
                        var table = reader.GetString(1);
                        tables.Add(string.Equals(schema, defaultDb, StringComparison.OrdinalIgnoreCase) ? table : $"{schema}.{table}");
                    }
                    return tables.Distinct();
                }, effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MySql", ex);
            }
        }

        public Task<IEnumerable<string>> GetViewsAsync()
            => GetViewsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetViewsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            try
            {
                var connBuilder = new MySqlConnectionStringBuilder(_connectionString);
                var defaultDb = connBuilder.Database;

                return await ReadMetadataAsync("SELECT TABLE_SCHEMA, TABLE_NAME FROM information_schema.tables WHERE TABLE_SCHEMA NOT IN ('information_schema', 'mysql', 'performance_schema', 'sys') AND TABLE_TYPE = 'VIEW'", async (reader, ct) =>
                {
                    var views = new List<string>();
                    while (await reader.ReadAsync(ct))
                    {
                        var schema = reader.GetString(0);
                        var table = reader.GetString(1);
                        views.Add(string.Equals(schema, defaultDb, StringComparison.OrdinalIgnoreCase) ? table : $"{schema}.{table}");
                    }
                    return views.Distinct();
                }, effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MySql", ex);
            }
        }

        public Task<IEnumerable<string>> GetColumnsAsync(string tableName)
            => GetColumnsAsync(tableName, CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            try
            {
                return await ReadMetadataAsync($"SELECT * FROM {QuoteIdentifier(tableName)} LIMIT 0", (reader, _) =>
                {
                    var columns = new List<string>();
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        columns.Add(reader.GetName(i));
                    }
                    return Task.FromResult<IEnumerable<string>>(columns);
                }, effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MySql", ex);
            }
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public async Task BeginTransactionAsync()
        {
            if (_activeTransaction != null) return;
            var conn = new MySqlConnection(_connectionString);
            try
            {
                await conn.OpenAsync();
                _transactionalConnection = conn;
                _activeTransaction = await _transactionalConnection.BeginTransactionAsync();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                await conn.DisposeAsync();
                _transactionalConnection = null;
                throw ConnectorExceptionWrapper.Wrap("MySql", ex);
            }
        }

        /// <summary>The open provider transaction, shared with clones.</summary>
        object? ITransactionalDataSource.ActiveTransaction => _activeTransaction;

        public async Task CommitAsync()
        {
            if (_activeTransaction == null) return;
            var tx = _activeTransaction;
            var conn = _transactionalConnection;
            _activeTransaction = null;
            _transactionalConnection = null;
            try
            {
                if (await HasEndedAsync(tx, CancellationToken.None)) throw EndedTransactionError();
                await tx.CommitAsync();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MySql", ex);
            }
            finally
            {
                await tx.DisposeAsync();
                if (conn != null) await conn.DisposeAsync();
            }
        }

        public async Task RollbackAsync()
        {
            if (_activeTransaction == null) return;
            var tx = _activeTransaction;
            var conn = _transactionalConnection;
            _activeTransaction = null;
            _transactionalConnection = null;
            try
            {
                await tx.RollbackAsync();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MySql", ex);
            }
            finally
            {
                await tx.DisposeAsync();
                if (conn != null) await conn.DisposeAsync();
            }
        }

        // #234: inside a transaction, metadata reads (columns, tables, views) use the transaction's connection,
        // so they see its own writes and never wait on its locks. MySqlConnector requires a command on that
        // connection to carry the transaction.
        private async Task<T> ReadMetadataAsync<T>(
            string sql,
            Func<System.Data.Common.DbDataReader, CancellationToken, Task<T>> read,
            CancellationToken cancellationToken)
        {
            var (conn, isShared) = await GetConnectionAsync(cancellationToken);
            try
            {
                await using var cmd = CreateCommand(sql, conn);
                if (isShared && _activeTransaction is not null) cmd.Transaction = _activeTransaction;
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                return await read(reader, cancellationToken);
            }
            catch (MySqlException ex)
            {
                NoteTransactionEnd(ex);
                throw;
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        private async Task<(MySqlConnection, bool isShared)> GetConnectionAsync(CancellationToken cancellationToken = default)
        {
            if (_transactionalConnection != null)
            {
                if (_activeTransaction is { } open && await HasEndedAsync(open, cancellationToken)) throw EndedTransactionError();
                return (_transactionalConnection, true);
            }
            var conn = new MySqlConnection(_connectionString);
            try
            {
                await ConnectorRetryPolicy.ForMySql(_logger)
                    .ExecuteAsync(async ct =>
                    {
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                            ct,
                            EffectiveCancellationToken(cancellationToken));
                        await conn.OpenAsync(linked.Token);
                    });
                return (conn, false);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                await conn.DisposeAsync();
                throw ConnectorExceptionWrapper.Wrap("MySql", ex);
            }
        }

        public async Task TruncateAsync()
            => await TruncateAsync(CancellationToken.None);

        private async Task TruncateAsync(CancellationToken cancellationToken)
        {
            if (_context != null && _context.IsWhatIf) return;

            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for MySql truncate.");

            await foreach (var _ in ExecuteRawSql(
                $"TRUNCATE TABLE {QuoteIdentifier(_tableName)}",
                null,
                cancellationToken))
            {
            }
        }

        private static string QuoteIdentifier(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            var parts = name.Split('.');
            return string.Join(".", parts.Select(p =>
            {
                if (p.StartsWith('`') && p.EndsWith('`') && p.Length >= 2)
                {
                    var unquoted = p.Substring(1, p.Length - 2).Replace("`", "``");
                    return $"`{unquoted}`";
                }
                bool needsQuoting = p.Any(c => !char.IsLetterOrDigit(c) && c != '_');
                return needsQuoting ? $"`{p.Replace("`", "``")}`" : p;
            }));
        }

        public async ValueTask DisposeAsync()
        {
            if (_activeTransaction != null) await RollbackAsync();
            if (_transactionalConnection != null) await _transactionalConnection.DisposeAsync();
            _activeTransaction = null;
            _transactionalConnection = null;
        }

        /// <summary>
        /// Calls a stored procedure on this connection, inside the open transaction if there is one.
        /// MySQL describes the procedure's parameters, so OUT and INOUT values keep their types.
        /// </summary>
        public async Task<ProcedureCallResult> ExecuteProcedureAsync(
            string procedureName, IReadOnlyList<ProcedureArgument> arguments, CancellationToken cancellationToken)
        {
            StoredProcedureCall.ValidateName(procedureName);
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            using var warnings = new ServerWarnings(conn, _context!);
            try
            {
                await using var cmd = CreateCommand(procedureName, conn);
                if (_activeTransaction != null) cmd.Transaction = _activeTransaction;
                var result = await StoredProcedureCall.RunAsync(
                    cmd, c => MySqlCommandBuilder.DeriveParameters((MySqlCommand)c), arguments, value => value, effectiveCancellationToken);
                if (result.ResultSets.Count > 0) await warnings.LogAfterRowsAsync(_activeTransaction, effectiveCancellationToken);
                return result;
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                NoteTransactionEnd(ex);
                throw ConnectorExceptionWrapper.Wrap("MySql", ex);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        private MySqlCommand CreateCommand(string sql, MySqlConnection conn)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = _commandTimeout;
            return cmd;
        }

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);

        private static bool ShouldWrapProviderException(Exception ex) =>
            ex is MySqlException or InvalidOperationException;
    }
}
