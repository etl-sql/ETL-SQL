using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace ETL_SQL.Connectors.Oracle
{
    /// <summary>
    /// Data source implementation for Oracle Database.
    /// Supports batch reading, bulk insertion, and raw SQL execution.
    /// </summary>
    public partial class OracleDataSource : IDatabaseSource, ICheckedReplacement, IRowChanges, IStoredProcedureSource
    {
        private readonly string _connectionString;
        private readonly string? _tableName;
        private readonly Dictionary<string, string>? _options;
        private readonly ILogger _logger;
        private readonly IExecutionContext? _context;
        private readonly int _commandTimeout;

        public string ConnectionString => _connectionString;
        public string Path => "ORACLE";
        public string Dialect => "ORACLE";
        public ETL_SQL.Core.Dialects.SqlDialect SqlDialect { get; } = new OracleDialect();
        public bool SupportsSqlPushdown => true;
        public Dictionary<string, string>? Options => _options;
        public string ConnectorType => "ORACLE";
        public WriteContract Writes => OracleConnector.Contract;

        public OracleDataSource(IExecutionContext context, string connectionString, string? tableName = null, Dictionary<string, string>? options = null)
        {
            _context = context;
            _logger = context.Logger;
            _connectionString = connectionString;
            _tableName = tableName;
            _options = options;
            _commandTimeout = ConnectorTimeouts.ResolveCommandTimeoutSeconds(context, options);

            // Security Hardening: egress control
            var host = OracleConnector.GetHostStatic(connectionString, options);
            if (host != null) ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer.EnforceEnterpriseHost(context, host);
        }

        public IDataSource WithTable(string tableName) => new OracleDataSource(_context!, _connectionString, tableName, _options);

        private async Task<OracleConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var conn = new OracleConnection(_connectionString);
            try
            {
                await ConnectorRetryPolicy.ForOracle(_logger)
                    .ExecuteAsync(async ct =>
                    {
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                            ct,
                            EffectiveCancellationToken(cancellationToken));
                        await conn.OpenAsync(linked.Token);
                    });
                return conn;
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                conn.Dispose();
                throw ConnectorExceptionWrapper.WrapOrCancel("Oracle", ex, EffectiveCancellationToken(cancellationToken));
            }
        }

        public async Task<string> GetVersionAsync()
        {
            try
            {
                using var conn = await OpenConnectionAsync();
                using var cmd = CreateCommand("SELECT version FROM v$instance", conn);
                var result = await cmd.ExecuteScalarAsync();
                return result?.ToString() ?? "Unknown Oracle Version";
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Oracle", ex);
            }
        }

        public HashSet<string> GetSupportedFunctions() => OracleSyntax.Functions;

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(
                ReadBatchesCore(batchSize, cancellationToken),
                "Oracle",
                ShouldWrapProviderException,
                cancellationToken: EffectiveCancellationToken(cancellationToken));

        private async IAsyncEnumerable<DataTable> ReadBatchesCore(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for Oracle data source read.");

            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            using var conn = await OpenConnectionAsync(effectiveCancellationToken);
            await foreach (var batch in ReadRowsAsync(conn, batchSize, effectiveCancellationToken)) yield return batch;
        }

        private async IAsyncEnumerable<DataTable> ReadRowsAsync(
            OracleConnection conn,
            int batchSize,
            [EnumeratorCancellation] CancellationToken effectiveCancellationToken)
        {
            using var cmd = CreateCommand($"SELECT * FROM {QuoteIdentifier(_tableName!)}", conn);
            using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);

            var columns = new List<string>();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                columns.Add(reader.GetName(i));
            }

            var types = DeclaredColumns.Of(reader, OracleTypeName);
            var valueOf = ValuesOf(reader);
            var currentBatch = new DataTable();
            currentBatch.SetColumns(columns);
            currentBatch.Schema.SetTypes(types);

            var noRows = true;
            while (await reader.ReadAsync(effectiveCancellationToken))
            {
                noRows = false;
                var row = new Row();
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    row[columns[i]] = valueOf(i);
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
            WriteAsync(batches, append, cancellationToken);

        public async Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (_context != null && _context.IsWhatIf) return WriteResult.NotStated;
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for Oracle data source write.");

            if (!append) return await ReplaceRowsAsync(batches, null, effectiveCancellationToken);

            try
            {
                using var conn = await OpenConnectionAsync(effectiveCancellationToken);

                // Without a transaction each batch commits as it is written.
                return await InsertRowsAsync(conn, QuoteIdentifier(_tableName), batches, effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("Oracle", ex, effectiveCancellationToken);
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
                "Oracle",
                ShouldWrapProviderException,
                cancellationToken: EffectiveCancellationToken(cancellationToken));

        private async IAsyncEnumerable<DataTable> ExecuteRawSqlCore(
            string sql,
            IEnumerable<object?>? parameters = null,
            int? timeoutSeconds = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            using var conn = await OpenConnectionAsync(effectiveCancellationToken);

            await using var output = await OracleServerOutput.StartAsync(conn, _context!, _options, timeoutSeconds ?? _commandTimeout, effectiveCancellationToken);

            var paramList = parameters?.ToList() ?? new List<object?>();

            // Translate the markers across the whole block first, so bare ? markers keep counting
            // from one statement to the next instead of restarting at :p0 in each.
            if (paramList.Count > 0)
                sql = ETL_SQL.Core.Common.ParameterUtility.ProcessParameters(
                    sql, ":", ETL_SQL.Core.Common.SqlParameterDialect.Oracle, paramList.Count);

            // Oracle ODP.NET does not support multi-statement batches. Split on ';' and execute individually.
            var statements = SplitOracleStatements(sql);

            // Each statement is its own result set, so a block's INTO takes
            // the last SELECT instead of every statement's rows under the first one's columns.
            int resultSetIndex = 0;
            foreach (var stmtSql in statements)
            {
                var usedParameters = ReferencedParameterIndexes(stmtSql, paramList.Count).ToList();
                // ODP.NET takes the apostrophe in q'[it's]' for the end of the string, and then refuses the values (#495).
                using var cmd = CreateCommand(
                    usedParameters.Count == 0 ? stmtSql : ETL_SQL.Core.Common.ParameterUtility.OrdinaryOracleQuotes(stmtSql), conn);
                if (timeoutSeconds.HasValue) cmd.CommandTimeout = timeoutSeconds.Value;
                // Bound by name, so each statement gets only the values it names: ODP.NET rejects
                // a command that carries a parameter its text does not use.
                foreach (var index in usedParameters)
                {
                    var param = paramList[index];
                    var p = new OracleParameter($"p{index}", param ?? DBNull.Value);
                    if (param is DateTimeOffset)
                    {
                        p.OracleDbType = OracleDbType.TimeStampTZ;
                    }
                    cmd.Parameters.Add(p);
                }

                OracleDataReader reader;
                try
                {
                    reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);
                }
                catch (OperationCanceledException ex) when (!effectiveCancellationToken.IsCancellationRequested)
                {
                    throw new ExecutionException(
                        $"Oracle command timed out after {timeoutSeconds ?? _commandTimeout} second(s).", ex);
                }
                using var readerScope = reader;
                var columns = new List<string>();
                for (int i = 0; i < reader.FieldCount; i++)
                    columns.Add(reader.GetName(i));

                var types = DeclaredColumns.Of(reader, OracleTypeName);
                var valueOf = ValuesOf(reader);
                var resultBatch = new DataTable { ResultSetIndex = resultSetIndex++ };
                resultBatch.SetColumns(columns);
                resultBatch.Schema.SetTypes(types);
                while (await reader.ReadAsync(effectiveCancellationToken))
                {
                    var row = new Row();
                    for (int i = 0; i < reader.FieldCount; i++)
                        row[columns[i]] = valueOf(i);
                    await resultBatch.AddRowAsync(row);
                }
                resultBatch.RowsAffected = (int)reader.RecordsAffected;
                if (output != null) await output.LogAsync(effectiveCancellationToken);
                yield return resultBatch;
            }
        }

        private static readonly System.Text.RegularExpressions.Regex ParameterName = new(
            @"\G(?<![\w:]):p(\d+)(?!\w)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>
        /// The :pN names a translated statement uses, each once, in first-use order. Text in strings, quoted
        /// names and comments does not count (#495).
        /// </summary>
        internal static IEnumerable<int> ReferencedParameterIndexes(string statementSql, int parameterCount)
        {
            if (parameterCount == 0) yield break;
            var seen = new HashSet<int>();
            for (int i = 0; i < statementSql.Length;)
            {
                int skipped = SkipNonCode(statementSql, i);
                if (skipped > i)
                {
                    i = skipped;
                    continue;
                }
                if (statementSql[i] == ':' && ParameterName.Match(statementSql, i) is { Success: true } name
                    && int.TryParse(name.Groups[1].Value, out var index) && index < parameterCount && seen.Add(index))
                    yield return index;
                i++;
            }
        }

        private static int SkipNonCode(string sql, int start) =>
            ETL_SQL.Core.Common.ParameterUtility.SkipNonCode(sql, start, ETL_SQL.Core.Common.SqlParameterDialect.Oracle);

        // A PL/SQL unit: an anonymous block, or CREATE [OR REPLACE] of a stored program unit.
        private static readonly System.Text.RegularExpressions.Regex PlSqlUnitStart = new(
            @"\G\s*(?:BEGIN\b|DECLARE\b|CREATE\s+(?:OR\s+REPLACE\s+)?(?:(?:NON)?EDITIONABLE\s+)?(?:PROCEDURE|FUNCTION|PACKAGE|TRIGGER|TYPE\s+BODY)\b)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        // The SQL*Plus terminator of a PL/SQL unit: a line holding only '/'.
        private static readonly System.Text.RegularExpressions.Regex PlSqlTerminator = new(
            @"^[ \t]*/[ \t]*\r?$", System.Text.RegularExpressions.RegexOptions.Multiline);

        /// <summary>
        /// Splits at semicolons outside strings, quoted names and comments. A part without code is left out. A
        /// PL/SQL unit has semicolons of its own, so it runs whole to a line holding only '/', or to the end.
        /// </summary>
        internal static IEnumerable<string> SplitOracleStatements(string sql)
        {
            int start = 0;
            bool hasCode = false;
            for (int i = 0; i < sql.Length;)
            {
                char c = sql[i];
                int skipped = SkipNonCode(sql, i);
                if (skipped > i)
                {
                    // A comment is no code: a PL/SQL unit can still start after it.
                    hasCode |= c is not ('-' or '/');
                    i = skipped;
                    continue;
                }

                if (!hasCode && !char.IsWhiteSpace(c) && PlSqlUnitStart.IsMatch(sql, i))
                {
                    var terminator = PlSqlTerminator.Match(sql, i);
                    yield return sql[start..(terminator.Success ? terminator.Index : sql.Length)].Trim();
                    i = start = terminator.Success ? terminator.Index + terminator.Length : sql.Length;
                    continue;
                }

                i++;
                if (c != ';')
                {
                    hasCode |= !char.IsWhiteSpace(c);
                    continue;
                }
                if (hasCode) yield return sql[start..(i - 1)].Trim();
                hasCode = false;
                start = i;
            }
            if (hasCode) yield return sql[start..].Trim();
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
            try
            {
                using var conn = await OpenConnectionAsync(effectiveCancellationToken);
                using var cmd = CreateCommand("SELECT owner, table_name FROM all_tables WHERE owner NOT IN ('SYS')", conn);
                using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);
                var tables = new List<string>();
                while (await reader.ReadAsync(effectiveCancellationToken))
                {
                    var owner = reader.GetString(0);
                    var table = reader.GetString(1);
                    tables.Add($"{owner}.{table}");
                }
                return tables.Distinct();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("Oracle", ex, effectiveCancellationToken);
            }
        }

        public Task<IEnumerable<string>> GetViewsAsync()
            => GetViewsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetViewsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            try
            {
                using var conn = await OpenConnectionAsync(effectiveCancellationToken);
                using var cmd = CreateCommand("SELECT owner, view_name FROM all_views WHERE owner NOT IN ('SYS')", conn);
                using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);
                var views = new List<string>();
                while (await reader.ReadAsync(effectiveCancellationToken))
                {
                    var owner = reader.GetString(0);
                    var view = reader.GetString(1);
                    views.Add($"{owner}.{view}");
                }
                return views.Distinct();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("Oracle", ex, effectiveCancellationToken);
            }
        }

        public Task<IEnumerable<string>> GetColumnsAsync(string tableName)
            => GetColumnsAsync(tableName, CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            try
            {
                using var conn = await OpenConnectionAsync(effectiveCancellationToken);
                using var cmd = CreateCommand($"SELECT * FROM {QuoteIdentifier(tableName)} WHERE ROWNUM = 0", conn);
                using var reader = await cmd.ExecuteReaderAsync(effectiveCancellationToken);
                var columns = new List<string>();
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    columns.Add(reader.GetName(i));
                }
                return columns;
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("Oracle", ex, effectiveCancellationToken);
            }
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public async Task TruncateAsync()
            => await TruncateAsync(CancellationToken.None);

        private async Task TruncateAsync(CancellationToken cancellationToken)
        {
            if (_context != null && _context.IsWhatIf) return;
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for Oracle truncate.");

            await foreach (var _ in ExecuteRawSql(
                $"TRUNCATE TABLE {QuoteIdentifier(_tableName)}",
                null,
                cancellationToken))
            {
            }
        }

        internal static string QuoteIdentifier(string name)
        {
            // Oracle stores unquoted identifiers as uppercase; uppercase when quoting to match.
            // An identifier that arrives already quoted is case-sensitive: keep its case and strip
            // the outer quotes instead of escaping them into the name.
            var parts = name.Split('.');
            return string.Join(".", parts.Select(p =>
            {
                if (p.Length >= 2 && p[0] == '"' && p[^1] == '"')
                    return $"\"{p[1..^1].Replace("\"\"", "\"").Replace("\"", "\"\"")}\"";
                return $"\"{p.ToUpperInvariant().Replace("\"", "\"\"")}\"";
            }));
        }

        public async ValueTask DisposeAsync()
        {
            await Task.CompletedTask;
        }

        /// <summary>
        /// Calls a stored procedure on its own connection, which commits as it ends: Oracle does not
        /// take part in ETL-SQL transactions. OUT and IN OUT values come back with their types; a
        /// procedure's rows reach ETL-SQL only through a REF CURSOR, which is not read.
        /// </summary>
        public async Task<ProcedureCallResult> ExecuteProcedureAsync(
            string procedureName, IReadOnlyList<ProcedureArgument> arguments, CancellationToken cancellationToken)
        {
            StoredProcedureCall.ValidateName(procedureName);
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            try
            {
                using var conn = await OpenConnectionAsync(effectiveCancellationToken);
                await using var output = await OracleServerOutput.StartAsync(conn, _context!, _options, _commandTimeout, effectiveCancellationToken);
                using var cmd = CreateCommand(procedureName, conn);
                return await StoredProcedureCall.RunAsync(
                    cmd, c => OracleCommandBuilder.DeriveParameters((OracleCommand)c), arguments, value => value, effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.WrapOrCancel("Oracle", ex, effectiveCancellationToken);
            }
        }

        private OracleCommand CreateCommand(string sql, OracleConnection conn)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.BindByName = true;
            cmd.CommandTimeout = _commandTimeout;
            return cmd;
        }

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);

        private static readonly decimal[] s_places = [.. Enumerable.Range(0, 29).Select(places => new decimal(0, 0, 0, false, (byte)places))];

        // COMPAT_BREAK: 0.25 — a NUMBER with places was a FLOAT.
        // The driver gives one as a double, and fails for one with more digits than a decimal has (#535).
        private static Func<int, object?> ValuesOf(OracleDataReader reader)
        {
            var columns = reader.FieldCount == 0 ? null : reader.GetSchemaTable()?.Rows;
            var isNumber = Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetDataTypeName(i) is "Decimal" or "Double" or "Single").ToArray();
            // NUMBER(10,2) has two places, also for 10.5. Without places in the declaration the scale is 127.
            var places = isNumber.Select((number, i) => number && columns?[i]["NumericScale"] is IConvertible scale and not DBNull
                && Convert.ToInt32(scale) is > 0 and <= 28 and var count ? s_places[count] : 0m).ToArray();
            return i => reader.IsDBNull(i) ? null
                : isNumber[i] ? ToDecimal(reader.GetOracleDecimal(i)) + places[i]
                : MapOracleValue(reader.GetValue(i));
        }

        // 1/3 has 40 digits in Oracle. A whole number is never rounded: one that is too large for a DECIMAL is an error.
        private static decimal ToDecimal(OracleDecimal number) => (number.IsInt ? number : OracleDecimal.SetPrecision(number, 28)).Value;

        private static object? MapOracleValue(object value)
        {
            if (value == null || value == DBNull.Value) return null;

            if (value is OracleTimeStampTZ timestampTz)
                return new DateTimeOffset(
                    DateTime.SpecifyKind(timestampTz.Value, DateTimeKind.Unspecified),
                    timestampTz.GetTimeZoneOffset());
            if (value is OracleTimeStampLTZ timestampLtz)
                return new DateTimeOffset(
                    DateTime.SpecifyKind(timestampLtz.Value, DateTimeKind.Unspecified),
                    OracleTimeStampLTZ.GetLocalTimeZoneOffset());
            if (value is OracleTimeStamp timestamp) return timestamp.Value;
            if (value is OracleDate date) return date.Value;
            if (value is OracleDecimal oracleDecimal) return oracleDecimal.Value;
            if (value is OracleIntervalDS intervalDs) return intervalDs.Value;
            return value;
        }

        // Oracle's DATE has a time of day, and the driver's Double and Single are a NUMBER with places.
        private static string? OracleTypeName(string name, System.Data.DataRow? column) => name switch
        {
            "Date" or "DATE" => "DATETIME",
            "Double" or "Single" => Convert.ToInt32(column?["NumericPrecision"] ?? 0) is > 0 and var digits
                && Convert.ToInt32(column!["NumericScale"]) is >= 0 and var places && places <= digits ? $"DECIMAL({digits},{places})" : "DECIMAL",
            _ => null
        };

        private static bool ShouldWrapProviderException(Exception ex) =>
            ex is OracleException or InvalidOperationException;
    }
}
