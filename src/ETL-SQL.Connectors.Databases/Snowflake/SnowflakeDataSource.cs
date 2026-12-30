using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using Snowflake.Data.Client;

namespace ETL_SQL.Connectors.Snowflake
{
    /// <summary>
    /// Data source for Snowflake Cloud Data Platform.
    /// Supports full SQL pushdown, batch reads, and transactions.
    /// </summary>
    public class SnowflakeDataSource : IDatabaseSource, ITransactionalDataSource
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
            public SnowflakeDbConnection? Connection;
            public DbTransaction? Transaction;
        }

        // PKCS#8 private-key extension Snowflake documents for key-pair auth. Scoped to this connector's
        // PRIVATE_KEY_FILE validation so other file connectors keep their default whitelist.
        private static readonly HashSet<string> SnowflakePrivateKeyExtensions =
            new(StringComparer.OrdinalIgnoreCase) { ".p8" };

        public SnowflakeDataSource(IExecutionContext context, string connectionString, string? tableName, Dictionary<string, string>? options)
            : this(context, connectionString, tableName, options, new TransactionState(), ownsTransactionState: true) { }

        private SnowflakeDataSource(IExecutionContext context, string connectionString, string? tableName,
            Dictionary<string, string>? options, TransactionState transactionState, bool ownsTransactionState)
        {
            _transactionState = transactionState;
            _ownsTransactionState = ownsTransactionState;
            _context = context;
            _logger = context.Logger;
            _connectionString = connectionString;
            _tableName = tableName;
            _options = options;
            _commandTimeout = options != null
                && options.TryGetValue("TIMEOUT_SECONDS", out var ts)
                && int.TryParse(ts, out var t) ? t : ETL_SQL.Connectors.Shared.DataWarehouseTimeouts.DefaultSeconds(context);

            var host = SnowflakeConnector.GetHostStatic(connectionString, options);
            if (!string.IsNullOrEmpty(host))
            {
                var validationHost = SnowflakeConnector.IsLocalOrExplicitEndpoint(host) || HasEmulatorEndpointOptions(connectionString, options)
                    ? host
                    : host.Contains('.') ? host : host + ".snowflakecomputing.com";
                ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer.EnforceEnterpriseHost(context, validationHost);
            }

            // Zero-Trust Path Resolution for PRIVATE_KEY_FILE
            string? pkFile = options?.GetValueOrDefault("PRIVATE_KEY_FILE");
            if (string.IsNullOrEmpty(pkFile))
            {
                pkFile = ParseValueFromConnectionString(connectionString, "private_key_file");
            }
            if (!string.IsNullOrEmpty(pkFile) && context != null)
            {
                var resolvedKeyPath = context.ResolvePath(pkFile);
                context.SecurityService.ValidatePath(resolvedKeyPath);
                // '.p8' is the documented Snowflake PKCS#8 private-key extension. Allow it only here,
                // via the per-call override, so the global connector whitelist stays unchanged.
                context.SecurityService.ValidateFileType(resolvedKeyPath, overrides: SnowflakePrivateKeyExtensions);
                _connectionString = ReplaceConnectionStringValue(_connectionString, "private_key_file", resolvedKeyPath);
            }

            string? pkPassphrase = options?.GetValueOrDefault("PRIVATE_KEY_PASSPHRASE");
            if (!string.IsNullOrWhiteSpace(pkPassphrase))
            {
                if (string.IsNullOrWhiteSpace(pkFile))
                    throw new ExecutionException("SNOWFLAKE option PRIVATE_KEY_PASSPHRASE requires PRIVATE_KEY_FILE.");
                _connectionString = ReplaceConnectionStringValue(_connectionString, "private_key_pwd", pkPassphrase);
            }

            string? role = options?.GetValueOrDefault("ROLE");
            if (!string.IsNullOrWhiteSpace(role))
            {
                SnowflakeConnector.ValidateRawValue("ROLE", role);
                _connectionString = ReplaceConnectionStringValue(_connectionString, "role", role, quote: false);
            }
        }

        private static string? ParseValueFromConnectionString(string cs, string key) =>
            SnowflakeConnector.ParseValueFromConnectionString(cs, key);

        // Sets key=newValue, appending it when the connection string does not carry the key yet: a
        // PRIVATE_KEY_FILE given only as an option was validated and then silently dropped. Values are
        // written with ADO.NET quoting (Snowflake.Data parses with DbConnectionStringBuilder), so a
        // passphrase or path containing ';' or '=' stays one value instead of adding keys. Pass
        // quote: false only for ROLE, which Snowflake.Data re-reads raw; SnowflakeConnector.ValidateRawValue
        // has already rejected ';' in it.
        internal static string ReplaceConnectionStringValue(string cs, string key, string newValue, bool quote = true)
        {
            string pair = quote ? SnowflakeConnector.FormatPair(key, newValue) : $"{key}={newValue}";
            var parts = SplitConnectionString(cs);
            var found = false;
            for (int i = 0; i < parts.Count; i++)
            {
                var kv = parts[i].Split('=', 2);
                if (kv.Length == 2 && kv[0].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    parts[i] = pair;
                    found = true;
                }
            }
            var trimmed = cs.TrimEnd();
            if (found) return string.Join(";", parts) + (trimmed.EndsWith(';') ? ";" : "");
            var separator = trimmed.Length == 0 || trimmed.EndsWith(';') ? "" : ";";
            return $"{trimmed}{separator}{pair};";
        }

        // Splits on ';' outside quoted values ("..." or '...', with doubled quotes as escapes).
        internal static List<string> SplitConnectionString(string cs)
        {
            var parts = new List<string>();
            var current = new System.Text.StringBuilder();
            char quote = '\0';
            bool inValue = false, valueStarted = false;
            for (int i = 0; i < cs.Length; i++)
            {
                char c = cs[i];
                if (quote != '\0')
                {
                    current.Append(c);
                    if (c == quote)
                    {
                        if (i + 1 < cs.Length && cs[i + 1] == quote) current.Append(cs[++i]);
                        else quote = '\0';
                    }
                    continue;
                }
                if (c == ';')
                {
                    parts.Add(current.ToString());
                    current.Clear();
                    inValue = valueStarted = false;
                    continue;
                }
                if (!inValue && c == '=') inValue = true;
                else if (inValue && !valueStarted && !char.IsWhiteSpace(c))
                {
                    valueStarted = true;
                    if (c == '"' || c == '\'') quote = c;
                }
                current.Append(c);
            }
            if (current.Length > 0) parts.Add(current.ToString());
            return parts;
        }

        public string ConnectionString => _connectionString;
        public string Path => "SNOWFLAKE";
        public string Dialect => "SNOWFLAKE";
        public ETL_SQL.Core.Dialects.SqlDialect SqlDialect { get; } = new SnowflakeDialect();
        public bool SupportsSqlPushdown => true;
        public Dictionary<string, string>? Options => _options;
        public string ConnectorType => "SNOWFLAKE";
        public WriteContract Writes => SnowflakeConnector.Contract;

        // COMPAT_BREAK: 0.21.0 — table views share live state and do not own transaction disposal.
        public IDataSource WithTable(string tableName) => new SnowflakeDataSource(
            _context!, _connectionString, tableName, _options, _transactionState, ownsTransactionState: false);

        public async Task<string> GetVersionAsync()
        {
            var (conn, isShared) = await GetConnectionAsync();
            try
            {
                using var cmd = CreateCommand(conn);
                cmd.CommandText = "SELECT CURRENT_VERSION()";
                var result = await cmd.ExecuteScalarAsync();
                return $"Snowflake {result}";
            }
            catch (Exception ex) when (IsSnowflakeProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Snowflake", ex);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
            }
        }

        public HashSet<string> GetSupportedFunctions() => SnowflakeSyntax.Functions;

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(
                ReadBatchesCore(batchSize, cancellationToken),
                "Snowflake",
                IsSnowflakeProviderException);

        private async IAsyncEnumerable<DataTable> ReadBatchesCore(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for Snowflake data source read.");

            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                using var cmd = CreateCommand(conn);
                cmd.CommandText = $"SELECT * FROM {QuoteIdentifier(_tableName)}";
                if (_transactionState.Transaction != null) cmd.Transaction = _transactionState.Transaction;

                using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);
                var columns = Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetName(i)).ToList();
                var types = DeclaredColumns.Of(reader);
                var batch = new DataTable();
                batch.SetColumns(columns);
                batch.Schema.SetTypes(types);

                var noRows = true;
                while (await reader.ReadAsync(effectiveCancellationToken))
                {
                    noRows = false;
                    var row = batch.NewRow();
                    for (int i = 0; i < reader.FieldCount; i++)
                        row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    await batch.AddRowAsync(row);

                    if (batch.Rows.Count >= batchSize)
                    {
                        yield return batch;
                        batch = new DataTable();
                        batch.SetColumns(columns);
                        batch.Schema.SetTypes(types);
                    }
                }
                // An empty result still names its columns, so an outer join can name an empty side.
                if (batch.Rows.Count > 0 || noRows) yield return batch;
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
                throw new ExecutionException("No table specified for Snowflake data source write.");

            if (!append) throw new ExecutionException(SnowflakeConnector.Contract.RefusalOf("SNOWFLAKE", WriteAction.Replace)!);

            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            var written = new RowByRowCount(ConnectorType);
            try
            {
                await foreach (var batch in batches.WithCancellation(effectiveCancellationToken))
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    if (batch.Rows.Count == 0) continue;

                    var sql = BuildInsertSql(_tableName, batch.ColumnNames);

                    foreach (var row in batch.Rows)
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        using var cmd = CreateCommand(conn);
                        cmd.CommandText = sql;
                        if (_transactionState.Transaction != null) cmd.Transaction = _transactionState.Transaction;
                        for (int i = 0; i < batch.ColumnNames.Count; i++)
                        {
                            var p = cmd.CreateParameter();
                            p.ParameterName = PositionName(i);
                            Bind(p, row[batch.ColumnNames[i]]);
                            cmd.Parameters.Add(p);
                        }
                        written.Add(await cmd.ExecuteNonQueryAsync(effectiveCancellationToken));
                    }
                }
                return written.Result();
            }
            catch (Exception ex) when (IsSnowflakeProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Snowflake", ex);
            }
            finally
            {
                if (!isShared) await conn.DisposeAsync();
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
                "Snowflake",
                IsSnowflakeProviderException);

        // COMPAT_BREAK: 0.25 — a DATE or a TIME failed (#636)
        /// <summary>The Snowflake client takes a day and a time of day only as a DateTime with a type.</summary>
        internal static void Bind(System.Data.Common.DbParameter parameter, object? value)
        {
            switch (value)
            {
                case DateOnly date:
                    parameter.DbType = System.Data.DbType.Date;
                    parameter.Value = date.ToDateTime(TimeOnly.MinValue);
                    break;
                case TimeOnly time:
                    Bind(parameter, time.ToTimeSpan());
                    break;
                case TimeSpan time when time >= TimeSpan.Zero && time < TimeSpan.FromDays(1):
                    parameter.DbType = System.Data.DbType.Time;
                    parameter.Value = DateTime.UnixEpoch + time;
                    break;
                case TimeSpan time:
                    parameter.Value = time.ToString("c", CultureInfo.InvariantCulture); // Snowflake reports it, if the column is a TIME
                    break;
                default:
                    parameter.Value = value ?? DBNull.Value;
                    break;
            }
        }

        /// <summary>
        /// Translates the ETL-SQL markers (<c>?</c>, <c>?n</c>, <c>@pN</c>) to Snowflake's positional
        /// <c>?</c>, with one binding per marker in text order, named <c>"1"</c>, <c>"2"</c>, ... as
        /// Snowflake numbers them. A value used twice (<c>?1 ... ?1</c>) is bound twice. Positional
        /// <c>?</c> is the form every Snowflake endpoint parses, including the emulator, which rejects
        /// <c>:1</c>. Without values the text is sent as written.
        /// </summary>
        internal static (string Sql, List<(string Name, object Value)> Bindings) PrepareRawSql(
            string sql, IEnumerable<object?>? parameters)
        {
            var values = parameters?.ToList() ?? [];
            var bindings = new List<(string Name, object Value)>();
            if (values.Count == 0) return (sql, bindings);

            var translated = ParameterUtility.ProcessParameters(sql, index =>
            {
                bindings.Add((PositionName(bindings.Count), values[index] ?? DBNull.Value));
                return "?";
            }, SqlParameterDialect.Snowflake, values.Count);
            return (translated, bindings);
        }

        private async IAsyncEnumerable<DataTable> ExecuteRawSqlCore(
            string sql,
            IEnumerable<object?>? parameters = null,
            int? timeoutSeconds = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (commandText, bindings) = PrepareRawSql(sql, parameters);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                using var cmd = CreateCommand(conn);
                if (timeoutSeconds.HasValue) cmd.CommandTimeout = timeoutSeconds.Value;
                cmd.CommandText = commandText;
                if (_transactionState.Transaction != null) cmd.Transaction = _transactionState.Transaction;

                foreach (var (name, value) in bindings)
                {
                    var param = cmd.CreateParameter();
                    param.ParameterName = name;
                    Bind(param, value);
                    cmd.Parameters.Add(param);
                }

                using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);

                int resultSetIndex = 0;
                do
                {
                    var columns = Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetName(i)).ToList();
                    var types = DeclaredColumns.Of(reader);
                    var batch = new DataTable { ResultSetIndex = resultSetIndex };
                    batch.SetColumns(columns);
                    batch.Schema.SetTypes(types);

                    while (await reader.ReadAsync(effectiveCancellationToken))
                    {
                        var row = batch.NewRow();
                        for (int i = 0; i < reader.FieldCount; i++)
                            row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                        await batch.AddRowAsync(row);

                        if (batch.Rows.Count >= 10000)
                        {
                            yield return batch;
                            batch = new DataTable { ResultSetIndex = resultSetIndex };
                            batch.SetColumns(columns);
                            batch.Schema.SetTypes(types);
                        }
                    }

                    batch.RowsAffected = (int)reader.RecordsAffected;
                    yield return batch;
                    resultSetIndex++;
                }
                while (await reader.NextResultAsync(effectiveCancellationToken));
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
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                using var cmd = CreateCommand(conn);
                cmd.CommandText = $"SELECT * FROM {QuoteIdentifier(_tableName)} LIMIT 0";
                using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);
                return Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetName(i)).ToList();
            }
            catch (Exception ex) when (IsSnowflakeProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Snowflake", ex);
            }
            finally { if (!isShared) await conn.DisposeAsync(); }
        }

        public Task<IEnumerable<string>> GetTablesAsync()
            => GetTablesAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetTablesAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                using var cmd = CreateCommand(conn);
                cmd.CommandText =
                    "SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.TABLES " +
                    "WHERE TABLE_TYPE = 'BASE TABLE' AND TABLE_SCHEMA <> 'INFORMATION_SCHEMA' " +
                    "ORDER BY TABLE_SCHEMA, TABLE_NAME";
                using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);
                var result = new List<string>();
                while (await reader.ReadAsync(effectiveCancellationToken))
                {
                    var schema = reader.GetString(0);
                    var table = reader.GetString(1);
                    result.Add(schema.Equals("PUBLIC", StringComparison.OrdinalIgnoreCase) ? table : $"{schema}.{table}");
                }
                return result;
            }
            catch (Exception ex) when (IsSnowflakeProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Snowflake", ex);
            }
            finally { if (!isShared) await conn.DisposeAsync(); }
        }

        public Task<IEnumerable<string>> GetViewsAsync()
            => GetViewsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetViewsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                using var cmd = CreateCommand(conn);
                cmd.CommandText =
                    "SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.VIEWS " +
                    "WHERE TABLE_SCHEMA <> 'INFORMATION_SCHEMA' ORDER BY TABLE_SCHEMA, TABLE_NAME";
                using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);
                var result = new List<string>();
                while (await reader.ReadAsync(effectiveCancellationToken))
                {
                    var schema = reader.GetString(0);
                    var view = reader.GetString(1);
                    result.Add(schema.Equals("PUBLIC", StringComparison.OrdinalIgnoreCase) ? view : $"{schema}.{view}");
                }
                return result;
            }
            catch (Exception ex) when (IsSnowflakeProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Snowflake", ex);
            }
            finally { if (!isShared) await conn.DisposeAsync(); }
        }

        public Task<IEnumerable<string>> GetColumnsAsync(string tableName)
            => GetColumnsAsync(tableName, CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (conn, isShared) = await GetConnectionAsync(effectiveCancellationToken);
            try
            {
                using var cmd = CreateCommand(conn);
                cmd.CommandText = $"SELECT * FROM {QuoteIdentifier(tableName)} LIMIT 0";
                using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);
                return Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetName(i)).ToList();
            }
            catch (Exception ex) when (IsSnowflakeProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Snowflake", ex);
            }
            finally { if (!isShared) await conn.DisposeAsync(); }
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public async Task BeginTransactionAsync()
        {
            if (_transactionState.Transaction != null) return;
            var (conn, _) = await GetConnectionAsync();
            try
            {
                _transactionState.Transaction = await conn.BeginTransactionAsync();
                _transactionState.Connection = conn;
            }
            catch (Exception ex) when (IsSnowflakeProviderException(ex))
            {
                await conn.DisposeAsync();
                throw ConnectorExceptionWrapper.Wrap("Snowflake", ex);
            }
        }

        /// <summary>The open provider transaction, shared with clones.</summary>
        object? ITransactionalDataSource.ActiveTransaction => _transactionState.Transaction;

        public Task CommitAsync() => EndTransactionAsync(commit: true);

        public Task RollbackAsync() => EndTransactionAsync(commit: false);

        private async Task EndTransactionAsync(bool commit)
        {
            if (_transactionState.Transaction == null) return;
            try
            {
                if (commit) await _transactionState.Transaction.CommitAsync();
                else await _transactionState.Transaction.RollbackAsync();
            }
            catch (Exception ex) when (IsSnowflakeProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Snowflake", ex);
            }
            finally
            {
                await _transactionState.Transaction.DisposeAsync();
                if (_transactionState.Connection != null) await _transactionState.Connection.DisposeAsync();
                _transactionState.Transaction = null;
                _transactionState.Connection = null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_ownsTransactionState) return;
            if (_transactionState.Transaction != null) await RollbackAsync();
            if (_transactionState.Connection != null) await _transactionState.Connection.DisposeAsync();
            _transactionState.Transaction = null;
            _transactionState.Connection = null;
        }

        private async Task<(SnowflakeDbConnection conn, bool isShared)> GetConnectionAsync(CancellationToken cancellationToken = default)
        {
            if (_transactionState.Connection != null) return (_transactionState.Connection, true);
            var conn = new SnowflakeDbConnection { ConnectionString = _connectionString };
            try
            {
                await ConnectorRetryPolicy.ForSnowflake(_logger)
                    .ExecuteAsync(async ct => await conn.OpenAsync(ct), cancellationToken);
                return (conn, false);
            }
            catch (Exception ex) when (IsSnowflakeProviderException(ex))
            {
                await conn.DisposeAsync();
                throw ConnectorExceptionWrapper.Wrap("Snowflake", ex);
            }
        }

        public async Task TruncateAsync()
        {
            if (_context != null && _context.IsWhatIf) return;
            await foreach (var _ in ExecuteRawSql($"TRUNCATE TABLE {QuoteIdentifier(_tableName!)}")) { }
        }

        private System.Data.Common.DbCommand CreateCommand(SnowflakeDbConnection conn)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandTimeout = _commandTimeout;
            return cmd;
        }

        internal static string BuildInsertSql(string tableName, IReadOnlyList<string> columns)
        {
            var names = string.Join(", ", columns.Select(QuoteIdentifier));
            var markers = string.Join(", ", Enumerable.Repeat("?", columns.Count));
            return $"INSERT INTO {QuoteIdentifier(tableName)} ({names}) VALUES ({markers})";
        }

        internal static string PositionName(int index) => (index + 1).ToString(CultureInfo.InvariantCulture);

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
                return $"\"{p.Replace("\"", "\"\"")}\"";
            }));
        }

        private static bool HasEmulatorEndpointOptions(string connectionString, Dictionary<string, string>? options)
        {
            if (options != null
                && ((options.TryGetValue("HOST", out var host) && SnowflakeConnector.IsLocalOrExplicitEndpoint(host))
                    || options.ContainsKey("PORT")
                    || options.ContainsKey("PROTOCOL")))
            {
                return true;
            }

            var parsed = SnowflakeConnector.ParseConnectionString(connectionString);
            return parsed.ContainsKey("port")
                || (parsed.TryGetValue("scheme", out var scheme) && scheme?.ToString()?.StartsWith("http", StringComparison.OrdinalIgnoreCase) == true)
                || parsed.ContainsKey("host");
        }

        private static bool IsSnowflakeProviderException(Exception ex)
        {
            if (ex is SnowflakeDbException)
                return true;

            var targetNamespace = ex.TargetSite?.DeclaringType?.Namespace;
            return targetNamespace?.StartsWith("Snowflake.", StringComparison.Ordinal) == true
                || ex.StackTrace?.Contains("Snowflake.Data.", StringComparison.Ordinal) == true;
        }

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);
    }
}
