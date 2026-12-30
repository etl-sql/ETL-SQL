using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.BigQuery.V2;

namespace ETL_SQL.Connectors.BigQuery
{
    /// <summary>
    /// Data source for Google BigQuery.
    /// Uses the Google.Cloud.BigQuery.V2 REST client; not ADO.NET.
    /// Auth: service-account JSON file (CREDENTIAL_FILE option) or ADC when omitted.
    /// Transactions are not supported — BigQuery DML is auto-committed per statement.
    /// </summary>
    /// <remarks>
    /// Records its own sends (route BIGQUERY, the design contract): each streaming insert, and
    /// for a query the engine makes as an effect one operation entry per <see cref="RunQueryAsync"/> plus
    /// one entry per job-creating send, all keyed by the job ID the sends share.
    /// </remarks>
    public class BigQueryDataSource : IDatabaseSource, IRecordsOwnSends
    {
        private readonly string _connectionString;
        private readonly string? _tableName;
        private readonly Dictionary<string, string>? _options;
        private readonly ILogger _logger;
        private readonly IExecutionContext _context;
        private readonly BigQueryClient? _client;

        private readonly string _projectId;
        private readonly string? _dataset;
        private readonly string? _credentialFile;
        private readonly string? _location;
        private readonly int _commandTimeout;

        public BigQueryDataSource(IExecutionContext context, string connectionString, string? tableName, Dictionary<string, string>? options)
            : this(context, connectionString, tableName, options, null) { }

        internal BigQueryDataSource(IExecutionContext context, string connectionString, string? tableName, Dictionary<string, string>? options, BigQueryClient? client)
        {
            _client = client;
            _context = context;
            _logger = context.Logger;
            _connectionString = connectionString;
            _tableName = tableName;
            _options = options;

            _projectId = options?.GetValueOrDefault("PROJECT_ID")
                ?? BigQueryConnector.ParseField(connectionString, "project")
                ?? throw new ExecutionException("BigQuery: PROJECT_ID is required.");

            _dataset = options?.GetValueOrDefault("DATASET")
                ?? BigQueryConnector.ParseField(connectionString, "dataset");

            var rawCred = options?.GetValueOrDefault("CREDENTIAL_FILE")
                ?? BigQueryConnector.ParseField(connectionString, "credential_file");
            _credentialFile = string.IsNullOrWhiteSpace(rawCred) ? null : context.ResolvePath(rawCred);

            _location = options?.GetValueOrDefault("LOCATION")
                ?? BigQueryConnector.ParseField(connectionString, "location");

            _commandTimeout = options != null && options.TryGetValue("TIMEOUT_SECONDS", out var ts) && int.TryParse(ts, out var t) && t > 0 ? t : ETL_SQL.Connectors.Shared.DataWarehouseTimeouts.DefaultSeconds(context);

            ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer.EnforceEnterpriseHost(context, "bigquery.googleapis.com");
        }

        public string ConnectionString => _connectionString;
        public string Path => "BIGQUERY";
        public string Dialect => "BIGQUERY";
        public ETL_SQL.Core.Dialects.SqlDialect SqlDialect { get; } = new BigQueryDialect();
        public bool SupportsSqlPushdown => true;
        public Dictionary<string, string>? Options => _options;
        public string ConnectorType => "BIGQUERY";
        public WriteContract Writes => BigQueryConnector.Contract;

        public IDataSource WithTable(string tableName)
            => new BigQueryDataSource(_context, _connectionString, tableName, _options);

        public async Task<string> GetVersionAsync()
        {
            try
            {
                var client = await CreateClientAsync();
                await client.ExecuteQueryAsync("SELECT 1", null);
                return $"BigQuery (project: {_projectId})";
            }
            catch (Exception ex) when (IsProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("BigQuery", ex);
            }
        }

        public HashSet<string> GetSupportedFunctions() => BigQuerySyntax.Functions;

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        // Rows page in lazily while the results are enumerated, so a page fetch can fail long after
        // ExecuteQueryAsync returned. The whole enumeration is wrapped, not just the first call.
        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(ReadBatchesCore(batchSize, cancellationToken), "BigQuery", IsProviderException);

        private async IAsyncEnumerable<DataTable> ReadBatchesCore(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for BigQuery data source read.");

            var client = await CreateClientAsync();
            BigQueryResults results;
            try
            {
                results = await RunQueryAsync(client, $"SELECT * FROM {QuoteIdentifier(_tableName)}", null,
                    effectiveCancellationToken);
            }
            catch (Exception ex) when (IsProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("BigQuery", ex);
            }

            var fieldNames = results.Schema?.Fields?.Select(f => f.Name).ToList() ?? new List<string>();
            var types = DeclaredTypes(results);
            var batch = new DataTable();
            batch.SetColumns(fieldNames);
            batch.Schema.SetTypes(types);

            foreach (BigQueryRow row in results)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                var r = batch.NewRow();
                for (int i = 0; i < fieldNames.Count; i++)
                    r[i] = FromField(row[fieldNames[i]], fieldNames[i]);
                await batch.AddRowAsync(r);

                if (batch.Rows.Count >= batchSize)
                {
                    yield return batch;
                    batch = new DataTable();
                    batch.SetColumns(fieldNames);
                    batch.Schema.SetTypes(types);
                }
            }
            if (batch.Rows.Count > 0) yield return batch;
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            WriteAsync(batches, append, cancellationToken);

        public async Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (_context.IsWhatIf) return WriteResult.NotStated;

            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for BigQuery data source write.");

            if (!append) throw new ExecutionException(BigQueryConnector.Contract.RefusalOf("BIGQUERY", WriteAction.Replace)!);

            var (_, ds, table) = ParseTableName(_tableName);
            var datasetId = ds ?? _dataset
                ?? throw new ExecutionException("BigQuery: DATASET is required for write operations.");

            var client = await CreateClientAsync();
            long confirmed = 0;
            try
            {
                await foreach (var batch in batches.WithCancellation(effectiveCancellationToken))
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    if (batch.Rows.Count == 0) continue;

                    // Insert ids offer best-effort deduplication only. Never replay a request
                    // whose response may have been lost after some rows were accepted.
                    var batchId = Guid.NewGuid().ToString("N");
                    var rows = batch.Rows.Select((row, ordinal) =>
                    {
                        var insertRow = new BigQueryInsertRow($"{batchId}-{ordinal}");
                        foreach (var col in batch.ColumnNames)
                        {
                            insertRow[col] = ToInsertValue(row[col]);
                        }
                        return insertRow;
                    }).ToList();

                    // This client is dedicated to this write operation. Disable SDK transport
                    // retries as well as connector retries for the non-idempotent insert.
                    // COMPAT_BREAK: 0.21.0 — ambiguous inserts fail without automatic replay.
                    client.Service.HttpClient.MessageHandler.NumTries = 1;
                    // The client throws if BigQuery refuses any row of the request.
                    await MutationGuard.SendAsync(MutationGuard.CallEffect, this,
                        () => client.InsertRowsAsync(datasetId, table, rows, null, effectiveCancellationToken));
                    confirmed += rows.Count;
                }
                return new WriteResult(confirmed);
            }
            catch (Exception ex) when (ex is Google.GoogleApiException or HttpRequestException)
            {
                throw new ExecutionException("BigQuery streaming insert failed. Some rows may have been accepted; reconcile the destination before retrying.");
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
                "BigQuery",
                IsProviderException);

        private async IAsyncEnumerable<DataTable> ExecuteRawSqlCore(
            string sql,
            IEnumerable<object?>? parameters,
            int? timeoutSeconds,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (commandText, bqParams) = PrepareRawSql(sql, parameters);
            var client = await CreateClientAsync();

            BigQueryResults results;
            try
            {
                results = await RunQueryAsync(client, commandText, bqParams, effectiveCancellationToken, timeoutSeconds);
            }
            catch (Exception ex) when (IsProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("BigQuery", ex);
            }

            var fieldNames = results.Schema?.Fields?.Select(f => f.Name).ToList() ?? new List<string>();
            var types = DeclaredTypes(results);
            var batch = new DataTable { ResultSetIndex = 0 };
            batch.SetColumns(fieldNames);
            batch.Schema.SetTypes(types);

            foreach (BigQueryRow row in results)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                var r = batch.NewRow();
                for (int i = 0; i < fieldNames.Count; i++)
                    r[i] = FromField(row[fieldNames[i]], fieldNames[i]);
                await batch.AddRowAsync(r);

                if (batch.Rows.Count >= 10000)
                {
                    yield return batch;
                    batch = new DataTable { ResultSetIndex = 0 };
                    batch.SetColumns(fieldNames);
                    batch.Schema.SetTypes(types);
                }
            }

            batch.RowsAffected = fieldNames.Count == 0 ? -1 : batch.Rows.Count;
            yield return batch;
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
            var datasetId = _dataset ?? throw new ExecutionException("BigQuery: DATASET required for schema introspection.");
            var client = await CreateClientAsync();
            try
            {
                var tables = new List<string>();
                await foreach (var t in client.ListTablesAsync(_projectId, datasetId))
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    if (string.Equals(t.Resource?.Type, "TABLE", StringComparison.OrdinalIgnoreCase) && t.Reference?.TableId != null)
                        tables.Add(t.Reference.TableId);
                }
                return tables;
            }
            catch (Exception ex) when (IsProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("BigQuery", ex);
            }
        }

        public Task<IEnumerable<string>> GetViewsAsync()
            => GetViewsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetViewsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var datasetId = _dataset ?? throw new ExecutionException("BigQuery: DATASET required for schema introspection.");
            var client = await CreateClientAsync();
            try
            {
                var views = new List<string>();
                await foreach (var t in client.ListTablesAsync(_projectId, datasetId))
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    if (string.Equals(t.Resource?.Type, "VIEW", StringComparison.OrdinalIgnoreCase) && t.Reference?.TableId != null)
                        views.Add(t.Reference.TableId);
                }
                return views;
            }
            catch (Exception ex) when (IsProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("BigQuery", ex);
            }
        }

        public Task<IEnumerable<string>> GetColumnsAsync(string tableName)
            => GetColumnsAsync(tableName, CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var (proj, ds, table) = ParseTableName(tableName);
            var projectId = proj ?? _projectId;
            var datasetId = ds ?? _dataset
                ?? throw new ExecutionException("BigQuery: DATASET required for column introspection.");

            var client = await CreateClientAsync();
            var sql = $"SELECT column_name FROM `{ValidateIdentifierPart(projectId, "project")}." +
                      $"{ValidateIdentifierPart(datasetId, "dataset")}.INFORMATION_SCHEMA.COLUMNS` " +
                      "WHERE table_name = @tableName ORDER BY ordinal_position";
            try
            {
                var results = await client.ExecuteQueryAsync(
                    sql,
                    new[] { new BigQueryParameter("tableName", BigQueryDbType.String, table) },
                    cancellationToken: effectiveCancellationToken);
                return results
                    .Select(r => r["column_name"]?.ToString() ?? "")
                    .Where(n => n.Length > 0)
                    .ToList();
            }
            catch (Exception ex) when (IsProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("BigQuery", ex);
            }
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private readonly string? _emulatorHost = Environment.GetEnvironmentVariable("BIGQUERY_EMULATOR_HOST");

        private async Task<BigQueryClient> CreateClientAsync()
        {
            if (_client is not null) return _client;
            try
            {
                var emulatorHost = _emulatorHost;
                if (emulatorHost is not null)
                {
                    var baseUri = emulatorHost.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        ? emulatorHost.TrimEnd('/') + "/"
                        : $"http://{emulatorHost}/";
                    var builder = new BigQueryClientBuilder
                    {
                        ProjectId = _projectId,
                        BaseUri = baseUri,
                        Credential = GoogleCredential.FromAccessToken("emulator-token"),
                    };
                    return await builder.BuildAsync();
                }

                if (_credentialFile != null)
                {
#pragma warning disable CS0618
                    var credential = GoogleCredential.FromFile(_credentialFile)
                        .CreateScoped("https://www.googleapis.com/auth/bigquery");
#pragma warning restore CS0618
                    return await BigQueryClient.CreateAsync(_projectId, credential);
                }
                return await BigQueryClient.CreateAsync(_projectId);
            }
            catch (Exception ex) when (ex is not ExecutionException)
            {
                // Credential loading reports the file path and its parse errors; sanitize them.
                throw ConnectorExceptionWrapper.Wrap("BigQuery client creation", ex);
            }
        }

        private QueryOptions? BuildQueryOptions()
        {
            if (_dataset == null && _location == null) return null;
            var opts = new QueryOptions();
            if (_dataset != null)
                opts.DefaultDataset = new Google.Apis.Bigquery.v2.Data.DatasetReference
                { ProjectId = _projectId, DatasetId = _dataset };
            if (_location != null)
                opts.JobLocation = _location;
            return opts;
        }

        /// <summary>
        /// Runs a query as one job, retrying transient failures without submitting it twice. The job
        /// ID is fixed before the first attempt: when a lost response hides that the job was created,
        /// the retry gets 409 and reads the existing job instead of starting another one (a second
        /// <c>MERGE</c> would change the rows again). Sets BigQuery's server-side <c>JobTimeoutMs</c>
        /// and cancels the job if waiting for results times out or is cancelled, so a timed-out block
        /// does not keep running and billing (NT05).
        /// </summary>
        private async Task<BigQueryResults> RunQueryAsync(
            BigQueryClient client, string sql, IEnumerable<BigQueryParameter>? parameters, CancellationToken cancellationToken,
            int? timeoutSeconds = null)
        {
            var effectiveTimeoutSeconds = timeoutSeconds ?? _commandTimeout;
            var options = BuildQueryOptions() ?? new QueryOptions();
            options.JobId = "etlsql_" + Guid.NewGuid().ToString("N");
            var existingModifier = options.JobConfigurationModifier;
            options.JobConfigurationModifier = cfg =>
            {
                existingModifier?.Invoke(cfg);
                // The local emulator rejects the SDK's numeric jobTimeoutMs. Keep the
                // client deadline and cancellation for both transports.
                if (_emulatorHost is null)
                    cfg.JobTimeoutMs = effectiveTimeoutSeconds * 1000L;
            };
            var resultsOptions = BuildResultsOptions(effectiveTimeoutSeconds);

            // The operation entry stays open until the results are read: a timeout or cancel leaves it
            // uncertain, since the job may have applied before it was cancelled.
            var effect = MutationGuard.CallEffect;
            using var operation = effect is null ? default : MutationGuard.Begin(effect.Value, MutationGuard.TargetOf(this), key: options.JobId);
            var job = await ConnectorRetryPolicy.ForBigQuery(_logger).ExecuteAsync(
                async ct => await CreateOrGetJobAsync(client, sql, parameters, options, effect, ct),
                cancellationToken);

            try
            {
                var results = await client.GetQueryResultsAsync(job.Reference, resultsOptions, cancellationToken);
                operation.Complete();
                return results;
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                await TryCancelJobAsync(client, job.Reference);
                if (ex is TimeoutException)
                {
                    throw new ExecutionException(
                        $"BigQuery query timed out after {effectiveTimeoutSeconds} seconds; job '{job.Reference.JobId}' was cancelled.",
                        ex);
                }
                throw;
            }
        }

        private async Task TryCancelJobAsync(BigQueryClient client, Google.Apis.Bigquery.v2.Data.JobReference reference)
        {
            using var cancelCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await client.CancelJobAsync(reference, null, cancelCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warning(
                    "BigQuery failed to cancel timed-out job {JobId}: {Message}",
                    reference.JobId,
                    ex.Message);
            }
        }

        private async Task<BigQueryJob> CreateOrGetJobAsync(
            BigQueryClient client, string sql, IEnumerable<BigQueryParameter>? parameters, QueryOptions options,
            EffectKind? effect, CancellationToken cancellationToken)
        {
            try
            {
                return await MutationGuard.SendAsync(effect, this,
                    () => client.CreateQueryJobAsync(sql, parameters, options, cancellationToken), key: options.JobId);
            }
            catch (Google.GoogleApiException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.Conflict)
            {
                // An earlier attempt created the job and its response was lost.
                var reference = new Google.Apis.Bigquery.v2.Data.JobReference
                {
                    ProjectId = options.ProjectId ?? _projectId,
                    JobId = options.JobId,
                    Location = options.JobLocation,
                };
                return await client.GetJobAsync(reference, null, cancellationToken);
            }
        }

        private GetQueryResultsOptions BuildResultsOptions(int? timeoutSeconds = null) =>
            new() { Timeout = TimeSpan.FromSeconds(timeoutSeconds ?? _commandTimeout) };

        public async Task TruncateAsync()
        {
            if (_context.IsWhatIf) return;
            await foreach (var _ in ExecuteRawSql($"TRUNCATE TABLE {QuoteIdentifier(_tableName!)}")) { }
        }

        /// <summary>
        /// Translates the ETL-SQL markers (<c>?</c>, <c>?n</c>, <c>@pN</c>) to the named <c>@p0</c>,
        /// <c>@p1</c> that the values are bound as. Without values the text is sent as written.
        /// </summary>
        internal static (string Sql, List<BigQueryParameter>? Parameters) PrepareRawSql(
            string sql, IEnumerable<object?>? parameters)
        {
            var list = parameters?.ToList();
            if (list == null || list.Count == 0) return (sql, null);
            var translated = ETL_SQL.Core.Common.ParameterUtility.ProcessParameters(
                sql, "@", ETL_SQL.Core.Common.SqlParameterDialect.BigQuery, list.Count);
            return (translated, list.Select((p, i) =>
            {
                var (type, value) = InferParameter(p);
                return new BigQueryParameter($"p{i}", type, value);
            }).ToList());
        }

        private static DeclaredType?[] DeclaredTypes(BigQueryResults results) =>
            results.Schema?.Fields?.Select(field => DeclaredType.Of(field.Mode == "REPEATED" ? null : field.Type switch
            {
                "INTEGER" or "INT64" => "BIGINT",
                "FLOAT" or "FLOAT64" => "FLOAT",
                "BOOLEAN" or "BOOL" => "BIT",
                "STRING" => field.MaxLength is { } length ? $"VARCHAR({length})" : "VARCHAR",
                "BYTES" => field.MaxLength is { } size ? $"VARBINARY({size})" : "VARBINARY",
                "DATE" => "DATE",
                "DATETIME" or "TIMESTAMP" => "DATETIME",
                "TIME" => "TIME",
                "NUMERIC" or "DECIMAL" or "BIGNUMERIC" or "BIGDECIMAL" => "DECIMAL",
                _ => null
            })).ToArray() ?? [];

        private static bool IsProviderException(Exception ex) =>
            ex is Google.GoogleApiException or HttpRequestException or InvalidOperationException;

        // COMPAT_BREAK: 0.25 — a DATE, a TINYINT, a GUID or a local DATETIME failed (#636)
        /// <summary>A value in a form that the BigQuery client takes. BigQuery reads the text of a number, a day or a GUID as the column's type.</summary>
        internal static object? ToInsertValue(object? value) => value switch
        {
            null or DBNull => null,
            // COMPAT_BREAK: 0.21.0 — preserve engine decimals the SDK rejects directly.
            decimal or ulong => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
            byte or sbyte => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TimeOnly time => time.ToTimeSpan(),
            // A DATETIME has no zone. The client would add one, or refuse a local time.
            DateTime moment => DateTime.SpecifyKind(moment, DateTimeKind.Unspecified),
            Guid or char => value.ToString(),
            _ => value
        };

        // COMPAT_BREAK: 0.25 — a NUMERIC was the client's own class, which no expression could use (#636)
        internal static object? FromField(object? value, string column)
        {
            try
            {
                return value switch
                {
                    BigQueryNumeric number => number.ToDecimal(LossOfPrecisionHandling.Throw),
                    BigQueryBigNumeric number => number.ToDecimal(LossOfPrecisionHandling.Throw),
                    BigQueryGeography place => place.Text,
                    _ => value
                };
            }
            catch (Exception ex) when (ex is OverflowException or InvalidOperationException)
            {
                throw new ExecutionException($"BigQuery column '{column}' has a number with more digits than DECIMAL holds. Use CAST({column} AS STRING) in the query that BigQuery runs.");
            }
        }

        internal static (BigQueryDbType Type, object? Value) InferParameter(object? value)
        {
            return value switch
            {
                null => (BigQueryDbType.String, null),
                bool v => (BigQueryDbType.Bool, v),
                byte or sbyte or short or ushort or int or uint or long => (BigQueryDbType.Int64, Convert.ToInt64(value)),
                ulong v when v <= long.MaxValue => (BigQueryDbType.Int64, Convert.ToInt64(v)),
                float or double => (BigQueryDbType.Float64, Convert.ToDouble(value)),
                // NUMERIC holds 9 fractional digits; a finer engine decimal binds as BIGNUMERIC
                // (38 digits) instead of failing to parse.
                decimal v when v.Scale <= 9 => (BigQueryDbType.Numeric, BigQueryNumeric.Parse(v.ToString(CultureInfo.InvariantCulture))),
                decimal v => (BigQueryDbType.BigNumeric, BigQueryBigNumeric.Parse(v.ToString(CultureInfo.InvariantCulture))),
                DateTimeOffset v => (BigQueryDbType.Timestamp, v.UtcDateTime),
                DateTime v when v.Kind == DateTimeKind.Utc => (BigQueryDbType.Timestamp, v),
                DateTime v => (BigQueryDbType.DateTime, v),
                DateOnly v => (BigQueryDbType.Date, v.ToString("yyyy-MM-dd")),
                TimeOnly v => (BigQueryDbType.Time, v.ToTimeSpan()),
                TimeSpan v => (BigQueryDbType.Time, v),
                byte[] v => (BigQueryDbType.Bytes, v),
                Guid v => (BigQueryDbType.String, v.ToString()),
                char v => (BigQueryDbType.String, v.ToString()),
                _ => (BigQueryDbType.String, value.ToString())
            };
        }

        private static (string? project, string? dataset, string table) ParseTableName(string name)
        {
            var parts = name.Split('.');
            return parts.Length switch
            {
                3 => (parts[0], parts[1], parts[2]),
                2 => (null, parts[0], parts[1]),
                _ => (null, null, parts[0])
            };
        }

        /// <summary>
        /// Guards project/dataset IDs interpolated inside a backtick-quoted path. Unlike
        /// <see cref="QuoteIdentifier"/> these parts cannot be individually re-quoted (the
        /// whole path shares one backtick pair), so restrict them to BigQuery's legal
        /// identifier characters instead.
        /// </summary>
        private static string ValidateIdentifierPart(string value, string kind)
        {
            if (string.IsNullOrWhiteSpace(value) || !value.All(c =>
                    char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or ':'))
                throw new ExecutionException($"BigQuery: invalid {kind} identifier.");
            return value;
        }

        internal static string QuoteIdentifier(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            var parts = name.Split('.');
            return string.Join(".", parts.Select(p =>
            {
                var unquoted = p.StartsWith('`') && p.EndsWith('`') && p.Length >= 2 ? p[1..^1] : p;
                // A backslash is escaped first, so a trailing one cannot escape the closing backtick.
                return $"`{unquoted.Replace("\\", "\\\\").Replace("`", "\\`")}`";
            }));
        }

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : _context.CancellationToken;
    }
}
