using System;
using System.Collections.Generic;
using System.Data.Odbc;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Odbc
{
    /// <summary>
    /// Universal data source implementation for ODBC providers.
    /// Provides standard SQL pushdown and transactional support across legacy drivers.
    /// </summary>
    public partial class OdbcDataSource : IDatabaseSource, ITransactionalDataSource, ICheckedReplacement, IRowChanges
    {
        private readonly string _connectionString;
        private readonly string? _tableName;
        private readonly Dictionary<string, string>? _options;
        private readonly ILogger _logger;
        private readonly IExecutionContext? _context;
        private readonly int _commandTimeout;
        private readonly TransactionState _transactionState;
        private readonly bool _ownsTransactionState;

        private sealed class TransactionState
        {
            public OdbcConnection? Connection;
            public OdbcTransaction? Transaction;
            /// <summary>#260: a replacement failed part way, and ODBC has no portable savepoint to undo only that.</summary>
            public bool MustRollBack;
        }

        public OdbcDataSource(IExecutionContext context, string connectionString, string? tableName = null, Dictionary<string, string>? options = null)
            : this(context, connectionString, tableName, options, new TransactionState(), ownsTransactionState: true) { }

        private OdbcDataSource(IExecutionContext context, string connectionString, string? tableName,
            Dictionary<string, string>? options, TransactionState transactionState, bool ownsTransactionState)
        {
            _transactionState = transactionState;
            _ownsTransactionState = ownsTransactionState;
            _context = context;
            _logger = context.Logger;
            _connectionString = connectionString;
            _tableName = tableName;
            _options = options;
            _commandTimeout = ConnectorTimeouts.ResolveCommandTimeoutSeconds(context, options);

            // Security Hardening: egress control
            var host = OdbcConnector.GetHostStatic(connectionString, options);
            if (host != null) ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer.EnforceEnterpriseHost(context, host);
        }

        public string ConnectionString => _connectionString;
        public string Path => "ODBC";
        public string Dialect => "ODBC";
        public bool SupportsSqlPushdown => true;
        public string ConnectorType => "ODBC";
        public WriteContract Writes => OdbcConnector.Contract;
        public Dictionary<string, string>? Options => _options;

        // COMPAT_BREAK: 0.21.0 — table views share live state and do not own transaction disposal.
        public IDataSource WithTable(string tableName) => new OdbcDataSource(
            _context!, _connectionString, tableName, _options, _transactionState, ownsTransactionState: false);

        public async Task<string> GetVersionAsync()
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return "ODBC (Offline)";
            var (conn, isShared) = await GetConnectionAsync();
            try
            {
                return conn.ServerVersion ?? "Unknown ODBC Driver Version";
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("ODBC", ex);
            }
            finally
            {
                if (!isShared) conn.Dispose();
            }
        }

        public HashSet<string> GetSupportedFunctions() => OdbcSyntax.Functions;

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(
                ReadBatchesCore(batchSize, cancellationToken),
                "ODBC",
                ShouldWrapProviderException,
                cancellationToken: EffectiveCancellationToken(cancellationToken));

        private async IAsyncEnumerable<DataTable> ReadBatchesCore(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for ODBC data source read.");

            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                await foreach (var batch in ReadRowsAsync(conn, null, "", batchSize, effectiveCancellationToken)) yield return batch;
            }
            finally
            {
                if (!isShared) conn.Dispose();
            }
        }

        private async IAsyncEnumerable<DataTable> ReadRowsAsync(
            OdbcConnection conn,
            OdbcTransaction? transaction,
            string suffix,
            int batchSize,
            [EnumeratorCancellation] CancellationToken effectiveCancellationToken)
        {
            using var cmd = CreateCommand($"SELECT * FROM {OdbcSyntax.QuoteIdentifier(_tableName!)}{suffix}", conn);
            cmd.Transaction ??= transaction;
            using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);

            var columns = new List<string>();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                columns.Add(reader.GetName(i));
            }

            var types = DeclaredColumns.Of(reader, OdbcTypeName);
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
                    row[i] = ReadValue(reader, i);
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

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            WriteAsync(batches, append, null, cancellationToken);

        public Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            WriteAsync(batches, append, null, cancellationToken);

        public Task<WriteResult> ReplaceAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck check, CancellationToken cancellationToken) =>
            WriteAsync(batches, append: false, check, cancellationToken);

        private async Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CurrentRowsCheck? check, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (_context != null && _context.IsWhatIf) return WriteResult.NotStated;
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for ODBC data source write.");

            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            OdbcTransaction? localTx = null;
            try
            {
                if (!append && await WhyNotUndoableAsync(conn, effectiveCancellationToken) is { } refusal)
                    throw new ExecutionException(refusal.ErrorFor("ODBC"));
                if (_transactionState.Transaction == null) localTx = conn.BeginTransaction();
            }
            catch (Exception ex)
            {
                if (!isShared) conn.Dispose();
                else if (ex is not ExecutionException) _transactionState.MustRollBack = true; // as below: the server may have ended it
                if (!ShouldWrapProviderException(ex)) throw;
                throw ConnectorExceptionWrapper.WrapOrCancel("ODBC", ex, effectiveCancellationToken);
            }

            var committing = false;
            var deleting = false;
            try
            {
                // #260: in the same transaction as the inserts, so a failure brings the previous rows back.
                if (!append)
                {
                    long? checkedRows = check == null ? null : await CheckCurrentRowsAsync(check, conn, localTx, effectiveCancellationToken);
                    deleting = true;
                    using var clear = CreateCommand($"DELETE FROM {OdbcSyntax.QuoteIdentifier(_tableName)}", conn);
                    clear.Transaction ??= localTx;
                    var deleted = await clear.ExecuteNonQueryAsync(effectiveCancellationToken);
                    // Row locks do not keep new rows out, and the DELETE would take those too.
                    if (checkedRows is { } expected && deleted != expected) throw new DestinationChangedException(_tableName);
                }
                var result = await InsertRowsAsync(batches, conn, localTx, effectiveCancellationToken);
                effectiveCancellationToken.ThrowIfCancellationRequested();
                committing = true;
                localTx?.Commit();
                return result;
            }
            catch (Exception ex) when (committing && localTx != null && !append && ShouldWrapProviderException(ex) && !IsServerRefusal(ex))
            {
                // No transient kind: a retry could replace the table a second time.
                throw new ExecutionException(
                    "ODBC connector error: the connection was lost while the table replacement was being committed, so its outcome is unknown. "
                    + "The table holds either the previous rows or the whole new result. Check it before you run the statement again.");
            }
            catch (Exception ex)
            {
                if (localTx != null) Undo(localTx);
                // Before the DELETE, only a refusal by ETL-SQL itself leaves the transaction intact. After a provider error,
                // such as a deadlock while locking, the server may have ended it, and later statements would be saved.
                else if (!append && (deleting || ex is not ExecutionException)) _transactionState.MustRollBack = true;
                if (!ShouldWrapProviderException(ex)) throw;
                throw ConnectorExceptionWrapper.WrapOrCancel("ODBC", ex, effectiveCancellationToken);
            }
            finally
            {
                localTx?.Dispose();
                if (!isShared) conn.Dispose();
            }
        }

        private async Task<WriteResult> InsertRowsAsync(
            IAsyncEnumerable<DataTable> batches, OdbcConnection conn, OdbcTransaction? transaction, CancellationToken cancellationToken)
        {
            OdbcCommand? insert = null;
            var kinds = WriteColumns.Unknown;
            var written = new RowByRowCount(ConnectorType);
            try
            {
                await foreach (var batch in batches.WithCancellation(cancellationToken))
                {
                    if (batch.Rows.Count == 0) continue;

                    if (insert == null)
                    {
                        var cols = string.Join(", ", batch.ColumnNames.Select(OdbcSyntax.QuoteIdentifier));
                        var markers = string.Join(", ", batch.ColumnNames.Select(_ => "?"));
                        insert = CreateCommand($"INSERT INTO {OdbcSyntax.QuoteIdentifier(_tableName!)} ({cols}) VALUES ({markers})", conn);
                        insert.Transaction ??= transaction;
                        kinds = await ReadWriteColumnsAsync(conn, transaction, cancellationToken);
                    }

                    foreach (var row in batch.Rows)
                    {
                        insert.Parameters.Clear();
                        foreach (var column in batch.ColumnNames) insert.Parameters.Add(ParameterFor(row[column], column, kinds));
                        written.Add(await insert.ExecuteNonQueryAsync(cancellationToken));
                    }
                }
                return written.Result();
            }
            finally
            {
                insert?.Dispose();
            }
        }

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
                "ODBC",
                ShouldWrapProviderException,
                cancellationToken: EffectiveCancellationToken(cancellationToken));

        private async IAsyncEnumerable<DataTable> ExecuteRawSqlCore(
            string sql,
            IEnumerable<object?>? parameters = null,
            int? timeoutSeconds = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                var values = parameters?.ToList() ?? [];
                var (commandText, ordered) = values.Count == 0
                    ? (sql, values)
                    : BindPositionally(sql, values, ScannerDialect(ProductName(conn)));
                using var cmd = CreateCommand(commandText, conn);
                if (timeoutSeconds.HasValue) cmd.CommandTimeout = timeoutSeconds.Value;

                var isSqlServer = ordered.Count > 0 && ProductName(conn).Equals("Microsoft SQL Server", StringComparison.OrdinalIgnoreCase);
                for (int paramCount = 0; paramCount < ordered.Count; paramCount++)
                {
                    cmd.Parameters.Add(ParameterFor(ordered[paramCount], column: null, WriteColumns.Unknown with { IsSqlServer = isSqlServer }));
                }

                using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);

                int resultSetIndex = 0;
                do
                {
                    var columns = new List<string>();
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        columns.Add(reader.GetName(i));
                    }

                    var types = DeclaredColumns.Of(reader, OdbcTypeName);
                    var currentBatch = new DataTable { ResultSetIndex = resultSetIndex };
                    currentBatch.SetColumns(columns);
                    currentBatch.Schema.SetTypes(types);
                    bool emitted = false;

                    while (await reader.ReadAsync(effectiveCancellationToken))
                    {
                        var row = currentBatch.NewRow();
                        for (int i = 0; i < reader.FieldCount; i++)
                        {
                            row[i] = ReadValue(reader, i);
                        }
                        await currentBatch.AddRowAsync(row);

                        if (currentBatch.Rows.Count >= 10000)
                        {
                            emitted = true;
                            yield return currentBatch;
                            currentBatch = new DataTable { ResultSetIndex = resultSetIndex };
                            currentBatch.SetColumns(columns);
                            currentBatch.Schema.SetTypes(types);
                        }
                    }

                    // Every rowset that has columns is its own result set, an empty one included, so
                    // a block's INTO takes the last SELECT even when it matched nothing. The index
                    // moves on once per rowset, not per yielded batch: a rowset of exactly 10,000
                    // rows used to leave the index unchanged and merge with the next one.
                    if (currentBatch.Rows.Count > 0 || (reader.FieldCount > 0 && !emitted))
                    {
                        currentBatch.RowsAffected = reader.RecordsAffected;
                        emitted = true;
                        yield return currentBatch;
                    }
                    else if (resultSetIndex == 0 && !emitted && reader.RecordsAffected >= 0)
                    {
                        // DML statement with no results - yield a summary batch
                        currentBatch.RowsAffected = reader.RecordsAffected;
                        emitted = true;
                        yield return currentBatch;
                    }
                    if (emitted) resultSetIndex++;
                } while (await reader.NextResultAsync(effectiveCancellationToken));
            }
            finally
            {
                if (!isShared) conn.Dispose();
            }
        }

        public Task<IEnumerable<string>> GetColumnsAsync()
            => GetColumnsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(_tableName)) return Enumerable.Empty<string>();
            return await GetColumnsAsync(_tableName, cancellationToken);
        }

        public Task<IEnumerable<string>> GetTablesAsync()
            => GetTablesAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetTablesAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (string.IsNullOrWhiteSpace(_connectionString)) return Enumerable.Empty<string>();
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                using var schemaTable = conn.GetSchema("Tables");
                return SelectBaseTables(schemaTable, effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("ODBC", ex, effectiveCancellationToken);
            }
            finally
            {
                if (!isShared) conn.Dispose();
            }
        }

        public Task<IEnumerable<string>> GetViewsAsync()
            => GetViewsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetViewsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (string.IsNullOrWhiteSpace(_connectionString)) return Enumerable.Empty<string>();
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                var views = new List<string>();
                using var schemaTable = conn.GetSchema("Views");
                foreach (System.Data.DataRow row in schemaTable.Rows)
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    var view = row["TABLE_NAME"].ToString();
                    if (!string.IsNullOrEmpty(view)) views.Add(view);
                }
                return views;
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("ODBC", ex, effectiveCancellationToken);
            }
            finally
            {
                if (!isShared) conn.Dispose();
            }
        }

        public Task<IEnumerable<string>> GetColumnsAsync(string tableName)
            => GetColumnsAsync(tableName, CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (string.IsNullOrWhiteSpace(_connectionString)) return Enumerable.Empty<string>();
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                var columns = new List<string>();
                using var cmd = CreateCommand($"SELECT * FROM {OdbcSyntax.QuoteIdentifier(tableName)} WHERE 1=0", conn);
                using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    columns.Add(reader.GetName(i));
                }
                return columns;
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("ODBC", ex, effectiveCancellationToken);
            }
            finally
            {
                if (!isShared) conn.Dispose();
            }
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public async Task BeginTransactionAsync()
        {
            if (_transactionState.Transaction != null) return;
            var (conn, _) = await GetConnectionAsync();
            try
            {
                _transactionState.Connection = conn;
                _transactionState.Transaction = _transactionState.Connection.BeginTransaction();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                conn.Dispose();
                _transactionState.Connection = null;
                throw ConnectorExceptionWrapper.Wrap("ODBC", ex);
            }
        }

        /// <summary>The open provider transaction, shared with clones.</summary>
        object? ITransactionalDataSource.ActiveTransaction => _transactionState.Transaction;

        public Task CommitAsync()
        {
            if (_transactionState.Transaction == null) return Task.CompletedTask;
            try
            {
                if (_transactionState.MustRollBack)
                {
                    Undo(_transactionState.Transaction);
                    throw MustRollBackError();
                }
                _transactionState.Transaction.Commit();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("ODBC", ex);
            }
            finally
            {
                _transactionState.Transaction.Dispose();
                _transactionState.Connection?.Dispose();
                _transactionState.Transaction = null;
                _transactionState.Connection = null;
                _transactionState.MustRollBack = false;
            }
            return Task.CompletedTask;
        }

        public Task RollbackAsync()
        {
            if (_transactionState.Transaction == null) return Task.CompletedTask;
            try
            {
                _transactionState.Transaction.Rollback();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("ODBC", ex);
            }
            finally
            {
                _transactionState.Transaction.Dispose();
                _transactionState.Connection?.Dispose();
                _transactionState.Transaction = null;
                _transactionState.Connection = null;
                _transactionState.MustRollBack = false;
            }
            return Task.CompletedTask;
        }

        private async Task<(OdbcConnection, bool isShared)> GetConnectionAsync(CancellationToken cancellationToken = default)
        {
            if (_transactionState.Connection != null)
            {
                if (_transactionState.MustRollBack) throw MustRollBackError();
                return (_transactionState.Connection, true);
            }
            if (string.IsNullOrWhiteSpace(_connectionString))
                throw new ExecutionException("Connection string is missing for ODBC data source.");

            var conn = new OdbcConnection(_connectionString);
            try
            {
                await ConnectorRetryPolicy.ForOdbc(_logger)
                    .ExecuteAsync(async ct =>
                    {
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                            ct,
                            EffectiveCancellationToken(cancellationToken));
                        await Task.Run(() => conn.Open(), linked.Token);
                    });
                return (conn, false);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                conn.Dispose();
                throw ConnectorExceptionWrapper.WrapOrCancel("ODBC", ex, EffectiveCancellationToken(cancellationToken));
            }
        }

        /// <summary>
        /// #260: a driver can open a transaction although the table takes no part in it, such as a MySQL table that uses
        /// MyISAM. The DELETE would then stay when an insert fails. So the replacement is refused, before any change,
        /// unless this database and this table are known to undo it.
        /// </summary>
        private async Task<WriteNotice?> WhyNotUndoableAsync(OdbcConnection conn, CancellationToken cancellationToken)
        {
            var product = ProductName(conn);
            var reason = GetTransactionSupport(product) switch
            {
                TransactionSupport.EveryTable => null,
                TransactionSupport.DependsOnMySqlEngine => await IsInnoDbTableAsync(conn, cancellationToken)
                    ? null : "it is not an InnoDB table",
                TransactionSupport.DependsOnPostgresKind => await IsOrdinaryPostgresTableAsync(conn, cancellationToken)
                    ? null : "it is not an ordinary table, or has partitions that may not be",
                _ => $"ETL-SQL does not know whether every table of '{product}' takes part in transactions"
            };
            return reason == null ? null : new WriteNotice(WriteAction.Replace | WriteAction.Change, NoticeLevel.Refused, "ODBC_REPLACE_UNSAFE",
                $"the table cannot be replaced all or nothing, because {reason}.",
                "If a failure may leave the table empty, use TRUNCATE TABLE and then INSERT INTO.");
        }

        public async Task<IReadOnlyList<WriteNotice>> CheckAsync(WritePlan plan, CancellationToken cancellationToken)
        {
            if (plan.Action == WriteAction.Add || string.IsNullOrEmpty(_tableName)) return [];
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                return await WhyNotUndoableAsync(conn, effectiveCancellationToken) is { } refusal ? [refusal] : [];
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                if (isShared) _transactionState.MustRollBack = true; // the server may have ended it
                throw ConnectorExceptionWrapper.WrapOrCancel("ODBC", ex, effectiveCancellationToken);
            }
            finally
            {
                if (!isShared) conn.Dispose();
            }
        }

        /// <summary>#260: locks the table, hands its rows to the check, and returns how many there are.</summary>
        private async Task<long> CheckCurrentRowsAsync(
            CurrentRowsCheck check, OdbcConnection conn, OdbcTransaction? transaction, CancellationToken cancellationToken)
        {
            var product = ProductName(conn);
            var table = OdbcSyntax.QuoteIdentifier(_tableName!);
            // MySQL has no table lock that leaves the transaction open; there the read locks the rows and sees the latest ones.
            var (sees, takeLock, suffix) = product.ToUpperInvariant() switch
            {
                "MICROSOFT SQL SERVER" => ("SELECT CASE WHEN transaction_isolation_level = 5 THEN 0 ELSE 1 END FROM sys.dm_exec_sessions WHERE session_id = @@SPID",
                    $"SELECT TOP (1) 1 FROM {table} WITH (TABLOCKX, HOLDLOCK)", ""),
                "POSTGRESQL" => ("SELECT CASE WHEN current_setting('transaction_isolation') IN ('read committed', 'read uncommitted') THEN 1 ELSE 0 END",
                    $"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE", ""),
                "ORACLE" => (null, $"LOCK TABLE {table} IN EXCLUSIVE MODE", ""),
                _ => ((string?)null, (string?)null, " FOR UPDATE")
            };
            if (sees != null)
            {
                using var level = CreateCommand(sees, conn);
                level.Transaction ??= transaction;
                if (Convert.ToInt32(await level.ExecuteScalarAsync(cancellationToken)) == 0)
                    throw new ExecutionException("ODBC connector error: this statement rewrites the table and must see its latest rows, which the transaction's isolation level prevents. No changes were made. Use READ COMMITTED.");
            }
            if (takeLock != null)
            {
                using var command = CreateCommand(takeLock, conn);
                command.Transaction ??= transaction;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            long rows = 0;
            async IAsyncEnumerable<DataTable> Counted()
            {
                await foreach (var batch in ReadRowsAsync(conn, transaction, suffix, 10000, cancellationToken))
                {
                    rows += batch.Rows.Count;
                    yield return batch;
                }
            }
            await check(Counted(), cancellationToken);
            return rows;
        }

        internal enum TransactionSupport { Unknown, EveryTable, DependsOnMySqlEngine, DependsOnPostgresKind }

        internal static TransactionSupport GetTransactionSupport(string product) => product.Trim().ToUpperInvariant() switch
        {
            "MICROSOFT SQL SERVER" or "ORACLE" => TransactionSupport.EveryTable,
            "MYSQL" or "MARIADB" => TransactionSupport.DependsOnMySqlEngine,
            "POSTGRESQL" => TransactionSupport.DependsOnPostgresKind,
            _ => TransactionSupport.Unknown
        };

        /// <summary>SHOW CREATE TABLE names the table that DELETE would use, also when a temporary table hides a permanent one.</summary>
        private async Task<bool> IsInnoDbTableAsync(OdbcConnection conn, CancellationToken cancellationToken)
        {
            using var command = CreateCommand($"SHOW CREATE TABLE {OdbcSyntax.QuoteIdentifier(_tableName!)}", conn);
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            // The table options follow the last line of the definition. A comment cannot contain a real line break.
            return await reader.ReadAsync(cancellationToken)
                && System.Text.RegularExpressions.Regex.IsMatch(reader.GetString(1), @"\n\) ENGINE=InnoDB\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        }

        private async Task<bool> IsOrdinaryPostgresTableAsync(OdbcConnection conn, CancellationToken cancellationToken)
        {
            // An ordinary table or a partitioned one, with no foreign table (or further level) below it.
            using var command = CreateCommand(
                "SELECT COUNT(*) FROM pg_class c WHERE c.relname = ? AND pg_table_is_visible(c.oid) AND c.relkind IN ('r', 'p') AND NOT EXISTS "
                + "(SELECT 1 FROM pg_inherits i JOIN pg_class k ON k.oid = i.inhrelid WHERE i.inhparent = c.oid AND k.relkind <> 'r')", conn);
            command.Parameters.Add(new OdbcParameter("name", OdbcSyntax.QuoteIdentifier(_tableName!)[1..^1].Replace("\"\"", "\"")));
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 1;
        }

        /// <summary>What a value needs from its column: a NULL for bytes has another type, and SQL Server's old DATETIME takes only milliseconds.</summary>
        private sealed record WriteColumns(bool IsSqlServer, HashSet<string> Binary, HashSet<string> Milliseconds)
        {
            public static readonly WriteColumns Unknown = new(false, [], []);
        }

        private async Task<WriteColumns> ReadWriteColumnsAsync(OdbcConnection conn, OdbcTransaction? transaction, CancellationToken cancellationToken)
        {
            using var command = CreateCommand($"SELECT * FROM {OdbcSyntax.QuoteIdentifier(_tableName!)} WHERE 1 = 0", conn);
            command.Transaction ??= transaction;
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var columns = new WriteColumns(ProductName(conn).Equals("Microsoft SQL Server", StringComparison.OrdinalIgnoreCase),
                new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));
            for (var i = 0; i < reader.FieldCount; i++)
            {
                var type = reader.GetDataTypeName(i);
                if (type.Contains("binary", StringComparison.OrdinalIgnoreCase) || type.Equals("image", StringComparison.OrdinalIgnoreCase)) columns.Binary.Add(reader.GetName(i));
                if (type.Equals("datetime", StringComparison.OrdinalIgnoreCase) || type.Equals("smalldatetime", StringComparison.OrdinalIgnoreCase)) columns.Milliseconds.Add(reader.GetName(i));
            }
            return columns;
        }

        // COMPAT_BREAK: 0.25 — a DATE or DATETIMEOFFSET failed, and a time lost its fraction (#636)
        /// <summary>
        /// .NET has no ODBC type for some values, and always sends a time with three digits after the second. The system
        /// reads the text form as its column's type.
        /// </summary>
        private static OdbcParameter ParameterFor(object? value, string? column, WriteColumns columns)
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            return value switch
            {
                null or DBNull when column != null && columns.Binary.Contains(column) => new OdbcParameter { OdbcType = OdbcType.VarBinary, Size = 1, Value = DBNull.Value },
                null => new OdbcParameter { Value = DBNull.Value },
                DateOnly date => new OdbcParameter { OdbcType = OdbcType.Date, Value = date.ToDateTime(TimeOnly.MinValue) },
                DateTime moment when columns.IsSqlServer && moment.Ticks % TimeSpan.TicksPerMillisecond != 0 =>
                    column != null && columns.Milliseconds.Contains(column)
                        ? ParameterFor(moment.AddTicks(-(moment.Ticks % TimeSpan.TicksPerMillisecond)), column, columns)
                        : new OdbcParameter { Value = moment.ToString("yyyy-MM-dd HH:mm:ss.fffffff", culture) },
                // Without a scale, the driver refuses a value that has a fraction.
                DateTime moment when moment.Ticks % TimeSpan.TicksPerSecond != 0 =>
                    new OdbcParameter { Value = moment, Scale = (byte)Math.Max(3, moment.ToString("FFFFFFF", culture).Length) },
                DateTimeOffset moment => new OdbcParameter { Value = moment.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", culture) },
                TimeOnly time => ParameterFor(time.ToTimeSpan(), column, columns),
                TimeSpan time when time.Ticks % TimeSpan.TicksPerSecond != 0 => new OdbcParameter { Value = time.ToString("c", culture) },
                sbyte or ushort or uint => new OdbcParameter { Value = Convert.ToInt64(value, culture) },
                ulong number => new OdbcParameter { Value = (decimal)number },
                _ => new OdbcParameter { Value = value }
            };
        }

        private static object? ReadValue(System.Data.Common.DbDataReader reader, int ordinal)
        {
            try
            {
                return reader.IsDBNull(ordinal) ? null : reader.GetValue(ordinal);
            }
            // .NET does not know these two types of SQL Server, but the driver also gives them as text, with every digit.
            // COMPAT_BREAK: 0.25 — a TIME lost its fraction, and a DATETIMEOFFSET could not be read
            catch (ArgumentException ex) when (ex.Message.Contains("SS_TIME_EX", StringComparison.Ordinal))
            {
                return ReadText(reader, ordinal, "TIME", text => TimeOnly.ParseExact(text, ["HH:mm:ss", "HH:mm:ss.FFFFFFF"],
                    System.Globalization.CultureInfo.InvariantCulture).ToTimeSpan());
            }
            catch (ArgumentException ex) when (ex.Message.Contains("-155", StringComparison.Ordinal))
            {
                return ReadText(reader, ordinal, "DATETIMEOFFSET", text => DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        private static object? ReadText(System.Data.Common.DbDataReader reader, int ordinal, string type, Func<string, object> parse)
        {
            try
            {
                return parse(reader.GetString(ordinal));
            }
            catch (InvalidCastException) when (reader.IsDBNull(ordinal))
            {
                return null;
            }
            catch (Exception error) when (error is FormatException or ArgumentException or OdbcException or InvalidCastException)
            {
                throw new ExecutionException($"Cannot read SQL Server {type} column '{reader.GetName(ordinal)}' through ODBC. CAST it to varchar(40) or use the SQL Server connector.");
            }
        }

        /// <summary>DATE has a time of day in Oracle and none elsewhere, so the type that the driver reports decides.</summary>
        private static string? OdbcTypeName(string name, System.Data.DataRow? column) => name.ToUpperInvariant() switch
        {
            // Driver 17 for SQL Server can't say which .NET type it returns. ReadValue makes it a TimeSpan.
            "TIME" => "TIME",
            "DATE" => column?["ProviderType"] switch
            {
                (int)OdbcType.Date => "DATE",
                null => DeclaredColumns.None,
                _ => "DATETIME"
            },
            _ => null
        };

        private static ExecutionException MustRollBackError() => new(
            "ODBC: a write failed inside this transaction, and nothing in the transaction can be saved. Use ROLLBACK before you continue.");

        /// <summary>A failed undo means the connection is gone, and the server undoes the work itself. The first failure stays the reported one.</summary>
        private void Undo(OdbcTransaction transaction)
        {
            try
            {
                transaction.Rollback();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                _logger.Warning("ODBC could not undo a failed write; the server discards it when the connection closes: {Message}", ErrorText.WithoutValues(ex.Message));
            }
        }

        /// <summary>Classes 23 (constraint) and 40 (rolled back): the server answered the commit and saved nothing.</summary>
        private static bool IsServerRefusal(Exception ex) =>
            ex is OdbcException { Errors: { Count: > 0 } errors }
            && errors[0].SQLState is { Length: 5 } state && (state.StartsWith("23", StringComparison.Ordinal) || state is "40001" or "40002");

        public async Task TruncateAsync()
            => await TruncateAsync(CancellationToken.None);

        private async Task TruncateAsync(CancellationToken cancellationToken)
        {
            if (_context != null && _context.IsWhatIf) return;
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for ODBC truncate.");

            await foreach (var _ in ExecuteRawSql(
                $"DELETE FROM {OdbcSyntax.QuoteIdentifier(_tableName)}",
                null,
                cancellationToken))
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_ownsTransactionState) return;
            if (_transactionState.Transaction != null) await RollbackAsync();
            _transactionState.Connection?.Dispose();
            _transactionState.Transaction = null;
            _transactionState.Connection = null;
        }

        private OdbcCommand CreateCommand(string sql, OdbcConnection conn)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = _commandTimeout;
            // ODBC refuses a command that does not name its connection's open transaction.
            if (ReferenceEquals(conn, _transactionState.Connection)) cmd.Transaction = _transactionState.Transaction;
            return cmd;
        }

        /// <summary>
        /// ODBC binds parameters by position to <c>?</c> markers. Each ETL-SQL marker (<c>?</c>, <c>?1</c> and
        /// the query compiler's <c>@p0</c>) becomes <c>?</c>, and the values are given in the order the markers
        /// appear in. A marker in a string, a quoted name or a comment is text, and a value that no marker uses
        /// is left out (#494).
        /// </summary>
        internal static (string Sql, List<object?> Parameters) BindPositionally(
            string sql, List<object?>? parameters, SqlParameterDialect dialect = UnknownDatabase)
        {
            if (parameters is null or { Count: 0 }) return (sql, []);

            var ordered = new List<object?>();
            var text = ParameterUtility.ProcessParameters(sql, index =>
            {
                ordered.Add(parameters[index]);
                return "?";
            }, dialect, parameters.Count);
            return (text, ordered);
        }

        // For a database that is not known: standard quoting, and names in [brackets] or backticks.
        private const SqlParameterDialect UnknownDatabase = SqlParameterDialect.Sqlite;

        /// <summary>The quoting and comment rules of the database that the driver names.</summary>
        internal static SqlParameterDialect ScannerDialect(string product) => product.Trim().ToUpperInvariant() switch
        {
            "MICROSOFT SQL SERVER" => SqlParameterDialect.SqlServer,
            "GOOGLE BIGQUERY" => SqlParameterDialect.BigQuery,
            var name => ParameterUtility.DialectOf(name) is var known and not SqlParameterDialect.Generic ? known : UnknownDatabase
        };

        private static string ProductName(OdbcConnection conn)
        {
            using var information = conn.GetSchema("DataSourceInformation");
            return information.Rows.Count > 0 ? $"{information.Rows[0]["DataSourceProductName"]}".Trim() : "";
        }

        /// <summary>Keeps base tables from a GetSchema("Tables") result; drivers also list views and system tables there.</summary>
        internal static List<string> SelectBaseTables(System.Data.DataTable schemaTable, CancellationToken cancellationToken = default)
        {
            var hasType = schemaTable.Columns.Contains("TABLE_TYPE");
            var tables = new List<string>();
            foreach (System.Data.DataRow row in schemaTable.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var type = hasType ? row["TABLE_TYPE"]?.ToString() : null;
                if (hasType
                    && !string.Equals(type, "TABLE", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(type, "BASE TABLE", StringComparison.OrdinalIgnoreCase))
                    continue;
                var table = row["TABLE_NAME"].ToString();
                if (!string.IsNullOrEmpty(table)) tables.Add(table);
            }
            return tables;
        }

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);

        private static bool ShouldWrapProviderException(Exception ex) =>
            ex is OdbcException or InvalidOperationException;
    }
}
