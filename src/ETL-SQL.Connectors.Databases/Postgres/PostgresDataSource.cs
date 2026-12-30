using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using Npgsql;

namespace ETL_SQL.Connectors.Postgres
{
    /// <summary>
    /// Data source implementation for PostgreSQL.
    /// Supports high-performance batch operations via COPY and transaction management.
    /// </summary>
    public partial class PostgresDataSource : IDatabaseSource, ITransactionalDataSource, ICheckedReplacement, IRowChanges
    {
        private readonly string _connectionString;
        private readonly string? _tableName;
        private readonly Dictionary<string, string>? _options;
        private readonly ILogger _logger;
        private readonly IExecutionContext? _context;
        private readonly int _commandTimeout;
        private NpgsqlConnection? _transactionalConnection;
        private NpgsqlTransaction? _activeTransaction;

        /// <summary>
        /// Initializes a new instance of the <see cref="PostgresDataSource"/> class.
        /// </summary>
        /// <param name="connectionString">The PostgreSQL connection string.</param>
        /// <param name="tableName">The target table name (optional for raw SQL).</param>
        /// <param name="options">The options used to create this data source.</param>
        /// <param name="logger">The logger instance.</param>
        public PostgresDataSource(IExecutionContext context, string connectionString, string? tableName = null, Dictionary<string, string>? options = null)
        {
            _context = context;
            _logger = context.Logger;
            if (options != null && options.TryGetValue("SEARCH_PATH", out var searchPath))
            {
                var normalizedSearchPath = DatabaseConnectionStringBuilder.ValidateAndNormalizePostgresSearchPath(searchPath);
                if (!string.IsNullOrWhiteSpace(connectionString))
                {
                    var builder = new NpgsqlConnectionStringBuilder(connectionString);
                    if (string.IsNullOrEmpty(builder.SearchPath))
                    {
                        builder.SearchPath = normalizedSearchPath;
                        connectionString = builder.ConnectionString;
                    }
                }
            }
            _connectionString = connectionString;
            _tableName = tableName;
            _options = options;
            _commandTimeout = ConnectorTimeouts.ResolveCommandTimeoutSeconds(context, options);

            // Security Hardening: egress control
            var host = PostgresConnector.GetHostStatic(connectionString, options);
            if (host != null) ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer.EnforceEnterpriseHost(context, host);
        }

        public string ConnectionString => _connectionString;
        public string Path => "POSTGRES";

        /// <summary>Server and database for lineage labelling. Credentials are never read out.</summary>
        public (string? Server, string? Database) GetLineageLocation()
        {
            try
            {
                var builder = new NpgsqlConnectionStringBuilder(_connectionString);
                return (
                    string.IsNullOrEmpty(builder.Host) ? null : builder.Host,
                    string.IsNullOrEmpty(builder.Database) ? null : builder.Database);
            }
            catch { return (null, null); }
        }

        public string Dialect => "POSTGRES";
        public bool SupportsSqlPushdown => true;
        public Dictionary<string, string>? Options => _options;
        public string ConnectorType => "POSTGRES";
        public WriteContract Writes => PostgresConnector.Contract;
        public ETL_SQL.Data.ICatalogMetadataProvider? GetCatalogProvider() => new PostgresCatalogProvider(_connectionString);

        public IDataSource WithTable(string tableName)
        {
            var ds = new PostgresDataSource(_context!, _connectionString, tableName, _options);
            ds._transactionalConnection = _transactionalConnection;
            ds._activeTransaction = _activeTransaction;
            return ds;
        }

        public async Task<string> GetVersionAsync()
        {
            var (conn, isShared) = await GetConnectionAsync();
            try
            {
                await using var cmd = CreateCommand("SELECT version()", conn);
                if (_activeTransaction != null) cmd.Transaction = _activeTransaction;
                var result = await cmd.ExecuteScalarAsync();
                return result?.ToString() ?? "Unknown PostgreSQL Version";
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        public HashSet<string> GetSupportedFunctions() => PostgresSyntax.Functions;

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(
                ReadBatchesCore(batchSize, cancellationToken),
                "PostgreSQL",
                ShouldWrapProviderException);

        private async IAsyncEnumerable<DataTable> ReadBatchesCore(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for Postgres data source read.");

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

                var types = DeclaredColumns.Of(reader, (name, _) => PostgresTypeName(name), sizesInName: true);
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
                        row[i] = reader.IsDBNull(i) ? null : MapPostgresValue(reader, i);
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

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            WriteAsync(batches, append, cancellationToken);

        public async Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (_context != null && _context.IsWhatIf) return WriteResult.NotStated;
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for Postgres data source write.");

            return append
                ? await AppendRowsAsync(batches, effectiveCancellationToken)
                : await ReplaceRowsAsync(batches, null, effectiveCancellationToken);
        }

        public Task<WriteResult> ReplaceAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck check, CancellationToken cancellationToken)
        {
            if (_context != null && _context.IsWhatIf) return Task.FromResult(WriteResult.NotStated);
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for Postgres data source write.");
            return ReplaceRowsAsync(batches, check, EffectiveCancellationToken(cancellationToken));
        }

        private const string ReplaceSavepoint = "etlsql_replace";

        /// <summary>
        /// #260: empties the table and writes the new rows as one unit. Without an open transaction it uses its own
        /// connection and transaction; inside the script's transaction a savepoint brings the previous rows back, so a
        /// caught failure followed by COMMIT keeps them.
        /// </summary>
        private Task<WriteResult> ReplaceRowsAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck? check, CancellationToken cancellationToken) =>
            AllOrNothingAsync(source => source.EmptyAndFillAsync(batches, check, cancellationToken), rowChanges: false, cancellationToken);

        private async Task<WriteResult> AllOrNothingAsync(Func<PostgresDataSource, Task<WriteResult>> write, bool rowChanges, CancellationToken cancellationToken)
        {
            if (_activeTransaction is { } open)
            {
                try
                {
                    await open.SaveAsync(ReplaceSavepoint, cancellationToken);
                }
                catch (Exception ex) when (ShouldWrapProviderException(ex))
                {
                    throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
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
                await open.ReleaseAsync(ReplaceSavepoint, cancellationToken);
                return written;
            }

            await using var own = (PostgresDataSource)WithTable(_tableName!);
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
                await using (var level = CreateCommand("SELECT current_setting('transaction_isolation') IN ('read committed', 'read uncommitted')", conn))
                {
                    level.Transaction = _activeTransaction;
                    // Such a transaction goes on seeing the rows from its start, so it cannot notice a change.
                    if (await level.ExecuteScalarAsync(cancellationToken) is false)
                        throw new ExecutionException("PostgreSQL connector error: this statement rewrites the table and must see its latest rows, which a transaction with isolation level REPEATABLE READ or SERIALIZABLE does not. No changes were made. Use READ COMMITTED, or run the statement outside the transaction.");
                }
                await using var command = CreateCommand($"LOCK TABLE {QuoteIdentifier(_tableName!)} IN ACCESS EXCLUSIVE MODE", conn);
                command.Transaction = _activeTransaction;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("PostgreSQL", ex, cancellationToken);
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
            return await AppendRowsAsync(batches, cancellationToken);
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
                _logger.Warning("PostgreSQL could not undo a failed write; the server discards it when the connection closes: {Message}", ex.Message);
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
                if (IsServerRefusal(ex)) throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
                if (rowChanges) throw RowChangeSql.UnknownOutcome("PostgreSQL");
                // No transient kind: a retry could replace the table a second time.
                throw new ExecutionException(
                    "PostgreSQL connector error: the connection was lost while the table replacement was being committed, so its outcome is unknown. "
                    + "The table holds either the previous rows or the whole new result. Check it before you run the statement again.");
            }
            finally
            {
                await _activeTransaction!.DisposeAsync();
                if (_transactionalConnection != null) await _transactionalConnection.DisposeAsync();
                _activeTransaction = null;
                _transactionalConnection = null;
            }
        }

        /// <summary>The server answered and said no, so nothing was committed. Classes 08 and 57 are lost connections and shutdowns.</summary>
        private static bool IsServerRefusal(Exception ex) =>
            ex is PostgresException { SqlState: { } state }
            && !state.StartsWith("08", StringComparison.Ordinal) && !state.StartsWith("57", StringComparison.Ordinal);

        private async Task<WriteResult> AppendRowsAsync(IAsyncEnumerable<DataTable> batches, CancellationToken effectiveCancellationToken)
        {
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            NpgsqlCopyTextWriter? writer = null;
            IReadOnlyCollection<string> columns = [];
            var counting = RowCounting.EveryRowOrNone;
            NpgsqlTransaction? own = null;
            long sent = 0, before = 0;
            try
            {
                await foreach (var batch in batches.WithCancellation(effectiveCancellationToken))
                {
                    if (batch.Rows.Count == 0) continue;

                    if (writer == null)
                    {
                        counting = await HowToCountAsync(conn, effectiveCancellationToken);
                        if (counting == RowCounting.AskServer)
                        {
                            if (_activeTransaction == null) own = await conn.BeginTransactionAsync(effectiveCancellationToken);
                            before = await InsertedRowsAsync(conn, own, effectiveCancellationToken);
                        }
                        // A column name is data here. An embedded quote is doubled so it stays
                        // inside the identifier.
                        columns = batch.ColumnNames.ToList();
                        var cols = string.Join(", ", batch.ColumnNames.Select(c => $"\"{c.Replace("\"", "\"\"")}\""));
                        writer = (NpgsqlCopyTextWriter)await conn.BeginTextImportAsync(
                            $"COPY {QuoteIdentifier(_tableName!)} ({cols}) FROM STDIN",
                            effectiveCancellationToken);
                    }

                    foreach (var row in batch.Rows)
                    {
                        var values = batch.ColumnNames.Select(key =>
                        {
                            var val = row[key];
                            if (val == null || val == DBNull.Value) return "\\N";
                            var s = FormatCopyValue(val);
                            return EscapeCopyText(s);
                        });
                        await writer.WriteLineAsync(string.Join("\t", values).AsMemory(), effectiveCancellationToken);
                    }
                    sent += batch.Rows.Count;
                }

                if (writer != null)
                {
                    // Disposing completes the COPY; the server reports bad values here.
                    var completing = writer;
                    writer = null;
                    await completing.DisposeAsync();
                }

                var result = new WriteResult(counting switch
                {
                    RowCounting.EveryRowOrNone => sent,
                    RowCounting.AskServer => await InsertedRowsAsync(conn, own, effectiveCancellationToken) - before,
                    _ => null
                });
                result.RequireAll(ConnectorType, sent);
                if (own != null) await own.CommitAsync(effectiveCancellationToken);
                return result;
            }
            catch (PostgresException pg) when (!string.IsNullOrEmpty(pg.Where))
            {
                throw ConnectorExceptionWrapper.Wrap("PostgreSQL",
                    new InvalidOperationException(DescribeCopyError(pg.SqlState, pg.MessageText, pg.Where, _tableName!, columns)));
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
            }
            finally
            {
                if (writer != null)
                {
                    // Still open means the source or a value failed partway. Disposing would complete
                    // the COPY and commit the rows already sent, so cancel first and nothing lands.
                    try { await writer.CancelAsync(); }
                    catch (Exception cancelEx) when (cancelEx is NpgsqlException or InvalidOperationException)
                    {
                        // A broken connection cannot commit the COPY either. Keep the original
                        // failure as the one the caller sees.
                        _logger.Debug("PostgreSQL COPY cancel after a failed write: {Message}", cancelEx.Message);
                    }
                    try { await writer.DisposeAsync(); }
                    catch (Exception disposeEx) when (disposeEx is NpgsqlException or InvalidOperationException)
                    {
                        // #234: after the cancel the COPY has already ended, and disposing reports it. Thrown
                        // from this finally, that replaced the failure that stopped the write (in a CATCH
                        // block, ERROR_MESSAGE() showed "The COPY operation has already ended").
                        _logger.Debug("PostgreSQL COPY cleanup after a failed write: {Message}", disposeEx.Message);
                    }
                }
                if (own != null) await own.DisposeAsync();
                if (!isShared) await conn.DisposeAsync();
            }
        }

        public IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null) =>
            ExecuteRawSql(sql, parameters, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql,
            IEnumerable<object?>? parameters,
            CancellationToken cancellationToken) =>
            ExecuteRawSql(sql, parameters, new RawSqlExecutionOptions(AllowBareQuestionMark: true), cancellationToken);

        public IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql,
            IEnumerable<object?>? parameters,
            bool allowBareQuestionMark,
            CancellationToken cancellationToken) =>
            ExecuteRawSql(sql, parameters, new RawSqlExecutionOptions(AllowBareQuestionMark: allowBareQuestionMark), cancellationToken);

        public IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql,
            IEnumerable<object?>? parameters,
            RawSqlExecutionOptions options,
            CancellationToken cancellationToken = default) =>
            ConnectorExceptionWrapper.WrapAsync(
                ExecuteRawSqlCore(sql, parameters, options.AllowBareQuestionMark, options.TimeoutSeconds, cancellationToken),
                "PostgreSQL",
                ShouldWrapProviderException,
                ClassifyTransientException);

        private static TransientFailureKind ClassifyTransientException(Exception ex)
        {
            if (ex is PostgresException pgEx)
            {
                if (pgEx.SqlState == "40001") return TransientFailureKind.SerializationFailure;
                if (pgEx.SqlState != null && pgEx.SqlState.StartsWith("08", StringComparison.Ordinal))
                    return TransientFailureKind.ConnectionLost;
            }
            return ConnectorExceptionWrapper.ClassifyTransportLoss(ex);
        }

        private async IAsyncEnumerable<DataTable> ExecuteRawSqlCore(
            string sql,
            IEnumerable<object?>? parameters = null,
            bool allowBareQuestionMark = true,
            int? timeoutSeconds = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);

            void NoticeHandler(object sender, NpgsqlNoticeEventArgs e)
            {
                _logger.WriteLine(e.Notice.MessageText, ConsoleColor.Cyan);
            }

            conn.Notice += NoticeHandler;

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
                        var pName = $"p{paramCount++}";
                        if (param is string strVal)
                        {
                            cmd.Parameters.Add(new NpgsqlParameter(pName, NpgsqlTypes.NpgsqlDbType.Unknown) { Value = strVal });
                        }
                        else if (param is DateTimeOffset dto)
                        {
                            cmd.Parameters.Add(new NpgsqlParameter(pName, NpgsqlTypes.NpgsqlDbType.TimestampTz)
                            {
                                Value = NormalizeDateTimeOffset(dto)
                            });
                        }
                        else
                        {
                            cmd.Parameters.AddWithValue(pName, param ?? DBNull.Value);
                        }
                    }
                }

                if (paramCount > 0)
                {
                    cmd.CommandText = ETL_SQL.Core.Common.ParameterUtility.ProcessParameters(
                        cmd.CommandText, "@", ETL_SQL.Core.Common.SqlParameterDialect.Postgres, paramCount, allowBareQuestionMark);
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

                    var types = DeclaredColumns.Of(reader, (name, _) => PostgresTypeName(name), sizesInName: true);
                    var currentBatch = new DataTable { ResultSetIndex = resultSetIndex };
                    currentBatch.SetColumns(columns);
                    currentBatch.Schema.SetTypes(types);

                    while (await reader.ReadAsync(effectiveCancellationToken))
                    {
                        var row = currentBatch.NewRow();
                        for (int i = 0; i < reader.FieldCount; i++)
                        {
                            row[i] = reader.IsDBNull(i) ? null : MapPostgresValue(reader, i);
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
            }
            finally
            {
                conn.Notice -= NoticeHandler;
                if (!isShared) await conn.DisposeAsync();
            }
        }

        /// <summary>
        /// Says which rule failed, and in which line and column (#593). From the server's context it takes only the line number
        /// and names that the caller gives. The server's message itself stays, without quoted values for class 22.
        /// </summary>
        internal static string DescribeCopyError(string? sqlState, string message, string where, string table, IEnumerable<string> columns)
        {
            // Quotes hold names of constraints, columns and tables, except in class 22.
            if (sqlState?.StartsWith("22", StringComparison.Ordinal) == true)
                message = QuotedValue().Replace(message, "(value not shown)");

            // "COPY orders, line 2, column id: ..." The words depend on the language of the server.
            var name = table[(table.LastIndexOf('.') + 1)..].Trim('"');
            var place = $"COPY {name}";
            var options = RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            var line = Regex.Match(where, $@"^COPY {Regex.Escape(name)}, \D{{0,20}}?(?<line>\d+)", options);
            if (line.Success)
            {
                place += $", line {line.Groups["line"].Value}";
                var rest = where[(line.Index + line.Length)..];
                var column = columns.FirstOrDefault(c => Regex.IsMatch(rest, $@"\A, \p{{L}}+ {Regex.Escape(c)}(?=:|\r?$)", options));
                if (column != null) place += $", column {column}";
            }
            return $"{sqlState}: {message} ({place})";
        }

        [GeneratedRegex("[\"\u00AB\u00BB\u201C\u201D\u201E].*[\"\u00AB\u00BB\u201C\u201D\u201E]|[\"\u00AB\u00BB\u201C\u201D\u201E].*$|(?<=: )0x.*$", RegexOptions.Singleline)]
        private static partial Regex QuotedValue();

        /// <summary>The declaration for a PostgreSQL type name, which has its sizes inside: <c>timestamp(3) without time zone</c>.</summary>
        internal static string? PostgresTypeName(string name)
        {
            var open = name.IndexOf('(');
            var close = name.IndexOf(')', open + 1);
            var size = open >= 0 && close > open ? name[open..(close + 1)] : "";
            return (size.Length == 0 ? name : name.Remove(open, size.Length)) switch
            {
                "character varying" => "VARCHAR" + size,
                "character" => "CHAR" + size,
                // Without a precision, or with a scale below zero, the column holds more than DECIMAL(p,s) can say.
                "numeric" => size.Contains('-') ? "DECIMAL" : "DECIMAL" + size,
                "timestamp without time zone" => "DATETIME",
                "timestamp with time zone" => "DATETIMEOFFSET",
                "time without time zone" => "TIME",
                "time with time zone" or "interval" => DeclaredColumns.None,
                _ => null
            };
        }

        internal static object MapPostgresValue(System.Data.Common.DbDataReader reader, int ordinal)
        {
            var providerType = reader.GetDataTypeName(ordinal);
            ExecutionException Unsupported() => new(
                $"PostgreSQL column '{reader.GetName(ordinal)}' contains an unsupported {providerType} value. Convert it in the source query.");

            // COMPAT_BREAK: 0.25
            if (providerType.EndsWith("[]", StringComparison.Ordinal)) throw Unsupported();
            object value;
            try
            {
                value = reader.GetValue(ordinal);
                // Npgsql also uses the CLR endpoints for infinity. Only the wire values distinguish them.
                if (providerType == "date" && (value is DateOnly d && (d == DateOnly.MinValue || d == DateOnly.MaxValue)
                    || value is DateTime day && (day == DateTime.MinValue || day == DateTime.MaxValue.Date))
                    && reader.GetFieldValue<int>(ordinal) is int.MinValue or int.MaxValue)
                    throw Unsupported();
                if (providerType is "timestamp with time zone" or "timestamp without time zone" or "timestamp" or "timestamptz"
                    && value is DateTime stamp && (stamp == DateTime.MinValue || stamp == DateTime.MaxValue)
                    && reader.GetFieldValue<long>(ordinal) is long.MinValue or long.MaxValue)
                    throw Unsupported();
                if (providerType == "interval" && value is TimeSpan span && (span < TimeSpan.Zero || span.Days > 0))
                    throw Unsupported();
            }
            catch (Exception ex) when (ex is OverflowException or InvalidCastException or FormatException or ArgumentOutOfRangeException)
            {
                throw Unsupported();
            }
            // The engine's TIME is a TimeSpan. The default text of a TimeOnly has no seconds (#592).
            if (value is TimeOnly time) return time.ToTimeSpan();

            if (providerType.Equals("timestamp with time zone", StringComparison.OrdinalIgnoreCase)
                || providerType.Equals("timestamptz", StringComparison.OrdinalIgnoreCase))
            {
                if (value is DateTime dateTime)
                    return new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc));
                if (value is DateTimeOffset offset) return offset.ToUniversalTime();
            }
            return value;
        }

        // COPY text format treats backslash as an escape: \N is NULL and \t, \n, \r are control
        // characters. Escape the backslash first, then the delimiter and line breaks, so every value
        // (a Windows path, text with tabs or newlines, a literal \N) arrives exactly as written.
        internal static string EscapeCopyText(string value) => value
            .Replace("\\", "\\\\")
            .Replace("\t", "\\t")
            .Replace("\n", "\\n")
            .Replace("\r", "\\r");

        internal static string FormatCopyValue(object value) => value switch
        {
            // bytea hex input format. EscapeCopyText then doubles the backslash for COPY.
            byte[] bytes => "\\x" + Convert.ToHexString(bytes),
            ReadOnlyMemory<byte> memory => "\\x" + Convert.ToHexString(memory.Span),
            DateTimeOffset offset => offset.UtcDateTime.ToString(
                "yyyy-MM-dd HH:mm:ss.ffffff+00", System.Globalization.CultureInfo.InvariantCulture),
            DateOnly dateOnly => dateOnly.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            TimeOnly time => time.ToString("HH:mm:ss.ffffff", System.Globalization.CultureInfo.InvariantCulture),
            // PostgreSQL rounds a seventh digit, so the last moment of a day became 24:00. Over a day, only an INTERVAL holds it.
            TimeSpan time => (time.Days == 0 ? "" : $"{time.Days} days ") + (time < TimeSpan.Zero ? "-" : "")
                + time.ToString(@"hh\:mm\:ss\.ffffff", System.Globalization.CultureInfo.InvariantCulture),
            DateTime dateTime => dateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff",
                System.Globalization.CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };

        private static DateTime NormalizeDateTimeOffset(DateTimeOffset value) => value.UtcDateTime;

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
                throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
            }
        }

        public Task<IEnumerable<string>> GetTablesAsync()
            => GetTablesAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetTablesAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            try
            {
                return await ReadMetadataAsync("SELECT table_schema, table_name FROM information_schema.tables WHERE table_schema NOT IN ('information_schema', 'pg_catalog') AND table_type = 'BASE TABLE'", async (reader, ct) =>
                {
                    var tables = new List<string>();
                    while (await reader.ReadAsync(ct))
                    {
                        var schema = reader.GetString(0);
                        var table = reader.GetString(1);
                        tables.Add(schema == "public" ? table : $"{schema}.{table}");
                    }
                    return tables.Distinct();
                }, effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
            }
        }

        public Task<IEnumerable<string>> GetViewsAsync()
            => GetViewsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetViewsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            try
            {
                return await ReadMetadataAsync("SELECT table_schema, table_name FROM information_schema.tables WHERE table_schema NOT IN ('information_schema', 'pg_catalog') AND table_type = 'VIEW'", async (reader, ct) =>
                {
                    var views = new List<string>();
                    while (await reader.ReadAsync(ct))
                    {
                        var schema = reader.GetString(0);
                        var table = reader.GetString(1);
                        views.Add(schema == "public" ? table : $"{schema}.{table}");
                    }
                    return views.Distinct();
                }, effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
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
                throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
            }
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public async Task BeginTransactionAsync()
        {
            if (_activeTransaction != null) return;
            var conn = new NpgsqlConnection(_connectionString);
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
                throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
            }
        }

        /// <summary>
        /// Starts the transaction that carries asserted viewer values and installs them with
        /// parameterized set_config(..., true). PostgreSQL still authenticates the connection's
        /// service credential; this method never executes SET ROLE or derives a role from claims.
        /// </summary>
        public async Task BeginVerifiedViewerContextAsync(
            VerifiedViewerContext viewerContext,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(viewerContext);
            if (_activeTransaction is not null)
                throw new ExecutionException("Verified viewer context requires a fresh PostgreSQL transaction.");

            var conn = new NpgsqlConnection(_connectionString);
            try
            {
                await conn.OpenAsync(cancellationToken);
                _transactionalConnection = conn;
                _activeTransaction = await conn.BeginTransactionAsync(cancellationToken);

                await using (var identityCommand = CreateCommand("SELECT session_user", conn))
                {
                    identityCommand.Transaction = _activeTransaction;
                    var authenticatedIdentity = Convert.ToString(
                        await identityCommand.ExecuteScalarAsync(cancellationToken));
                    if (!string.Equals(authenticatedIdentity, viewerContext.ExecutingCredentialId,
                        StringComparison.Ordinal))
                    {
                        throw new ExecutionException(
                            "The PostgreSQL identity does not match the viewer context executing credential.");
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
                    values[$"etlsql.claim_{key.ToLowerInvariant().Replace('-', '_')}"] = value;

                foreach (var (name, value) in values)
                {
                    await using var command = CreateCommand("SELECT set_config(@name, @value, true)", conn);
                    command.Transaction = _activeTransaction;
                    command.Parameters.AddWithValue("name", name);
                    command.Parameters.AddWithValue("value", value);
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
            }
            catch (Exception ex)
            {
                try
                {
                    if (_activeTransaction is not null)
                        await _activeTransaction.RollbackAsync(CancellationToken.None);
                }
                finally
                {
                    if (_activeTransaction is not null) await _activeTransaction.DisposeAsync();
                    await conn.DisposeAsync();
                    _activeTransaction = null;
                    _transactionalConnection = null;
                }
                if (ShouldWrapProviderException(ex))
                    throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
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
                throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
            }
            finally
            {
                await _activeTransaction.DisposeAsync();
                if (_transactionalConnection != null) await _transactionalConnection.DisposeAsync();
                _activeTransaction = null;
                _transactionalConnection = null;
            }
        }

        public async Task RollbackAsync()
        {
            if (_activeTransaction == null) return;
            try
            {
                await _activeTransaction.RollbackAsync();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
            }
            finally
            {
                await _activeTransaction.DisposeAsync();
                if (_transactionalConnection != null) await _transactionalConnection.DisposeAsync();
                _activeTransaction = null;
                _transactionalConnection = null;
            }
        }

        // #234: inside a transaction, metadata reads (columns, tables, views) use the transaction's connection.
        // A second connection would wait on locks the transaction itself holds (TRUNCATE takes ACCESS
        // EXCLUSIVE), until the command timed out. A savepoint keeps a failed read, such as a table that does
        // not exist yet, from aborting the transaction, which PostgreSQL does on any failed statement.
        private async Task<T> ReadMetadataAsync<T>(
            string sql,
            Func<System.Data.Common.DbDataReader, CancellationToken, Task<T>> read,
            CancellationToken cancellationToken)
        {
            var (conn, isShared) = await GetConnectionAsync(cancellationToken);
            try
            {
                await using var cmd = CreateCommand(sql, conn);
                if (!isShared || _activeTransaction is null)
                {
                    await using var plainReader = await cmd.ExecuteReaderAsync(cancellationToken);
                    return await read(plainReader, cancellationToken);
                }

                cmd.Transaction = _activeTransaction;
                await _activeTransaction.SaveAsync(MetadataSavepoint, cancellationToken);
                T result;
                try
                {
                    await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
                        result = await read(reader, cancellationToken);
                }
                catch
                {
                    await _activeTransaction.RollbackAsync(MetadataSavepoint, CancellationToken.None);
                    throw;
                }
                await _activeTransaction.ReleaseAsync(MetadataSavepoint, cancellationToken);
                return result;
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        private const string MetadataSavepoint = "etlsql_metadata";

        private async Task<(NpgsqlConnection, bool isShared)> GetConnectionAsync(CancellationToken cancellationToken = default)
        {
            if (_transactionalConnection != null) return (_transactionalConnection, true);
            var conn = new NpgsqlConnection(_connectionString);
            try
            {
                await ConnectorRetryPolicy.ForPostgres(_logger)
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
                throw ConnectorExceptionWrapper.Wrap("PostgreSQL", ex);
            }
        }

        public async Task TruncateAsync()
            => await TruncateAsync(CancellationToken.None);

        private async Task TruncateAsync(CancellationToken cancellationToken)
        {
            if (_context != null && _context.IsWhatIf) return;
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for Postgres truncate.");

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
                if (p.StartsWith('"') && p.EndsWith('"') && p.Length >= 2)
                {
                    var unquoted = p.Substring(1, p.Length - 2).Replace("\"", "\"\"");
                    return $"\"{unquoted}\"";
                }
                // For Postgres, we only quote if the identifier contains special characters 
                // that REQUIRE quoting. This prevents accidental case-sensitivity issues.
                bool needsQuoting = p.Any(c => !char.IsLetterOrDigit(c) && c != '_');
                return needsQuoting ? $"\"{p.Replace("\"", "\"\"")}\"" : p;
            }));
        }

        public async ValueTask DisposeAsync()
        {
            if (_activeTransaction != null) await RollbackAsync();
            if (_transactionalConnection != null) await _transactionalConnection.DisposeAsync();
            _activeTransaction = null;
            _transactionalConnection = null;
        }

        private NpgsqlCommand CreateCommand(string sql, NpgsqlConnection conn)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = _commandTimeout;
            return cmd;
        }

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);

        private static bool ShouldWrapProviderException(Exception ex) =>
            ex is NpgsqlException or InvalidOperationException;
    }
}
