using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using Microsoft.Data.Sqlite;

namespace ETL_SQL.Connectors.Sqlite
{
    public class SqliteDataSource : IDatabaseSource, ITransactionalDataSource, IDataQualityRetentionPruner, INativeParameterBinding,
        IPushdownSemanticsCapability
    {
        private readonly string _connectionString;
        private readonly bool _inMemory;
        private readonly string? _tableName;
        private readonly Dictionary<string, string>? _options;
        private readonly IExecutionContext? _context;
        private readonly int _commandTimeout;
        private readonly string? _journalMode;
        private readonly int? _busyTimeoutMs;
        private readonly TransactionState _transactionState;
        private readonly bool _ownsTransactionState;

        private static readonly HashSet<string> AllowedJournalModes = new(StringComparer.OrdinalIgnoreCase)
        {
            "DELETE", "TRUNCATE", "PERSIST", "WAL", "MEMORY", "OFF"
        };

        internal static string ValidateJournalMode(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw new ExecutionException("SQLITE JOURNAL_MODE must be one of: DELETE, TRUNCATE, PERSIST, WAL, MEMORY, OFF.");

            var trimmed = raw.Trim();
            if (!AllowedJournalModes.Contains(trimmed))
                throw new ExecutionException($"Invalid SQLITE JOURNAL_MODE '{trimmed}'. Allowed values: DELETE, TRUNCATE, PERSIST, WAL, MEMORY, OFF.");

            return trimmed.ToUpperInvariant();
        }

        internal static int ValidateBusyTimeoutMs(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw) ||
                !int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var ms) ||
                ms < 0)
            {
                throw new ExecutionException("SQLITE BUSY_TIMEOUT_MS must be a non-negative integer.");
            }

            return ms;
        }

        private sealed class TransactionState
        {
            public SqliteConnection? Connection;
            public SqliteTransaction? Transaction;

            /// <summary>The name of an in-memory database that belongs to this connection only.</summary>
            public string MemoryName { get; } = "etlsql-" + Guid.NewGuid().ToString("N");
            /// <summary>Held open for as long as the ETL-SQL connection: SQLite drops an in-memory database with its last connection (#733).</summary>
            public SqliteConnection? KeepsMemory;
        }

        public SqliteDataSource(IExecutionContext context, string connectionString, string? tableName = null, Dictionary<string, string>? options = null)
            : this(context, connectionString, tableName, options, new TransactionState(), ownsTransactionState: true)
        {
        }

        private SqliteDataSource(IExecutionContext context, string connectionString, string? tableName,
            Dictionary<string, string>? options, TransactionState transactionState, bool ownsTransactionState)
        {
            _context = context;
            _tableName = tableName;
            _options = options;
            _transactionState = transactionState;
            _ownsTransactionState = ownsTransactionState;

            // Zero-Trust Path Resolution
            var builder = new SqliteConnectionStringBuilder(connectionString);
            if (!string.IsNullOrEmpty(builder.Password))
                throw new ExecutionException(
                    "SQLite PASSWORD is unsupported because this distribution does not ship SQLCipher. " +
                    "Use filesystem or volume encryption instead.");

            _commandTimeout = ConnectorTimeouts.ResolveCommandTimeoutSeconds(
                context,
                options,
                builder.DefaultTimeout > 0 ? builder.DefaultTimeout : 30);

            if (options != null && options.TryGetValue("JOURNAL_MODE", out var journalMode))
                _journalMode = ValidateJournalMode(journalMode);

            if (options != null && options.TryGetValue("BUSY_TIMEOUT_MS", out var busyTimeout))
                _busyTimeoutMs = ValidateBusyTimeoutMs(busyTimeout);

            string dbPath = builder.DataSource;
            if (builder.Mode != SqliteOpenMode.Memory
                && dbPath != ":memory:"
                && !string.IsNullOrEmpty(dbPath))
            {
                dbPath = context.ResolvePath(dbPath);
                builder.DataSource = dbPath;

                // ResolvePath validates the path for reading. A writable SQLite connection also
                // creates and modifies the file, so it passes the same script-immutability guard
                // file writers do: a database must not be created as, or over, a .etlsql/.py file.
                if (builder.Mode != SqliteOpenMode.ReadOnly)
                    context.SecurityService.ValidateWriteAccess(dbPath);
            }
            ConnectionString = builder.ConnectionString;

            _inMemory = builder.Mode == SqliteOpenMode.Memory || dbPath == ":memory:";
            if (_inMemory && (dbPath == ":memory:" || builder.Cache != SqliteCacheMode.Shared))
            {
                builder.DataSource = transactionState.MemoryName;
                builder.Mode = SqliteOpenMode.Memory;
                builder.Cache = SqliteCacheMode.Shared;
            }
            _connectionString = builder.ConnectionString;
        }

        /// <summary>
        /// As declared. A saved session keeps this text, so it must not name the in-memory database of a running one.
        /// </summary>
        public string ConnectionString { get; }
        public string Path => "SQLITE";
        public string Dialect => "SQLITE";
        public ETL_SQL.Core.Dialects.SqlDialect SqlDialect { get; } = new SqliteDialect();
        public bool SupportsSqlPushdown => true;

        /// <summary>
        /// SQLite has no exact decimal type. Its casts, arithmetic and aggregates use 64-bit integers
        /// or doubles, and a value's storage class decides how it compares, whatever the column
        /// declares. The engine therefore runs SQLite with its minimal execution profile
        /// (GitHub #188): it evaluates every query itself.
        /// </summary>
        public bool PreservesExactDecimal => false;
        public Dictionary<string, string>? Options => _options;
        public string ConnectorType => "SQLITE";
        public WriteContract Writes => SqliteConnector.Contract;

        /// <summary>
        /// Serves declared column types from <c>PRAGMA table_info</c>. Without this the metadata
        /// layer reports every SQLite column as <c>ANY</c>.
        /// </summary>
        public ETL_SQL.Data.ICatalogMetadataProvider? GetCatalogProvider() => new SqliteCatalogProvider(_connectionString);

        public IDataSource WithTable(string tableName)
        {
            return new SqliteDataSource(_context!, ConnectionString, tableName, _options,
                _transactionState, ownsTransactionState: false);
        }

        private async Task<(SqliteConnection Connection, bool IsShared)> GetConnectionAsync(CancellationToken cancellationToken = default)
        {
            if (_transactionState.Connection != null)
            {
                return (_transactionState.Connection, true);
            }
            var connection = new SqliteConnection(_connectionString);
            try
            {
                KeepMemory();
                var ct = EffectiveCancellationToken(cancellationToken);
                await connection.OpenAsync(ct);
                await ApplyConnectionPragmasAsync(connection, ct);
                return (connection, false);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                await connection.DisposeAsync();
                throw ConnectorExceptionWrapper.Wrap("SQLite", ex);
            }
        }

        private void KeepMemory()
        {
            if (!_inMemory) return;
            lock (_transactionState)
            {
                if (_transactionState.KeepsMemory != null) return;
                var keeper = new SqliteConnection(_connectionString);
                keeper.Open();
                _transactionState.KeepsMemory = keeper;
            }
        }

        private async Task ApplyConnectionPragmasAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            if (_busyTimeoutMs.HasValue)
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandTimeout = _commandTimeout;
                cmd.CommandText = $"PRAGMA busy_timeout = {_busyTimeoutMs.Value};";
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            if (_journalMode != null)
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandTimeout = _commandTimeout;
                cmd.CommandText = $"PRAGMA journal_mode = {_journalMode};";
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        public async Task<string> GetVersionAsync()
        {
            var (conn, isShared) = await GetConnectionAsync();
            try
            {
                using var cmd = CreateCommand("SELECT sqlite_version()", conn);
                if (_transactionState.Transaction != null) cmd.Transaction = _transactionState.Transaction;
                var result = await cmd.ExecuteScalarAsync(_context?.CancellationToken ?? CancellationToken.None);
                return result?.ToString() ?? "Unknown SQLite Version";
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("SQLite", ex);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        public HashSet<string> GetSupportedFunctions() => SqliteSyntax.Functions;

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(
                ReadBatchesCore(batchSize, cancellationToken),
                "SQLite",
                ShouldWrapProviderException);

        private async IAsyncEnumerable<DataTable> ReadBatchesCore(int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for SQLite data source read.");

            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            SqliteDeclaredTypeCheck? typeCheck = null;
            try
            {
                using var cmd = CreateCommand($"SELECT * FROM \"{_tableName.Replace("\"", "\"\"")}\"", conn);
                if (_transactionState.Transaction != null) cmd.Transaction = _transactionState.Transaction;
                using var reader = await cmd.ExecuteReaderAsync(EffectiveCancellationToken(cancellationToken));

                var columns = new List<string>();
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    columns.Add(reader.GetName(i));
                }
                typeCheck = SqliteDeclaredTypeCheck.For(reader, _tableName);

                var currentBatch = new DataTable();
                currentBatch.SetColumns(columns);

                var noRows = true;
                while (await reader.ReadAsync(EffectiveCancellationToken(cancellationToken)))
                {
                    noRows = false;
                    var row = currentBatch.NewRow();
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                        typeCheck?.Check(i, row[i]);
                    }
                    typeCheck?.EndRow();
                    await currentBatch.AddRowAsync(row);

                    if (currentBatch.Rows.Count >= batchSize)
                    {
                        yield return currentBatch;
                        currentBatch = new DataTable();
                        currentBatch.SetColumns(columns);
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
                // Here, so that a query that stops early or fails on such a value reports it too.
                typeCheck?.Report(_context);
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
                throw new ExecutionException("No table specified for SQLite data source write.");

            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            SqliteTransaction? trans = null;
            SqliteCommand? insertCmd = null;
            Dictionary<string, SqliteAffinity>? affinities = null;
            SqliteAffinity[]? columnAffinity = null;
            var written = new RowByRowCount(ConnectorType);

            try
            {
                if (!isShared)
                    trans = conn.BeginTransaction();

                // Integer fidelity (#188, PO P0): the declared types decide how each value is bound.
                affinities = (await ReadTableInfoAsync(conn, trans ?? _transactionState.Transaction, _tableName, effectiveCancellationToken))
                    .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => AffinityOf(g.First().DeclaredType), StringComparer.OrdinalIgnoreCase);

                // SQLite does not count what the triggers of a view do.
                if (await IsViewAsync(conn, trans ?? _transactionState.Transaction, _tableName, effectiveCancellationToken)) written.NotStated = true;

                if (!append)
                {
                    using var truncCmd = CreateCommand($"DELETE FROM \"{_tableName.Replace("\"", "\"\"")}\"", conn);
                    if (trans != null) truncCmd.Transaction = trans;
                    else if (_transactionState.Transaction != null) truncCmd.Transaction = _transactionState.Transaction;
                    await truncCmd.ExecuteNonQueryAsync(effectiveCancellationToken);
                }

                await foreach (var batch in batches.WithCancellation(effectiveCancellationToken))
                {
                    if (batch.Rows.Count == 0) continue;

                    if (insertCmd == null)
                    {
                        var colNames = batch.ColumnNames.ToList();
                        var cols = string.Join(", ", colNames.Select(c => $"\"{c.Replace("\"", "\"\"")}\""));
                        var pars = string.Join(", ", colNames.Select((c, idx) => $"$p{idx}"));
                        var insertSql = $"INSERT INTO \"{_tableName.Replace("\"", "\"\"")}\" ({cols}) VALUES ({pars})";
                        insertCmd = CreateCommand(insertSql, conn);
                        if (trans != null) insertCmd.Transaction = trans;
                        else if (_transactionState.Transaction != null) insertCmd.Transaction = _transactionState.Transaction;

                        for (int idx = 0; idx < colNames.Count; idx++)
                        {
                            insertCmd.Parameters.Add(new SqliteParameter($"$p{idx}", null));
                        }
                        columnAffinity = colNames
                            .Select(c => affinities.TryGetValue(c, out var a) ? a : SqliteAffinity.Blob)
                            .ToArray();
                    }

                    foreach (var row in batch.Rows)
                    {
                        for (int idx = 0; idx < batch.ColumnNames.Count; idx++)
                        {
                            var val = row[idx];
                            insertCmd.Parameters[idx].Value = val is DateOnly dateOnly
                                ? dateOnly.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                                : BindForAffinity(val, columnAffinity![idx], batch.ColumnNames[idx]);
                        }
                        written.Add(await insertCmd.ExecuteNonQueryAsync(effectiveCancellationToken));
                    }
                }

                var result = written.Result();
                if (trans != null)
                {
                    await trans.CommitAsync();
                }
                return result;
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("SQLite", ex); // disposing the transaction below rolls it back
            }
            finally
            {
                if (insertCmd != null) await insertCmd.DisposeAsync();
                if (trans != null) await trans.DisposeAsync();
                if (!isShared) await conn.DisposeAsync();
            }
        }

        private async Task<bool> IsViewAsync(SqliteConnection conn, SqliteTransaction? transaction, string name, CancellationToken cancellationToken)
        {
            using var command = CreateCommand(
                "SELECT EXISTS (SELECT 1 FROM (SELECT type, name FROM sqlite_master UNION ALL SELECT type, name FROM sqlite_temp_master) WHERE type = 'view' AND name = $name COLLATE NOCASE)", conn);
            command.Transaction = transaction;
            command.Parameters.Add(new SqliteParameter("$name", name));
            return (long)(await command.ExecuteScalarAsync(cancellationToken))! == 1;
        }

        public async Task TruncateAsync()
        {
            if (_context != null && _context.IsWhatIf) return;

            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for SQLite truncate.");

            var (conn, isShared) = await GetConnectionAsync();
            try
            {
                using var cmd = CreateCommand($"DELETE FROM \"{_tableName.Replace("\"", "\"\"")}\"", conn);
                if (_transactionState.Transaction != null) cmd.Transaction = _transactionState.Transaction;
                await cmd.ExecuteNonQueryAsync(_context?.CancellationToken ?? CancellationToken.None);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("SQLite", ex);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        public async Task<int> PruneDataQualityRowsAsync(
            string timestampColumn,
            DateTime cutoffUtc,
            string scopeColumn,
            string scopeValue,
            CancellationToken cancellationToken)
        {
            if (_context != null && _context.IsWhatIf) return 0;

            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for SQLite data-quality retention pruning.");

            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var table = _tableName.Replace("\"", "\"\"");
            var column = timestampColumn.Replace("\"", "\"\"");
            var statusColumn = ETL_SQL.Core.Quality.DataQualityColumns.Status.Replace("\"", "\"\"");
            var escapedScopeColumn = scopeColumn.Replace("\"", "\"\"");
            var existingColumns = await GetColumnsAsync(effectiveCancellationToken);
            bool hasStatusColumn = existingColumns.Any(c =>
                c.Equals(ETL_SQL.Core.Quality.DataQualityColumns.Status, StringComparison.OrdinalIgnoreCase));
            bool hasScopeColumn = existingColumns.Any(c =>
                c.Equals(scopeColumn, StringComparison.OrdinalIgnoreCase));
            if (!hasStatusColumn || !hasScopeColumn) return 0;

            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                var sql = $"DELETE FROM \"{table}\" WHERE \"{column}\" < $cutoff "
                    + $"AND \"{escapedScopeColumn}\" = $scope "
                    + $"AND \"{statusColumn}\" IN ($warned, $replayed, $discarded)";

                using var cmd = CreateCommand(sql, conn);
                if (_transactionState.Transaction != null) cmd.Transaction = _transactionState.Transaction;
                cmd.Parameters.Add(new SqliteParameter("$cutoff", cutoffUtc));
                cmd.Parameters.Add(new SqliteParameter("$scope", scopeValue));
                cmd.Parameters.Add(new SqliteParameter(
                    "$warned", ETL_SQL.Core.Quality.DataQualityColumns.WarnedStatus));
                cmd.Parameters.Add(new SqliteParameter(
                    "$replayed", ETL_SQL.Core.Quality.DataQualityColumns.ReplayedStatus));
                cmd.Parameters.Add(new SqliteParameter(
                    "$discarded", ETL_SQL.Core.Quality.DataQualityColumns.DiscardedStatus));
                return await cmd.ExecuteNonQueryAsync(effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("SQLite", ex);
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
            // A connection-level data source has no table yet, and declaring a connection probes it
            // for schema. Throwing here made CREATE CONNECTION ... AS SQLITE(...) fail outright
            // whenever the database had no table to bind to — including on a brand-new file, which
            // is the normal way to start. SQL Server and PostgreSQL both return nothing in this
            // position; SQLite was the outlier. Reading or writing without a table is still an
            // error, because those genuinely need one.
            if (string.IsNullOrEmpty(_tableName)) return Enumerable.Empty<string>();
            return await GetColumnsAsync(_tableName, cancellationToken);
        }

        public Task<IEnumerable<string>> GetColumnsAsync(string tableName)
            => GetColumnsAsync(tableName, CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                return (await ReadTableInfoAsync(conn, _transactionState.Transaction, tableName, effectiveCancellationToken))
                    .Select(c => c.Name)
                    .ToList();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("SQLite", ex);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        // PRAGMA table_info returns columns: cid, name, type, notnull, dflt_value, pk. Runs on the caller's
        // connection and transaction, so a write sees the table it is about to write.
        private async Task<List<(string Name, string DeclaredType)>> ReadTableInfoAsync(
            SqliteConnection conn, SqliteTransaction? transaction, string tableName, CancellationToken cancellationToken)
        {
            using var cmd = CreateCommand($"PRAGMA table_info(\"{tableName.Replace("\"", "\"\"")}\")", conn);
            if (transaction != null) cmd.Transaction = transaction;
            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            var columns = new List<(string, string)>();
            while (await reader.ReadAsync(cancellationToken))
                columns.Add((reader.GetString(1), reader.IsDBNull(2) ? string.Empty : reader.GetString(2)));
            return columns;
        }

        internal enum SqliteAffinity { Integer, Text, Blob, Real, Numeric }

        /// <summary>SQLite's column affinity for a declared type (SQLite "Datatypes", §3.1, rules 1-5 in order).</summary>
        internal static SqliteAffinity AffinityOf(string declaredType)
        {
            var t = declaredType.ToUpperInvariant();
            if (t.Contains("INT", StringComparison.Ordinal)) return SqliteAffinity.Integer;
            if (t.Contains("CHAR", StringComparison.Ordinal) || t.Contains("CLOB", StringComparison.Ordinal)
                || t.Contains("TEXT", StringComparison.Ordinal)) return SqliteAffinity.Text;
            if (t.Length == 0 || t.Contains("BLOB", StringComparison.Ordinal)) return SqliteAffinity.Blob;
            if (t.Contains("REAL", StringComparison.Ordinal) || t.Contains("FLOA", StringComparison.Ordinal)
                || t.Contains("DOUB", StringComparison.Ordinal)) return SqliteAffinity.Real;
            return SqliteAffinity.Numeric;
        }

        private const long MaxExactDoubleInteger = 1L << 53;

        /// <summary>
        /// GitHub #188 (PO P0, integer fidelity). Microsoft.Data.Sqlite binds a decimal as text with a
        /// decimal point ('9007199254740993.0'). A column with INTEGER or NUMERIC affinity stores such text
        /// as an integer when its value is one, but converts it through a double, so an integer above 2^53
        /// came back as a different integer, and one beyond the 64-bit range as a REAL. The value's own
        /// type is never changed here, only how the destination receives it:
        /// <list type="bullet">
        /// <item>INTEGER or NUMERIC affinity, decimal with an integer value: bound as the exact 64-bit
        /// integer that SQLite's affinity rule says the column stores. The stored value and storage class
        /// are the same as before for every value a double holds exactly; only the larger ones change, to
        /// the exact value. Beyond the 64-bit range the column cannot hold the value exactly: refused.</item>
        /// <item>REAL affinity: an integer value (decimal or 64-bit) that a double cannot hold exactly is
        /// refused rather than rounded.</item>
        /// <item>TEXT and no declared type: unchanged (the value is stored as given).</item>
        /// </list>
        /// Fractional decimals, text and every other type are bound as before.
        /// </summary>
        internal static object BindForAffinity(object? value, SqliteAffinity affinity, string column)
        {
            switch (value)
            {
                case null:
                    return DBNull.Value;
                // COMPAT_BREAK: 0.24 — large integers used to be rounded through a double without an error.
                case decimal d when (affinity is SqliteAffinity.Integer or SqliteAffinity.Numeric) && d == decimal.Truncate(d):
                    if (d < long.MinValue || d > long.MaxValue)
                        throw NotExact(value, column, "is outside SQLite's 64-bit integer range");
                    return (long)d;
                case decimal d when affinity == SqliteAffinity.Real && d == decimal.Truncate(d)
                                    && (d > MaxExactDoubleInteger || d < -MaxExactDoubleInteger) && !ExactAsDouble(new BigInteger(d)):
                    throw NotExact(value, column, "has more digits than a REAL column holds");
                case long l when affinity == SqliteAffinity.Real && (l > MaxExactDoubleInteger || l < -MaxExactDoubleInteger)
                                 && !ExactAsDouble(l):
                    throw NotExact(value, column, "has more digits than a REAL column holds");
                default:
                    return value;
            }
        }

        // Exact, unlike (decimal)(double)n, which keeps only 15 significant digits.
        private static bool ExactAsDouble(BigInteger n) => new BigInteger((double)n) == n;

        private static ExecutionException NotExact(object value, string column, string reason) => new(
            $"SQLite column '{column}' cannot store the integer {Convert.ToString(value, CultureInfo.InvariantCulture)} exactly: "
            + $"it {reason}. The write was not completed.");

        public Task<IEnumerable<string>> GetTablesAsync()
            => GetTablesAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetTablesAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                using var cmd = CreateCommand("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'", conn);
                if (_transactionState.Transaction != null) cmd.Transaction = _transactionState.Transaction;
                using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);
                var tables = new List<string>();
                while (await reader.ReadAsync(effectiveCancellationToken))
                {
                    tables.Add(reader.GetString(0));
                }
                return tables;
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("SQLite", ex);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        public Task<IEnumerable<string>> GetViewsAsync()
            => GetViewsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetViewsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                using var cmd = CreateCommand("SELECT name FROM sqlite_master WHERE type = 'view'", conn);
                if (_transactionState.Transaction != null) cmd.Transaction = _transactionState.Transaction;
                using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);
                var views = new List<string>();
                while (await reader.ReadAsync(effectiveCancellationToken))
                {
                    views.Add(reader.GetString(0));
                }
                return views;
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("SQLite", ex);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        /// <summary>
        /// A native block's whole number binds as INTEGER. ETL-SQL numbers are decimals, which the
        /// provider binds as TEXT ('3.0'), so <c>LIMIT ?1</c> failed and <c>id = ?1</c> compared an
        /// integer column with text. Fractions and every other value bind as before.
        /// </summary>
        public object? ToNativeParameter(object? value) => value switch
        {
            decimal d when d == decimal.Truncate(d) && d >= long.MinValue && d <= long.MaxValue => (long)d,
            double v when v == Math.Truncate(v) && Math.Abs(v) < 9.2e18 => (long)v,
            _ => value
        };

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
                "SQLite",
                ShouldWrapProviderException);

        private async IAsyncEnumerable<DataTable> ExecuteRawSqlCore(
            string sql,
            IEnumerable<object?>? parameters,
            int? timeoutSeconds = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var callerToken = EffectiveCancellationToken(cancellationToken);
            var effectiveTimeout = timeoutSeconds ?? _commandTimeout;
            using var timeoutCts = effectiveTimeout > 0
                ? CancellationTokenSource.CreateLinkedTokenSource(callerToken)
                : null;
            if (timeoutCts != null)
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(effectiveTimeout));
            var execToken = timeoutCts?.Token ?? callerToken;

            var (conn, isShared) = await GetConnectionAsync();
            SqliteDeclaredTypeCheck? typeCheck = null;
            try
            {
                using var cmd = CreateCommand(sql, conn);
                cmd.CommandTimeout = effectiveTimeout;
                if (_transactionState.Transaction != null) cmd.Transaction = _transactionState.Transaction;

                if (parameters != null)
                {
                    // Must match the names in the SQL, which the query compiler emits as @p0, @p1…
                    // Microsoft.Data.Sqlite accepts either prefix, but it binds by name: parameters
                    // registered as $p0 against SQL saying @p0 simply never bind, and the provider
                    // then rejects the command for a missing value. Any pushdown carrying a literal
                    // — a WHERE with a constant is enough — failed on that mismatch.
                    int idx = 0;
                    foreach (var val in parameters)
                    {
                        cmd.Parameters.Add(new SqliteParameter($"@p{idx++}", val ?? DBNull.Value));
                    }

                    // The ETL-SQL markers ? and ?1, ?2 become those names; text in quotes,
                    // identifiers and comments is left alone.
                    if (idx > 0)
                        cmd.CommandText = ETL_SQL.Core.Common.ParameterUtility.ProcessParameters(
                            cmd.CommandText, "@", ETL_SQL.Core.Common.SqlParameterDialect.Sqlite, idx);
                }

                SqliteDataReader reader;
                try
                {
                    reader = await cmd.ExecuteReaderAsync(execToken);
                }
                catch (OperationCanceledException) when (timeoutCts is { IsCancellationRequested: true } && !callerToken.IsCancellationRequested)
                {
                    throw new ExecutionException($"SQLite command timed out after {effectiveTimeout} second(s).");
                }
                using var readerScope = reader;

                // Every rowset of the batch, in order, each with its own index, so a block's INTO
                // can take the last one. The provider runs statements that return no columns
                // (INSERT, DROP) without stopping at them, so they never surface as rowsets.
                int resultSetIndex = 0;
                do
                {
                    if (reader.FieldCount == 0) continue;

                    var columns = new List<string>();
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        columns.Add(reader.GetName(i));
                    }

                    typeCheck?.Report(_context);
                    typeCheck = SqliteDeclaredTypeCheck.For(reader, tableName: null);

                    var currentBatch = new DataTable { ResultSetIndex = resultSetIndex };
                    currentBatch.SetColumns(columns);

                    var noRows = true;
                    while (await reader.ReadAsync(EffectiveCancellationToken(cancellationToken)))
                    {
                        noRows = false;
                        var row = currentBatch.NewRow();
                        for (int i = 0; i < reader.FieldCount; i++)
                        {
                            row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                            typeCheck?.Check(i, row[i]);
                        }
                        typeCheck?.EndRow();
                        await currentBatch.AddRowAsync(row);

                        if (currentBatch.Rows.Count >= 10000)
                        {
                            yield return currentBatch;
                            currentBatch = new DataTable { ResultSetIndex = resultSetIndex };
                            currentBatch.SetColumns(columns);
                        }
                    }

                    // An empty result still names its columns, so an outer join can name an empty side.
                    if (currentBatch.Rows.Count > 0 || noRows)
                    {
                        yield return currentBatch;
                    }
                    resultSetIndex++;
                } while (await reader.NextResultAsync(EffectiveCancellationToken(cancellationToken)));

                // A batch that returned no rowset at all (only INSERT/UPDATE/DDL) reports its count.
                if (resultSetIndex == 0)
                {
                    var resultTable = new DataTable { RowsAffected = reader.RecordsAffected, IsRowCount = true };
                    resultTable.SetColumns(new[] { "rows_affected" });
                    resultTable.Schema.AddAlias("RowsAffected", 0);
                    var affectedRow = resultTable.NewRow();
                    affectedRow["rows_affected"] = reader.RecordsAffected;
                    await resultTable.AddRowAsync(affectedRow);
                    yield return resultTable;
                }
            }
            finally
            {
                typeCheck?.Report(_context);
                if (!isShared) await conn.DisposeAsync();
            }
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        // ITransactionalDataSource
        public async Task BeginTransactionAsync()
        {
            try
            {
                if (_transactionState.Transaction != null)
                    throw new InvalidOperationException("A SQLite transaction is already active.");

                if (_transactionState.Connection == null)
                {
                    var ct = _context?.CancellationToken ?? CancellationToken.None;
                    KeepMemory();
                    _transactionState.Connection = new SqliteConnection(_connectionString);
                    await _transactionState.Connection.OpenAsync(ct);
                    await ApplyConnectionPragmasAsync(_transactionState.Connection, ct);
                }
                _transactionState.Transaction = _transactionState.Connection.BeginTransaction();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                await CloseTransactionStateAsync(rollback: false, suppressErrors: true);
                throw ConnectorExceptionWrapper.Wrap("SQLite", ex);
            }
        }

        /// <summary>The open provider transaction, shared with clones.</summary>
        object? ITransactionalDataSource.ActiveTransaction => _transactionState.Transaction;

        public async Task CommitAsync()
        {
            try
            {
                if (_transactionState.Transaction != null)
                    await _transactionState.Transaction.CommitAsync(_context?.CancellationToken ?? CancellationToken.None);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("SQLite", ex);
            }
            finally
            {
                await CloseTransactionStateAsync(rollback: false, suppressErrors: true);
            }
        }

        public async Task RollbackAsync()
        {
            try
            {
                if (_transactionState.Transaction != null)
                    await _transactionState.Transaction.RollbackAsync(_context?.CancellationToken ?? CancellationToken.None);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("SQLite", ex);
            }
            finally
            {
                await CloseTransactionStateAsync(rollback: false, suppressErrors: true);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_ownsTransactionState) return;
            await CloseTransactionStateAsync(rollback: true, suppressErrors: true);
            if (_transactionState.KeepsMemory is { } keeper) await keeper.DisposeAsync();
            _transactionState.KeepsMemory = null;
        }

        private async Task CloseTransactionStateAsync(bool rollback, bool suppressErrors)
        {
            try
            {
                if (rollback && _transactionState.Transaction != null)
                    await _transactionState.Transaction.RollbackAsync(CancellationToken.None);
            }
            catch when (suppressErrors) { }

            try
            {
                if (_transactionState.Transaction != null)
                    await _transactionState.Transaction.DisposeAsync();
            }
            catch when (suppressErrors) { }
            finally
            {
                _transactionState.Transaction = null;
            }

            try
            {
                if (_transactionState.Connection != null)
                    await _transactionState.Connection.DisposeAsync();
            }
            catch when (suppressErrors) { }
            finally
            {
                _transactionState.Connection = null;
            }
        }

        private CancellationToken EffectiveCancellationToken(CancellationToken enumeratorToken) =>
            enumeratorToken.CanBeCanceled
                ? enumeratorToken
                : _context?.CancellationToken ?? CancellationToken.None;

        private SqliteCommand CreateCommand(string sql, SqliteConnection conn)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = _commandTimeout;
            return cmd;
        }

        private static bool ShouldWrapProviderException(Exception ex) =>
            ex is SqliteException or InvalidOperationException;
    }
}
