using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using Microsoft.Data.SqlClient;

namespace ETL_SQL.Connectors.SqlServer
{
    /// <summary>
    /// Data source implementation for Microsoft SQL Server.
    /// Supports high-performance bulk operations via <see cref="SqlBulkCopy"/> and transaction management.
    /// </summary>
    public partial class SqlServerDataSource : IDatabaseSource, ITransactionalDataSource, ICheckedReplacement, IRowChanges, IStoredProcedureSource
    {
        private readonly string _connectionString;
        private readonly string? _tableName;
        private readonly Dictionary<string, string>? _options;
        private readonly ILogger _logger;
        private readonly IExecutionContext? _context;
        private readonly int _commandTimeout;
        private SqlConnection? _transactionalConnection;
        private SqlTransaction? _activeTransaction;
        private readonly List<string> _viewerContextKeys = [];

        /// <summary>
        /// Initializes a new instance of the <see cref="SqlServerDataSource"/> class.
        /// </summary>
        /// <param name="connectionString">The SQL Server connection string.</param>
        /// <param name="tableName">The target table name (optional for raw SQL).</param>
        /// <param name="options">The options used to create this data source.</param>
        /// <param name="logger">The logger instance.</param>
        public SqlServerDataSource(IExecutionContext context, string connectionString, string? tableName = null, Dictionary<string, string>? options = null)
        {
            _context = context;
            _logger = context.Logger;
            _connectionString = connectionString;
            _tableName = tableName;
            _options = options;
            _commandTimeout = ConnectorTimeouts.ResolveCommandTimeoutSeconds(context, options);

            // Security Hardening: egress control
            var host = SqlServerConnector.GetHostStatic(connectionString, options);
            if (host != null) ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer.EnforceEnterpriseHost(context, host);
        }

        public string ConnectionString => _connectionString;
        /// <summary>
        /// Returns the database name from the connection string (e.g. "EDW"), or the server name,
        /// or "MSSQL" as a fallback. Never exposes passwords or the full connection string.
        /// Used for lineage display so source labels are meaningful ("MSSQL: EDW" not just "MSSQL").
        /// </summary>
        public string Path
        {
            get
            {
                try
                {
                    var builder = new SqlConnectionStringBuilder(_connectionString);
                    if (!string.IsNullOrEmpty(builder.InitialCatalog)) return builder.InitialCatalog;
                    if (!string.IsNullOrEmpty(builder.DataSource)) return builder.DataSource;
                }
                catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException)
                {
                    return "MSSQL"; // malformed, or ENC: not yet decrypted: label only, never the string
                }
                return "MSSQL";
            }
        }
        /// <summary>
        /// Server and database for lineage labelling, parsed from the connection string.
        /// Credentials are never read out of the builder.
        /// </summary>
        public (string? Server, string? Database) GetLineageLocation()
        {
            try
            {
                var builder = new SqlConnectionStringBuilder(_connectionString);
                return (
                    string.IsNullOrEmpty(builder.DataSource) ? null : builder.DataSource,
                    string.IsNullOrEmpty(builder.InitialCatalog) ? null : builder.InitialCatalog);
            }
            catch { return (null, null); }   // malformed, or still ENC: — no location to report
        }

        public string Dialect => "MSSQL";
        public ETL_SQL.Core.Dialects.SqlDialect SqlDialect { get; } = new MssqlDialect();
        public bool SupportsSqlPushdown => true;
        public string ConnectorType => "MSSQL";
        public WriteContract Writes => SqlServerConnector.Contract;
        public Dictionary<string, string>? Options => _options;
        public ETL_SQL.Data.ICatalogMetadataProvider? GetCatalogProvider() => new SqlServerCatalogProvider(_connectionString);

        public IDataSource WithTable(string tableName)
        {
            var ds = new SqlServerDataSource(_context!, _connectionString, tableName, _options);
            ds._transactionalConnection = _transactionalConnection;
            ds._activeTransaction = _activeTransaction;
            return ds;
        }

        public async Task<string> GetVersionAsync()
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return "MSSQL (Offline)";
            var (conn, isShared) = await GetConnectionAsync();
            try
            {
                await using var cmd = CreateCommand("SELECT @@VERSION", conn);
                if (_activeTransaction != null) cmd.Transaction = _activeTransaction;
                var result = await cmd.ExecuteScalarAsync();
                return result?.ToString() ?? "Unknown SQL Server Version";
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("SQL Server", ex);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        public HashSet<string> GetSupportedFunctions() => SqlServerSyntax.Functions;

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(
                ReadBatchesCore(batchSize, cancellationToken),
                "SQL Server",
                ShouldWrapProviderException,
                cancellationToken: EffectiveCancellationToken(cancellationToken));

        private async IAsyncEnumerable<DataTable> ReadBatchesCore(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for SQL Server data source read.");

            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                await using var cmd = CreateCommand($"SELECT * FROM {QuoteIdentifier(_tableName)}", conn);
                if (_activeTransaction != null) cmd.Transaction = _activeTransaction;
                await using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);

                var columns = new List<string>();
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    columns.Add(reader.GetName(i));
                }

                var types = DeclaredColumns.Of(reader, SqlServerTypeName);
                var currentBatch = new DataTable();
                currentBatch.SetColumns(columns);
                currentBatch.Schema.SetTypes(types);
                long targetBytes = _context?.EffectiveBatchTargetBytes ?? ETL_SQL.Core.Spill.SpillFanOut.DefaultTargetBatchBytes;
                long currentBatchBytes = 0;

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
                    currentBatchBytes += row.EstimateHeapBytes();

                    if (currentBatch.Rows.Count >= batchSize || (targetBytes > 0 && currentBatchBytes >= targetBytes))
                    {
                        yield return currentBatch;
                        currentBatch = new DataTable();
                        currentBatch.SetColumns(columns);
                        currentBatch.Schema.SetTypes(types);
                        currentBatchBytes = 0;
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

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            WriteAsync(batches, append, cancellationToken);

        public async Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (_context != null && _context.IsWhatIf) return WriteResult.NotStated;
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for SQL Server data source write.");

            return append
                ? await AppendRowsAsync(batches, effectiveCancellationToken)
                : await ReplaceRowsAsync(batches, null, effectiveCancellationToken);
        }

        public Task<WriteResult> ReplaceAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck check, CancellationToken cancellationToken)
        {
            if (_context != null && _context.IsWhatIf) return Task.FromResult(WriteResult.NotStated);
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for SQL Server data source write.");
            return ReplaceRowsAsync(batches, check, EffectiveCancellationToken(cancellationToken));
        }

        /// <summary>SQL Server ends the whole transaction itself for some errors; the driver then detaches it from its connection.</summary>
        private bool TransactionEnded => _activeTransaction is { Connection: null };

        private const string ReplaceSavepoint = "etlsql_replace";

        /// <summary>
        /// #260: empties the table and writes the new rows as one unit. Without an open transaction it uses its own
        /// connection and transaction; inside the script's transaction a savepoint brings the previous rows back, so a
        /// caught failure followed by COMMIT keeps them.
        /// </summary>
        private Task<WriteResult> ReplaceRowsAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck? check, CancellationToken cancellationToken) =>
            AllOrNothingAsync(source => source.EmptyAndFillAsync(batches, check, cancellationToken), rowChanges: false, cancellationToken);

        private async Task<WriteResult> AllOrNothingAsync(Func<SqlServerDataSource, Task<WriteResult>> write, bool rowChanges, CancellationToken cancellationToken)
        {
            if (_activeTransaction is { } open)
            {
                try
                {
                    await open.SaveAsync(ReplaceSavepoint, cancellationToken);
                }
                catch (Exception ex) when (ShouldWrapProviderException(ex))
                {
                    throw ConnectorExceptionWrapper.WrapOrCancel("SQL Server", ex, cancellationToken);
                }
                WriteResult written;
                try
                {
                    written = await write(this);
                }
                catch
                {
                    await UndoReplacementAsync(() => open.RollbackAsync(ReplaceSavepoint, CancellationToken.None));
                    throw;
                }
                return written;
            }

            await using var own = (SqlServerDataSource)WithTable(_tableName!);
            WriteResult result;
            try
            {
                await own.BeginTransactionAsync();
                result = await write(own);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                await UndoReplacementAsync(own.RollbackAsync);
                throw;
            }
            await own.CommitReplacementAsync(rowChanges);
            return result;
        }

        /// <summary>Locks the table against every other session until the transaction ends. The next read then sees its latest rows.</summary>
        private async Task LockForCheckAsync(CancellationToken cancellationToken)
        {
            var (conn, _) = await GetConnectionAsync(cancellationToken);
            try
            {
                await using (var level = CreateCommand("SELECT CAST(CASE WHEN transaction_isolation_level = 5 THEN 0 ELSE 1 END AS bit) FROM sys.dm_exec_sessions WHERE session_id = @@SPID", conn))
                {
                    level.Transaction = _activeTransaction;
                    // Such a transaction goes on seeing the rows from its start, so it cannot notice a change.
                    if (await level.ExecuteScalarAsync(cancellationToken) is false)
                        throw new ExecutionException("SQL Server connector error: this statement rewrites the table and must see its latest rows, which a transaction with isolation level SNAPSHOT does not. No changes were made. Use READ COMMITTED, or run the statement outside the transaction.");
                }
                await using var command = CreateCommand($"SELECT TOP (1) 1 FROM {QuoteIdentifier(_tableName!)} WITH (TABLOCKX, HOLDLOCK)", conn);
                command.Transaction = _activeTransaction;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("SQL Server", ex, cancellationToken);
            }
        }

        private async Task<WriteResult> EmptyAndFillAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck? check, CancellationToken cancellationToken)
        {
            if (check != null)
            {
                await LockForCheckAsync(cancellationToken);
                await check(ReadBatches(10000, cancellationToken), cancellationToken);
            }
            await TruncateAsync(cancellationToken);
            // A rewrite must not leave out a row that was there.
            return await AppendRowsAsync(batches, cancellationToken, mayLeaveOutDuplicates: check == null);
        }

        /// <summary>A failed undo means the connection is gone, and the server undoes the work itself. The first failure stays the reported one.</summary>
        private async Task UndoReplacementAsync(Func<Task> undo)
        {
            try
            {
                await undo();
            }
            catch (Exception ex) when (ex is ExecutionException || ShouldWrapProviderException(ex))
            {
                _logger.Warning("SQL Server could not undo a failed write; the server discards it when the connection closes: {Message}", ErrorText.WithoutValues(ex.Message));
            }
        }

        private async Task CommitReplacementAsync(bool rowChanges)
        {
            try
            {
                await _activeTransaction!.CommitAsync();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex) || ex is System.IO.IOException)
            {
                if (IsServerRefusal(ex)) throw ConnectorExceptionWrapper.Wrap("SQL Server", ex);
                if (rowChanges) throw RowChangeSql.UnknownOutcome("SQL Server");
                // No transient kind: a retry could replace the table a second time.
                throw new ExecutionException(
                    "SQL Server connector error: the connection was lost while the table replacement was being committed, so its outcome is unknown. "
                    + "The table holds either the previous rows or the whole new result. Check it before you run the statement again.");
            }
            finally
            {
                try
                {
                    await _activeTransaction!.DisposeAsync();
                }
                finally
                {
                    _activeTransaction = null;
                    await ReleaseTransactionalConnectionAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>The server answered and said no, so nothing was committed. Severity 20 and up closes the connection; a client timeout has a negative number.</summary>
        private static bool IsServerRefusal(Exception ex) => ex is SqlException { Class: < 20, Number: > 0 };

        /// <summary>#633: an index with IGNORE_DUP_KEY = ON leaves rows out without an error, because its owner asked for that.</summary>
        public async Task<IReadOnlyList<WriteNotice>> CheckAsync(WritePlan plan, CancellationToken cancellationToken)
        {
            if (plan.Action is not (WriteAction.Add or WriteAction.Replace) || string.IsNullOrEmpty(_tableName)) return [];
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                return (await ReadDestinationColumnsAsync(conn, effectiveCancellationToken)).Values.Any(column => column.LeavesOutDuplicates)
                    ? [new(WriteAction.Add | WriteAction.Replace, NoticeLevel.Notice, "DUPLICATES_LEFT_OUT",
                        "the table has an index with IGNORE_DUP_KEY = ON, so SQL Server leaves out a row whose key is already there.",
                        "Set IGNORE_DUP_KEY = OFF on the index if such a row should stop the statement.")]
                    : [];
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("SQL Server", ex, effectiveCancellationToken);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        private async Task<WriteResult> AppendRowsAsync(
            IAsyncEnumerable<DataTable> batches, CancellationToken effectiveCancellationToken, bool mayLeaveOutDuplicates = true)
        {
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            SqlBulkCopy? bulkCopy = null;
            long sent = 0, confirmed = 0;
            var leavesOutDuplicates = false;
            try
            {
                System.Data.DataTable? dt = null;
                SqlServerBulkValueStaging.DestinationKind[] kinds = [];

                await foreach (var batch in batches.WithCancellation(effectiveCancellationToken))
                {
                    if (batch.Rows.Count == 0) continue;

                    var columns = batch.ColumnNames;
                    if (dt == null)
                    {
                        // Typed values pass only where they match the destination column's kind; text-kind and
                        // unresolved columns keep string staging (see SqlServerBulkValueStaging).
                        var destination = await ReadDestinationColumnsAsync(conn, effectiveCancellationToken);
                        leavesOutDuplicates = destination.Values.Any(column => column.LeavesOutDuplicates);
                        // COMPAT_BREAK: 0.24.0 — SQL Server replaced the given numbers of an IDENTITY column (#382).
                        // Only then, because KeepIdentity needs ALTER permission on the table.
                        var keepsIdentity = columns.Any(name => destination.TryGetValue(name, out var column) && column.IsIdentity);
                        bulkCopy = new SqlBulkCopy(conn, keepsIdentity ? SqlBulkCopyOptions.KeepIdentity : SqlBulkCopyOptions.Default, _activeTransaction)
                        {
                            DestinationTableName = _tableName,
                        };
                        dt = new System.Data.DataTable();
                        kinds = new SqlServerBulkValueStaging.DestinationKind[columns.Count];
                        for (var i = 0; i < columns.Count; i++)
                        {
                            kinds[i] = destination.TryGetValue(columns[i], out var column)
                                ? column.Kind
                                : SqlServerBulkValueStaging.DestinationKind.Text;
                            dt.Columns.Add(columns[i], kinds[i] == SqlServerBulkValueStaging.DestinationKind.Text ? typeof(string) : typeof(object));
                            bulkCopy.ColumnMappings.Add(columns[i], columns[i]);
                        }
                    }

                    dt.Clear();
                    foreach (var row in batch.Rows)
                    {
                        var dataRow = dt.NewRow();
                        for (var i = 0; i < kinds.Length; i++)
                        {
                            var val = row[columns[i]];
                            dataRow[i] = kinds[i] == SqlServerBulkValueStaging.DestinationKind.Text
                                ? SqlServerBulkValueStaging.StageAsText(val)
                                : SqlServerBulkValueStaging.Stage(val, kinds[i]);
                        }
                        dt.Rows.Add(dataRow);
                    }

                    await bulkCopy!.WriteToServerAsync(dt, effectiveCancellationToken);
                    // RowsCopied counts what the driver sent. Only the server knows what it kept.
                    await using var count = CreateCommand("SELECT ROWCOUNT_BIG()", conn);
                    count.Transaction = _activeTransaction;
                    confirmed += (long)(await count.ExecuteScalarAsync(effectiveCancellationToken))!;
                    sent += batch.Rows.Count;
                }
                var result = new WriteResult(confirmed, leavesOutDuplicates && mayLeaveOutDuplicates ? sent - confirmed : 0);
                result.RequireAll(ConnectorType, sent);
                return result;
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("SQL Server", ex, effectiveCancellationToken);
            }
            finally
            {
                (bulkCopy as IDisposable)?.Dispose();
                if (!isShared) await conn.DisposeAsync();
            }
        }

        /// <summary>
        /// Reads the destination's column system types by name, on the bulk-copy connection and transaction. SQL Server
        /// splits the name (<c>PARSENAME</c>, so brackets and double quotes delimit as they do for SqlBulkCopy) and
        /// <c>OBJECT_ID</c> resolves it as a parameter. A <c>#</c> or <c>##</c> object is read from <c>tempdb</c>
        /// (bare, bracketed, quoted, <c>tempdb..#t</c> or <c>tempdb.dbo.#t</c>), and a same-instance three-part name
        /// from that database's catalog. The database name is only ever passed through <c>QUOTENAME</c>. A linked-server
        /// (four-part) name, a temp table named in another database, or a name the caller cannot see returns no columns,
        /// which keeps text staging and leaves error reporting to SqlBulkCopy; the lookup needs no permission beyond
        /// what the write itself needs.
        /// </summary>
        private const string DestinationColumnsSql = """
            DECLARE @object sysname = PARSENAME(@name, 1), @database sysname = PARSENAME(@name, 3), @catalog sysname, @lookup nvarchar(776);
            IF PARSENAME(@name, 4) IS NULL AND @object IS NOT NULL
            BEGIN
                IF LEFT(@object, 1) = N'#'
                BEGIN
                    IF @database IS NULL OR @database = N'tempdb'
                        SELECT @catalog = N'tempdb', @lookup = N'tempdb..' + QUOTENAME(@object);
                END
                ELSE
                    SELECT @catalog = COALESCE(@database, DB_NAME()), @lookup = @name;
                IF DB_ID(@catalog) IS NOT NULL
                BEGIN
                    DECLARE @sql nvarchar(max) = N'SELECT c.name, TYPE_NAME(c.system_type_id), c.is_identity, CAST(CASE WHEN EXISTS (SELECT 1 FROM ' + QUOTENAME(@catalog)
                        + N'.sys.indexes AS i WHERE i.object_id = c.object_id AND i.ignore_dup_key = 1) THEN 1 ELSE 0 END AS bit), COALESCE((SELECT CAST(k.key_ordinal AS int) FROM '
                        + QUOTENAME(@catalog) + N'.sys.indexes AS p JOIN ' + QUOTENAME(@catalog) + N'.sys.index_columns AS k ON k.object_id = p.object_id AND k.index_id = p.index_id '
                        + N'WHERE p.is_primary_key = 1 AND p.object_id = c.object_id AND k.column_id = c.column_id), 0), c.collation_name FROM ' + QUOTENAME(@catalog)
                        + N'.sys.columns AS c WHERE c.object_id = OBJECT_ID(@lookup);';
                    EXEC sys.sp_executesql @sql, N'@lookup nvarchar(776)', @lookup = @lookup;
                END
            END
            """;

        /// <param name="KeyPlace">The column's place in the primary key, from 1, or 0.</param>
        /// <param name="LeavesOutDuplicates">The table has an index with IGNORE_DUP_KEY = ON.</param>
        private sealed record DestinationColumn(string Name, string? TypeName, bool IsIdentity, bool LeavesOutDuplicates, int KeyPlace, string? Collation)
        {
            public SqlServerBulkValueStaging.DestinationKind Kind { get; } = SqlServerBulkValueStaging.KindOf(TypeName);
        }

        private async Task<Dictionary<string, DestinationColumn>> ReadDestinationColumnsAsync(
            SqlConnection conn,
            CancellationToken cancellationToken)
        {
            await using var cmd = CreateCommand(DestinationColumnsSql, conn);
            cmd.Transaction = _activeTransaction;
            cmd.Parameters.Add(new SqlParameter("@name", System.Data.SqlDbType.NVarChar, 776)
            {
                Value = _tableName!,
            });

            var columns = new Dictionary<string, DestinationColumn>(StringComparer.OrdinalIgnoreCase);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var name = reader.GetString(0);
                columns.TryAdd(name, new DestinationColumn(name, reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetBoolean(2),
                    reader.GetBoolean(3), reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
            }
            return columns;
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
                "SQL Server",
                ShouldWrapProviderException,
                ClassifyTransientException,
                cancellationToken: EffectiveCancellationToken(cancellationToken));

        private static TransientFailureKind ClassifyTransientException(Exception ex)
        {
            if (ex is SqlException sqlEx)
            {
                foreach (SqlError err in sqlEx.Errors)
                {
                    if (err.Number == 1205) return TransientFailureKind.Deadlock;
                    if (err.Number is 233 or 10053 or 10054 or 10060 or 20 or -1 or 64)
                        return TransientFailureKind.ConnectionLost;
                }
            }
            return ConnectorExceptionWrapper.ClassifyTransportLoss(ex);
        }

        private async IAsyncEnumerable<DataTable> ExecuteRawSqlCore(
            string sql,
            IEnumerable<object?>? parameters = null,
            int? timeoutSeconds = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);

            SqlInfoMessageEventHandler infoHandler = (_, e) =>
            {
                foreach (SqlError msg in e.Errors)
                {
                    var color = msg.Class > 10 ? ConsoleColor.Red : ConsoleColor.Cyan;
                    _logger.WriteLine(msg.Message, color);
                }
            };
            conn.InfoMessage += infoHandler;
            // Keep provider errors on the exception path. Setting this to true converts SQL Server
            // errors into InfoMessage events and can make a failed statement look like an empty,
            // successful result set.
            conn.FireInfoMessageEventOnUserErrors = false;

            try
            {
                await using var cmd = CreateCommand(sql, conn);
                if (timeoutSeconds.HasValue) cmd.CommandTimeout = timeoutSeconds.Value;
                if (_activeTransaction != null) cmd.Transaction = _activeTransaction;
                cmd.StatementCompleted += (_, e) =>
                {
                    if (e.RecordCount > 0)
                        _logger.WriteLine($"{e.RecordCount} row(s) affected.", ConsoleColor.Cyan);
                };

                int paramCount = 0;
                if (parameters != null)
                {
                    foreach (var param in parameters)
                    {
                        var name = $"@p{paramCount++}";
                        // Inferred datetime rounds a captured datetime2 watermark to 1/300 second.
                        if (param is DateTime timestamp)
                            cmd.Parameters.Add(new SqlParameter(name, System.Data.SqlDbType.DateTime2) { Scale = 7, Value = timestamp });
                        else
                            cmd.Parameters.AddWithValue(name, param ?? DBNull.Value);
                    }
                }

                if (paramCount > 0)
                {
                    cmd.CommandText = ETL_SQL.Core.Common.ParameterUtility.ProcessParameters(
                        cmd.CommandText, "@", ETL_SQL.Core.Common.SqlParameterDialect.SqlServer, paramCount);
                }

                await using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);

                int resultSetIndex = 0;
                do
                {
                    var columns = new List<string>();
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        columns.Add(reader.GetName(i));
                    }

                    var types = DeclaredColumns.Of(reader, SqlServerTypeName);
                    var currentBatch = new DataTable { ResultSetIndex = resultSetIndex };
                    currentBatch.SetColumns(columns);
                    currentBatch.Schema.SetTypes(types);
                    bool emitted = false;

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
                conn.InfoMessage -= infoHandler;
                if (!isShared) await conn.DisposeAsync();
            }
        }

        public Task<IEnumerable<string>> GetColumnsAsync()
            => GetColumnsAsync(CancellationToken.None);

        public Task<IEnumerable<string>> GetColumnsAsync(CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(_tableName)) return Task.FromResult(Enumerable.Empty<string>());
            return GetColumnsAsync(_tableName, cancellationToken);
        }

        public Task<IEnumerable<string>> GetTablesAsync()
            => GetTablesAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetTablesAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (string.IsNullOrWhiteSpace(_connectionString)) return Enumerable.Empty<string>();
            try
            {
                return await ReadMetadataAsync("SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE'", async (reader, ct) =>
                {
                    var tables = new List<string>();
                    while (await reader.ReadAsync(ct))
                    {
                        var schema = reader.GetString(0);
                        var table = reader.GetString(1);
                        tables.Add(schema == "dbo" ? table : $"{schema}.{table}");
                    }
                    return tables.Distinct();
                }, effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("SQL Server", ex, effectiveCancellationToken);
            }
        }

        public Task<IEnumerable<string>> GetViewsAsync()
            => GetViewsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetViewsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (string.IsNullOrWhiteSpace(_connectionString)) return Enumerable.Empty<string>();
            try
            {
                return await ReadMetadataAsync("SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'VIEW'", async (reader, ct) =>
                {
                    var views = new List<string>();
                    while (await reader.ReadAsync(ct))
                    {
                        var schema = reader.GetString(0);
                        var table = reader.GetString(1);
                        views.Add(schema == "dbo" ? table : $"{schema}.{table}");
                    }
                    return views.Distinct();
                }, effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("SQL Server", ex, effectiveCancellationToken);
            }
        }

        public Task<IEnumerable<string>> GetColumnsAsync(string tableName)
            => GetColumnsAsync(tableName, CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (string.IsNullOrWhiteSpace(_connectionString)) return Enumerable.Empty<string>();
            try
            {
                return await ReadMetadataAsync($"SELECT TOP 0 * FROM {QuoteIdentifier(tableName)}", (reader, _) =>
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
                throw ConnectorExceptionWrapper.WrapOrCancel("SQL Server", ex, effectiveCancellationToken);
            }
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public async Task BeginTransactionAsync()
        {
            if (_activeTransaction != null) return;
            var conn = new SqlConnection(_connectionString);
            try
            {
                await conn.OpenAsync();
                _transactionalConnection = conn;
                _activeTransaction = (SqlTransaction)await _transactionalConnection.BeginTransactionAsync();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                await conn.DisposeAsync();
                _transactionalConnection = null;
                throw ConnectorExceptionWrapper.Wrap("SQL Server", ex);
            }
        }

        /// <summary>
        /// Starts a fresh transaction and installs signed application viewer values with
        /// parameterized SESSION_CONTEXT calls. SQL Server continues to authenticate the configured
        /// service login; no viewer value is used as a login, role, identifier, or SQL fragment.
        /// </summary>
        public async Task BeginVerifiedViewerContextAsync(
            VerifiedViewerContext viewerContext,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(viewerContext);
            if (_activeTransaction is not null)
                throw new ExecutionException("Verified viewer context requires a fresh SQL Server transaction.");

            var conn = new SqlConnection(_connectionString);
            try
            {
                await conn.OpenAsync(cancellationToken);
                _transactionalConnection = conn;
                _activeTransaction = (SqlTransaction)await conn.BeginTransactionAsync(cancellationToken);

                await using (var identityCommand = CreateCommand("SELECT ORIGINAL_LOGIN()", conn))
                {
                    identityCommand.Transaction = _activeTransaction;
                    var authenticatedIdentity = Convert.ToString(
                        await identityCommand.ExecuteScalarAsync(cancellationToken));
                    if (!string.Equals(authenticatedIdentity, viewerContext.ExecutingCredentialId,
                        StringComparison.Ordinal))
                    {
                        throw new ExecutionException(
                            "The SQL Server identity does not match the viewer context executing credential.");
                    }
                }

                var values = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["etlsql.viewer_id"] = viewerContext.ViewerId,
                    ["etlsql.real_viewer_id"] = viewerContext.RealViewerId,
                    ["etlsql.executing_credential"] = viewerContext.ExecutingCredentialId,
                    ["etlsql.tenant_id"] = viewerContext.TenantId,
                    ["etlsql.resource_id"] = viewerContext.ResourceId,
                    ["etlsql.operation_id"] = viewerContext.OperationId
                };
                foreach (var (key, value) in viewerContext.Claims)
                    values[$"etlsql.claim_{key.ToLowerInvariant()}"] = value;

                foreach (var (name, value) in values)
                {
                    await SetSessionContextAsync(conn, _activeTransaction, name, value, cancellationToken);
                    _viewerContextKeys.Add(name);
                }
            }
            catch (Exception ex)
            {
                await AbortViewerTransactionAsync(conn).ConfigureAwait(false);
                if (ShouldWrapProviderException(ex))
                    throw ConnectorExceptionWrapper.WrapOrCancel("SQL Server", ex, EffectiveCancellationToken(cancellationToken));
                throw;
            }
        }

        /// <summary>The open provider transaction, shared with clones.</summary>
        object? ITransactionalDataSource.ActiveTransaction => _activeTransaction;

        public async Task CommitAsync()
        {
            if (_activeTransaction == null) return;
            try
            {
                await _activeTransaction.CommitAsync();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("SQL Server", ex);
            }
            finally
            {
                try
                {
                    await _activeTransaction.DisposeAsync();
                }
                finally
                {
                    _activeTransaction = null;
                    await ReleaseTransactionalConnectionAsync().ConfigureAwait(false);
                }
            }
        }

        public async Task RollbackAsync()
        {
            if (_activeTransaction == null) return;
            try
            {
                if (!TransactionEnded) await _activeTransaction.RollbackAsync();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("SQL Server", ex);
            }
            finally
            {
                try
                {
                    await _activeTransaction.DisposeAsync();
                }
                finally
                {
                    _activeTransaction = null;
                    await ReleaseTransactionalConnectionAsync().ConfigureAwait(false);
                }
            }
        }

        private static async Task SetSessionContextAsync(
            SqlConnection connection,
            SqlTransaction? transaction,
            string key,
            string? value,
            CancellationToken cancellationToken)
        {
            await using var command = new SqlCommand(
                "EXEC sys.sp_set_session_context @key=@context_key, @value=@context_value, @read_only=0;",
                connection,
                transaction);
            command.Parameters.Add("@context_key", System.Data.SqlDbType.NVarChar, 128).Value = key;
            command.Parameters.Add("@context_value", System.Data.SqlDbType.NVarChar, 2048).Value =
                value is null ? DBNull.Value : value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        private async Task AbortViewerTransactionAsync(SqlConnection connection)
        {
            try
            {
                if (_activeTransaction is not null && connection.State == System.Data.ConnectionState.Open)
                    await _activeTransaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                SqlConnection.ClearPool(connection);
            }
            finally
            {
                try
                {
                    if (_activeTransaction is not null) await _activeTransaction.DisposeAsync();
                }
                finally
                {
                    _activeTransaction = null;
                    await ReleaseTransactionalConnectionAsync().ConfigureAwait(false);
                }
            }
        }

        private async Task ReleaseTransactionalConnectionAsync()
        {
            var connection = _transactionalConnection;
            _transactionalConnection = null;
            if (connection is null)
            {
                _viewerContextKeys.Clear();
                return;
            }

            try
            {
                if (_viewerContextKeys.Count > 0)
                {
                    if (connection.State != System.Data.ConnectionState.Open)
                    {
                        SqlConnection.ClearPool(connection);
                    }
                    else
                    {
                        foreach (var key in _viewerContextKeys.AsEnumerable().Reverse())
                            await SetSessionContextAsync(connection, null, key, null, CancellationToken.None);
                    }
                }
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                SqlConnection.ClearPool(connection);
                throw new ExecutionException(
                    "SQL Server viewer context cleanup failed; the affected connection pool was cleared.");
            }
            finally
            {
                _viewerContextKeys.Clear();
                await connection.DisposeAsync();
            }
        }

        // #234: inside a transaction, metadata reads (columns, tables, views) use the transaction's connection.
        // A second connection would wait on locks the transaction itself holds (TRUNCATE takes Sch-M) until
        // the command timed out. SQL Server requires a command on that connection to carry the transaction.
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
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        private async Task<(SqlConnection, bool isShared)> GetConnectionAsync(CancellationToken cancellationToken = default)
        {
            if (_transactionalConnection != null)
            {
                // COMPAT_BREAK: 0.24 — the driver ran the command outside any transaction, so it stayed saved after a failed COMMIT.
                if (TransactionEnded)
                    throw new ExecutionException("SQL Server ended the transaction because of an earlier error, and nothing in it was saved. Use ROLLBACK before you continue.");
                return (_transactionalConnection, true);
            }
            if (string.IsNullOrWhiteSpace(_connectionString))
                throw new ExecutionException("Connection string is missing for SQL Server data source.");
            var conn = new SqlConnection(_connectionString);
            try
            {
                await ConnectorRetryPolicy.ForSqlServer(_logger)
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
                throw ConnectorExceptionWrapper.WrapOrCancel("SQL Server", ex, EffectiveCancellationToken(cancellationToken));
            }
        }

        public async Task TruncateAsync()
            => await TruncateAsync(CancellationToken.None);

        private async Task TruncateAsync(CancellationToken cancellationToken)
        {
            if (_context != null && _context.IsWhatIf) return;
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for SQL Server truncate.");

            await foreach (var _ in ExecuteRawSql(
                $"TRUNCATE TABLE {QuoteIdentifier(_tableName)}",
                null,
                cancellationToken))
            {
            }
        }

        /// <summary>
        /// Brackets each part of a multi-part name. A part already delimited by <c>[...]</c> or <c>"..."</c> keeps its
        /// text, and an omitted part (<c>tempdb..#t</c>) stays empty, so the statement names the same object as
        /// SqlBulkCopy and the column lookup do.
        /// </summary>
        internal static string QuoteIdentifier(string name)
        {
            var parts = new List<string>();
            var part = new System.Text.StringBuilder();
            var omitted = true;
            for (var i = 0; i < name.Length; i++)
            {
                var c = name[i];
                if (c == '.')
                {
                    parts.Add(omitted && part.Length == 0 ? "" : Bracket(part.ToString()));
                    part.Clear();
                    omitted = true;
                    continue;
                }
                omitted = false;
                if ((c == '[' || c == '"') && part.Length == 0)
                {
                    var close = c == '[' ? ']' : '"';
                    var end = i + 1;
                    var text = new System.Text.StringBuilder();
                    while (end < name.Length)
                    {
                        if (name[end] == close)
                        {
                            if (end + 1 < name.Length && name[end + 1] == close) { text.Append(close); end += 2; continue; }
                            break;
                        }
                        text.Append(name[end++]);
                    }
                    if (end < name.Length && (end + 1 == name.Length || name[end + 1] == '.'))
                    {
                        part.Append(text);
                        i = end;
                        continue;
                    }
                }
                part.Append(c);
            }
            parts.Add(omitted && part.Length == 0 ? "" : Bracket(part.ToString()));
            return string.Join(".", parts);

            static string Bracket(string text) => $"[{text.Replace("]", "]]")}]";
        }

        public async ValueTask DisposeAsync()
        {
            if (_activeTransaction != null)
            {
                try
                {
                    await RollbackAsync();
                }
                catch (ExecutionException ex)
                {
                    _logger.Debug("SQL Server rollback during disposal: {Message}", ex.Message);
                    // Rollback can report a zombie transaction after cancellation, timeout, or a
                    // killed session. RollbackAsync has already cleared/evicted and disposed the
                    // connection in its finally path, so disposal remains idempotent.
                }
            }
            else if (_transactionalConnection != null) await ReleaseTransactionalConnectionAsync();
            _activeTransaction = null;
            _transactionalConnection = null;
        }

        /// <summary>
        /// Calls a stored procedure on this connection, inside the open transaction if there is one.
        /// SQL Server describes the procedure's parameters, so OUTPUT values keep their types.
        /// </summary>
        public async Task<ProcedureCallResult> ExecuteProcedureAsync(
            string procedureName, IReadOnlyList<ProcedureArgument> arguments, CancellationToken cancellationToken)
        {
            StoredProcedureCall.ValidateName(procedureName);
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                await using var cmd = CreateCommand(procedureName, conn);
                if (_activeTransaction != null) cmd.Transaction = _activeTransaction;
                return await StoredProcedureCall.RunAsync(
                    cmd, c => SqlCommandBuilder.DeriveParameters((SqlCommand)c), arguments, value => value, effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("SQL Server", ex, effectiveCancellationToken);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        private SqlCommand CreateCommand(string sql, SqlConnection conn)
        {
            var cmd = new SqlCommand(sql, conn);
            cmd.CommandTimeout = _commandTimeout;
            return cmd;
        }

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);

        // SQL Server's TIMESTAMP is a row version, not a time.
        private static string? SqlServerTypeName(string name, System.Data.DataRow? column) =>
            name.Equals("timestamp", StringComparison.OrdinalIgnoreCase) ? "BINARY(8)" : null;

        private static bool ShouldWrapProviderException(Exception ex) =>
            ex is SqlException or InvalidOperationException;
    }
}
