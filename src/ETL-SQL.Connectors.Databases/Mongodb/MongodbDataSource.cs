using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;
using MongoDB.Bson;
using MongoDB.Driver;

namespace ETL_SQL.Connectors.Mongodb
{
    /// <remarks>
    /// Records its own sends (route MONGODB): one entry per batch write, per collection drop,
    /// and per aggregate the engine runs as an effect; a failed batch, which may have applied a prefix, is uncertain.
    /// </remarks>
    public partial class MongodbDataSource : IDatabaseSource, IRecordsOwnSends, ICheckedReplacement, IRowChanges
    {
        private string _connectionString;
        private readonly string _databaseName;
        private readonly string? _tableName;
        private readonly Dictionary<string, string>? _options;
        private readonly IReadOnlyList<string> _keyColumns;
        private readonly bool _parseJsonStrings;
        private readonly ILogger _logger;
        private readonly IExecutionContext? _context;
        private IMongoClient? _client;

        internal static IReadOnlyList<string> ParseKeyColumns(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw new ExecutionException("MONGODB KEY_COLUMNS must be a non-empty comma-separated list of column names.");

            var parts = raw.Split(',');
            var result = new List<string>(parts.Length);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var part in parts)
            {
                var trimmed = part.Trim();
                if (string.IsNullOrEmpty(trimmed))
                    throw new ExecutionException("MONGODB KEY_COLUMNS contains an empty column name.");

                if (seen.Add(trimmed))
                    result.Add(trimmed);
            }

            return result;
        }

        public MongodbDataSource(IExecutionContext context, string connectionString, string databaseName, string? tableName = null, Dictionary<string, string>? options = null, IMongoClient? client = null)
        {
            _context = context;
            _logger = context.Logger;
            _tableName = tableName;
            _options = options;
            _keyColumns = options != null && options.TryGetValue("KEY_COLUMNS", out var rawKeys)
                ? ParseKeyColumns(rawKeys)
                : Array.Empty<string>();
            _parseJsonStrings = MongodbConnector.ParsesJsonStrings(options);
            _client = client;
            _databaseName = databaseName;

            string connStr = connectionString;
            if (options != null && string.IsNullOrEmpty(connStr))
            {
                var decryptedOptions = new Dictionary<string, string>(options, StringComparer.OrdinalIgnoreCase);
                if (decryptedOptions.TryGetValue("PASSWORD", out var pwd) && pwd.StartsWith("ENC:") && context != null)
                {
                    decryptedOptions["PASSWORD"] = context.DecryptValue(pwd) ?? "";
                }

                var conn = new MongodbConnector();
                connStr = conn.BuildConnectionString(decryptedOptions);
            }
            _connectionString = connStr;
        }

        public string Path => _tableName ?? _databaseName;
        public Dictionary<string, string>? Options => _options;
        public string ConnectorType => "MONGODB";
        public WriteContract Writes => MongodbConnector.Describe(_parseJsonStrings);
        public string ConnectionString => _connectionString;
        public string Dialect => "MONGODB";
        public bool SupportsSqlPushdown => false;

        public HashSet<string> GetSupportedFunctions() => new();

        public Task<string> GetVersionAsync() =>
            new MongodbConnector().GetVersionAsync(_context!, _connectionString);

        public Task<IEnumerable<string>> GetViewsAsync() =>
            Task.FromResult<IEnumerable<string>>(Array.Empty<string>());

        public Task<IEnumerable<string>> GetColumnsAsync(string tableName) =>
            WithTable(tableName).GetColumnsAsync();

        public Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken) =>
            WithTable(tableName).GetColumnsAsync(cancellationToken);

        public IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null) =>
            ExecuteRawSql(sql, parameters, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql,
            IEnumerable<object?>? parameters,
            CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(
                ExecuteRawSqlCore(sql, parameters, cancellationToken),
                "MongoDB",
                ShouldWrapProviderException);

        private sealed record ParsedMongoCommand(
            string Collection,
            BsonDocument? Filter,
            BsonDocument? Projection,
            BsonDocument? Sort,
            int? Limit,
            int? Skip,
            IReadOnlyList<BsonDocument>? Pipeline);

        private static readonly HashSet<string> AllowedTopLevelKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "collection", "filter", "pipeline", "projection", "sort", "limit", "skip"
        };

        // $out and $merge write; $where, $function and $accumulator run server-side JavaScript.
        // Checked anywhere in the command (filter, projection, sort, nested pipeline stages).
        private static readonly HashSet<string> ForbiddenOperators = new(StringComparer.OrdinalIgnoreCase)
        {
            "$out", "$merge", "$where", "$function", "$accumulator"
        };

        private ParsedMongoCommand ParseAndValidateCommand(string commandJson)
        {
            if (string.IsNullOrWhiteSpace(commandJson))
                throw new ExecutionException("MongoDB EXECUTE command cannot be empty.");

            // DROP TABLE, CREATE TABLE, ALTER TABLE and similar statements reach a MONGODB connection as
            // generated SQL text. Say so plainly instead of reporting a JSON parse position.
            if (commandJson.TrimStart()[0] != '{')
                throw new ExecutionException(
                    "MONGODB connections do not run SQL. Use EXECUTE <connection> BEGIN { ... } END with a JSON " +
                    "find (collection + filter) or aggregate (collection + pipeline) command.");

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(commandJson);
            }
            catch (JsonException ex)
            {
                long line = (ex.LineNumber ?? 0) + 1;
                long col = (ex.BytePositionInLine ?? 0) + 1;
                throw new ExecutionException($"Invalid MongoDB EXECUTE JSON at line {line}, column {col}.");
            }

            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new ExecutionException("MongoDB EXECUTE command must be a JSON object.");

                RejectForbiddenOperatorsRecursive(doc.RootElement);

                string? collection = null;
                JsonElement? filterElem = null;
                JsonElement? pipelineElem = null;
                JsonElement? projectionElem = null;
                JsonElement? sortElem = null;
                int? limit = null;
                int? skip = null;

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!AllowedTopLevelKeys.Contains(prop.Name))
                    {
                        throw new ExecutionException(
                            $"MongoDB EXECUTE pass-through is read-only and does not allow key '{prop.Name}'. " +
                            "Allowed keys: collection, filter, pipeline, projection, sort, limit, skip.");
                    }

                    switch (prop.Name.ToLowerInvariant())
                    {
                        case "collection":
                            if (prop.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(prop.Value.GetString()))
                                throw new ExecutionException("MongoDB EXECUTE 'collection' must be a non-empty string.");
                            collection = prop.Value.GetString()!.Trim();
                            break;

                        case "filter":
                            if (prop.Value.ValueKind != JsonValueKind.Object)
                                throw new ExecutionException("MongoDB EXECUTE 'filter' must be a JSON object.");
                            filterElem = prop.Value;
                            break;

                        case "pipeline":
                            if (prop.Value.ValueKind != JsonValueKind.Array)
                                throw new ExecutionException("MongoDB EXECUTE 'pipeline' must be a JSON array of stage objects.");
                            pipelineElem = prop.Value;
                            break;

                        case "projection":
                            if (prop.Value.ValueKind != JsonValueKind.Object)
                                throw new ExecutionException("MongoDB EXECUTE 'projection' must be a JSON object.");
                            projectionElem = prop.Value;
                            break;

                        case "sort":
                            if (prop.Value.ValueKind != JsonValueKind.Object)
                                throw new ExecutionException("MongoDB EXECUTE 'sort' must be a JSON object.");
                            sortElem = prop.Value;
                            break;

                        case "limit":
                            if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var lim) || lim <= 0)
                                throw new ExecutionException("MongoDB EXECUTE 'limit' must be a positive integer.");
                            limit = lim;
                            break;

                        case "skip":
                            if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var sk) || sk < 0)
                                throw new ExecutionException("MongoDB EXECUTE 'skip' must be a non-negative integer.");
                            skip = sk;
                            break;
                    }
                }

                collection ??= _tableName;
                if (string.IsNullOrWhiteSpace(collection))
                    throw new ExecutionException("MongoDB EXECUTE command must specify 'collection' (or set COLLECTION on the connection).");

                if (filterElem.HasValue && pipelineElem.HasValue)
                    throw new ExecutionException("MongoDB EXECUTE command cannot specify both 'filter' and 'pipeline'.");

                if (!filterElem.HasValue && !pipelineElem.HasValue)
                    throw new ExecutionException("MongoDB EXECUTE command must specify either 'filter' or 'pipeline'.");

                if (pipelineElem.HasValue)
                {
                    if (projectionElem.HasValue || sortElem.HasValue || limit.HasValue || skip.HasValue)
                        throw new ExecutionException("MongoDB EXECUTE 'projection', 'sort', 'limit', and 'skip' are only valid with 'filter'; use pipeline stages instead.");

                    var stages = new List<BsonDocument>();
                    foreach (var stage in pipelineElem.Value.EnumerateArray())
                    {
                        if (stage.ValueKind != JsonValueKind.Object)
                            throw new ExecutionException("Each stage in MongoDB EXECUTE 'pipeline' must be a JSON object.");

                        stages.Add(BsonDocument.Parse(stage.GetRawText()));
                    }

                    return new ParsedMongoCommand(collection, null, null, null, null, null, stages);
                }

                var filterDoc = BsonDocument.Parse(filterElem!.Value.GetRawText());
                var projectionDoc = projectionElem.HasValue ? BsonDocument.Parse(projectionElem.Value.GetRawText()) : null;
                var sortDoc = sortElem.HasValue ? BsonDocument.Parse(sortElem.Value.GetRawText()) : null;

                return new ParsedMongoCommand(collection, filterDoc, projectionDoc, sortDoc, limit, skip, null);
            }
        }

        private static void RejectForbiddenOperatorsRecursive(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in element.EnumerateObject())
                {
                    if (ForbiddenOperators.Contains(prop.Name))
                    {
                        throw new ExecutionException(
                            $"MongoDB EXECUTE pass-through is read-only and runs no server-side JavaScript; '{prop.Name}' is not allowed.");
                    }

                    if (prop.Value.ValueKind == JsonValueKind.Object || prop.Value.ValueKind == JsonValueKind.Array)
                        RejectForbiddenOperatorsRecursive(prop.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object || item.ValueKind == JsonValueKind.Array)
                        RejectForbiddenOperatorsRecursive(item);
                }
            }
        }

        private async IAsyncEnumerable<DataTable> ExecuteRawSqlCore(
            string commandJson,
            IEnumerable<object?>? parameters,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // COMPAT_BREAK: 0.24.0 — the values were left out without a message (#497).
            if (parameters?.Any() == true)
                throw new ExecutionException("MongoDB commands do not support WITH parameters. Remove WITH, and write the values in the JSON command.");

            var parsed = ParseAndValidateCommand(commandJson);
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);

            if (_context != null && _context.IsWhatIf)
            {
                string mode = parsed.Pipeline != null ? "aggregate" : "find";
                _logger.WriteLine($"WHAT IF: Would execute MongoDB {mode} on collection '{parsed.Collection}'.", ConsoleColor.Yellow);
                yield break;
            }

            var client = GetClient();
            var db = client.GetDatabase(_databaseName);
            var coll = db.GetCollection<BsonDocument>(parsed.Collection);

            IAsyncCursor<BsonDocument> cursor;
            if (parsed.Pipeline != null)
            {
                var pipelineDef = PipelineDefinition<BsonDocument, BsonDocument>.Create(parsed.Pipeline);
                cursor = await MutationGuard.SendAsync(MutationGuard.CallEffect, this,
                    () => coll.AggregateAsync(pipelineDef, options: null, cancellationToken: effectiveCancellationToken));
            }
            else
            {
                var findOptions = new FindOptions<BsonDocument>
                {
                    Projection = parsed.Projection,
                    Sort = parsed.Sort,
                    Limit = parsed.Limit,
                    Skip = parsed.Skip
                };
                cursor = await coll.FindAsync(parsed.Filter!, findOptions, effectiveCancellationToken);
            }

            // One result table: documents are schemaless, and EXECUTE takes its columns from the first
            // batch, so a field that first appears in a later batch would be dropped. The handler holds
            // the whole result in memory anyway; use limit or a $match/$project stage to bound it.
            var columns = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var rows = new List<Dictionary<string, object?>>();

            using (cursor)
            {
                while (await cursor.MoveNextAsync(effectiveCancellationToken))
                {
                    foreach (var doc in cursor.Current)
                    {
                        var values = new Dictionary<string, object?>(doc.ElementCount, StringComparer.Ordinal);
                        foreach (var element in doc)
                        {
                            if (seen.Add(element.Name)) columns.Add(element.Name);
                            values[element.Name] = ConvertBsonValue(element.Value);
                        }
                        rows.Add(values);
                    }
                }
            }

            if (rows.Count == 0) yield break;

            var result = new DataTable();
            result.SetColumns(columns);
            foreach (var values in rows)
            {
                var row = result.NewRow();
                foreach (var col in columns)
                    row[col] = values.TryGetValue(col, out var val) ? val : null;
                await result.AddRowAsync(row);
            }

            yield return result;
        }

        private IMongoClient GetClient()
        {
            if (_client != null) return _client;
            _client = new MongoClient(BuildClientSettings());
            return _client;
        }

        /// <summary>
        /// Driver settings from the connection URL, with TIMEOUT_SECONDS applied to server selection
        /// and connect. The option was advertised but never reached the driver.
        /// </summary>
        internal MongoClientSettings BuildClientSettings()
        {
            var settings = MongoClientSettings.FromConnectionString(_connectionString);
            if (_options != null
                && _options.TryGetValue("TIMEOUT_SECONDS", out var raw)
                && int.TryParse(raw, out var seconds)
                && seconds > 0)
            {
                var timeout = TimeSpan.FromSeconds(seconds);
                settings.ServerSelectionTimeout = timeout;
                settings.ConnectTimeout = timeout;
            }
            return settings;
        }

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(
                ReadBatchesCore(batchSize, cancellationToken),
                "MongoDB",
                ShouldWrapProviderException);

        private async IAsyncEnumerable<DataTable> ReadBatchesCore(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken = default,
            bool fromPrimary = false,
            IReadOnlyList<string>? columns = null,
            List<RowKey>? keys = null)
        {
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No collection specified for MongoDB data source read.");
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);

            var client = GetClient();
            var db = client.GetDatabase(_databaseName);
            var coll = db.GetCollection<BsonDocument>(_tableName);
            if (fromPrimary) coll = coll.WithReadPreference(ReadPreference.Primary);

            var columnNames = columns ?? (await GetColumnsInternalAsync(effectiveCancellationToken, fromPrimary)).ToList();
            var known = columnNames.ToHashSet(StringComparer.Ordinal);

            IAsyncCursor<BsonDocument> cursor;
            try
            {
                cursor = await coll.FindAsync(
                    new BsonDocument(),
                    options: null,
                    cancellationToken: effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MongoDB", ex);
            }

            var currentBatch = new DataTable();
            currentBatch.SetColumns(columnNames);

            using (cursor)
            {
                while (await cursor.MoveNextAsync(effectiveCancellationToken))
                {
                    foreach (var doc in cursor.Current)
                    {
                        var row = currentBatch.NewRow();
                        foreach (var col in columnNames)
                        {
                            if (doc.TryGetValue(col, out var val))
                            {
                                row[col] = ConvertBsonValue(val);
                            }
                            else
                            {
                                row[col] = null;
                            }
                        }
                        await currentBatch.AddRowAsync(row);
                        if (keys != null)
                        {
                            // Added after the columns were read. The statement would not see it.
                            if (!doc.Names.All(known.Contains)) throw new DestinationChangedException(_tableName);
                            keys.Add(KeyOf(doc));
                        }

                        if (currentBatch.Rows.Count >= batchSize)
                        {
                            yield return currentBatch;
                            currentBatch = new DataTable();
                            currentBatch.SetColumns(columnNames);
                        }
                    }
                }
            }

            if (currentBatch.Rows.Count > 0)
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
                throw new ExecutionException("No collection specified for MongoDB data source write.");

            try
            {
                // A malformed URL fails in the MongoClient constructor (MongoConfigurationException),
                // so the client is created inside the wrapped region.
                var client = GetClient();
                var db = client.GetDatabase(_databaseName);
                return append
                    ? await InsertAsync(db.GetCollection<BsonDocument>(_tableName), batches, upsert: _keyColumns.Count > 0, effectiveCancellationToken)
                    : await ReplaceAsync(db, batches, check, effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MongoDB", ex);
            }
        }

        /// <summary>
        /// #260: writes the new documents to a second collection and renames it over the old one, which the server does
        /// as one operation. If the server refuses the rename, as it does for a view, the destination stays
        /// as it was.
        /// </summary>
        private async Task<WriteResult> ReplaceAsync(IMongoDatabase db, IAsyncEnumerable<DataTable> batches, CurrentRowsCheck? check, CancellationToken cancellationToken)
        {
            // With w=0 the server never reports a rejected document, and an incomplete collection would replace the old one.
            if (db.Settings?.WriteConcern is { IsAcknowledged: false }) db = db.WithWriteConcern(WriteConcern.Acknowledged);
            var stage = $"etlsql_stage_{Guid.NewGuid():N}";
            WriteResult result;
            try
            {
                // Created here, so that an empty result leaves an empty collection.
                if (check == null)
                    await MutationGuard.SendAsync(MutationGuard.CallEffect, this, () => db.CreateCollectionAsync(stage, null, cancellationToken));
                else
                    await CreateLikeCurrentAsync(db, stage, cancellationToken);
                result = await InsertAsync(db.GetCollection<BsonDocument>(stage), batches, upsert: check == null && _keyColumns.Count > 0, cancellationToken);
                // MongoDB cannot lock a collection, so this is as late as possible: a change after it, during the rename, is lost.
                if (check != null)
                {
                    await EnsureRewriteKeepsEverythingAsync(db, cancellationToken);
                    // A secondary can lag behind and would still show the old documents.
                    await check(ConnectorExceptionWrapper.WrapAsync(
                        ReadBatchesCore(10000, cancellationToken, fromPrimary: true), "MongoDB", ShouldWrapProviderException), cancellationToken);
                }
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                await DropStageAsync(db, stage);
                throw;
            }

            try
            {
                await MutationGuard.SendAsync(MutationGuard.CallEffect, this,
                    () => db.RenameCollectionAsync(stage, _tableName, new RenameCollectionOptions { DropTarget = true }, CancellationToken.None));
                return result;
            }
            catch (Exception ex) when (ex is MongoException or TimeoutException or System.IO.IOException)
            {
                await DropStageAsync(db, stage);
                // The server answered with a plain refusal. The other command errors can follow a rename that took effect.
                if (ex is MongoCommandException and not (MongoWriteConcernException or MongoNotPrimaryException or MongoNodeIsRecoveringException)) throw;
                // No transient kind: a retry could replace the collection a second time.
                throw new ExecutionException(
                    "MongoDB connector error: the connection was lost while the collection was being replaced, so the outcome is unknown. "
                    + "The collection holds either the previous documents or the whole new result. Check it before you run the statement again.");
            }
        }

        /// <summary>
        /// UPDATE, DELETE and MERGE keep the collection, so the one that takes its place gets the same options and indexes.
        /// </summary>
        private async Task CreateLikeCurrentAsync(IMongoDatabase db, string stage, CancellationToken cancellationToken)
        {
            using var found = await db.WithReadPreference(ReadPreference.Primary).ListCollectionsAsync(
                new ListCollectionsOptions { Filter = new BsonDocument("name", _tableName) }, cancellationToken);
            var current = await found.FirstOrDefaultAsync(cancellationToken);
            var create = new BsonDocument("create", stage);
            if (current != null && current.TryGetValue("options", out var options)) create.AddRange(options.AsBsonDocument);
            await MutationGuard.SendAsync(MutationGuard.CallEffect, this,
                () => db.RunCommandAsync<BsonDocument>(create, ReadPreference.Primary, cancellationToken));
            if (current == null || current.GetValue("type", "collection") != "collection") return; // the server refuses to replace a view

            using var listed = await db.GetCollection<BsonDocument>(_tableName).WithReadPreference(ReadPreference.Primary).Indexes.ListAsync(cancellationToken);
            var indexes = (await listed.ToListAsync(cancellationToken))
                .Where(index => index["name"] != "_id_" && !index.Contains("clustered"))
                .Select(index => { index.Remove("ns"); return index; })
                .ToList();
            if (indexes.Count == 0) return;
            await MutationGuard.SendAsync(MutationGuard.CallEffect, this, () => db.RunCommandAsync<BsonDocument>(
                new BsonDocument { ["createIndexes"] = stage, ["indexes"] = new BsonArray(indexes) }, ReadPreference.Primary, cancellationToken));
        }

        /// <summary>#341: every document is written back from its row, so each field must survive that unchanged.</summary>
        private async Task EnsureRewriteKeepsEverythingAsync(IMongoDatabase db, CancellationToken cancellationToken)
        {
            var columns = (await GetColumnsInternalAsync(cancellationToken, fromPrimary: true)).ToHashSet(StringComparer.Ordinal);
            using var cursor = await db.GetCollection<BsonDocument>(_tableName).WithReadPreference(ReadPreference.Primary)
                .FindAsync(new BsonDocument(), options: null, cancellationToken);
            while (await cursor.MoveNextAsync(cancellationToken))
            {
                foreach (var document in cursor.Current)
                {
                    foreach (var field in document)
                    {
                        if (!columns.Contains(field.Name))
                            throw Loses($"the field '{field.Name}' is not in the first document, so ETL-SQL does not read it");
                        if (!SurvivesRewrite(field.Value))
                            throw Loses($"the field '{field.Name}' holds a value of type {field.Value.BsonType} that would be written back differently"
                                + (field.Value.IsBsonDocument || field.Value.IsBsonArray ? ". PARSE_JSON_STRINGS = ON keeps most nested values" : ""));
                    }
                    if (document.Names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != document.ElementCount)
                        throw Loses("a document has two fields whose names differ only in upper and lower case");
                }
            }

            RewriteLosesDataException Loses(string loss) => new(_tableName!, loss, "Use MongoDB's own update or delete commands in another tool, such as mongosh.");
        }

        private bool SurvivesRewrite(BsonValue value)
        {
            try
            {
                var back = ConvertToBsonValue(ConvertBsonValue(value));
                // As bytes, because the driver calls a 32-bit and a 64-bit integer with the same number equal.
                return new BsonDocument("v", back).ToBson().AsSpan().SequenceEqual(new BsonDocument("v", value).ToBson());
            }
            catch (ArgumentException)
            {
                return false; // the driver cannot turn it back into BSON
            }
        }

        /// <summary>A null _id is left out, so that MongoDB generates one. Two documents cannot both have a null _id.</summary>
        private BsonDocument ToDocument(DataTable batch, Row row)
        {
            var doc = new BsonDocument();
            foreach (var col in batch.ColumnNames)
            {
                var value = ConvertToBsonValue(row[col]);
                if (col != "_id" || !value.IsBsonNull) doc[col] = value;
            }
            return doc;
        }

        private async Task DropStageAsync(IMongoDatabase db, string stage)
        {
            try
            {
                await MutationGuard.SendAsync(MutationGuard.CallEffect, this, () => db.DropCollectionAsync(stage, CancellationToken.None));
            }
            catch (Exception ex) when (ex is MongoException or TimeoutException)
            {
                _logger.Warning("MongoDB could not remove the temporary collection {Stage}. Drop it by hand: {Message}", stage, ex.Message);
            }
        }

        private async Task<WriteResult> InsertAsync(IMongoCollection<BsonDocument> coll, IAsyncEnumerable<DataTable> batches, bool upsert, CancellationToken effectiveCancellationToken)
        {
            long rowOrdinal = 0, sent = 0;
            // With w=0 the server does not answer, so nothing is known.
            long? confirmed = coll.Settings?.WriteConcern is { IsAcknowledged: false } ? null : 0;
            await foreach (var batch in batches.WithCancellation(effectiveCancellationToken))
            {
                if (batch.Rows.Count == 0) continue;

                if (!upsert)
                {
                    var docs = new List<BsonDocument>(batch.Rows.Count);
                    foreach (var row in batch.Rows)
                    {
                        var doc = ToDocument(batch, row);
                        docs.Add(doc);
                    }

                    // The driver throws if the server refuses any document.
                    await MutationGuard.SendAsync(MutationGuard.CallEffect, this,
                        () => coll.InsertManyAsync(docs, options: null, cancellationToken: effectiveCancellationToken));
                    confirmed += docs.Count;
                }
                else
                {
                    var resolvedKeys = ResolveBatchKeyColumns(batch.ColumnNames, _keyColumns);
                    var writes = new List<WriteModel<BsonDocument>>(batch.Rows.Count);

                    foreach (var row in batch.Rows)
                    {
                        rowOrdinal++;
                        var filter = new BsonDocument();
                        foreach (var keyCol in resolvedKeys)
                        {
                            var keyVal = row[keyCol];
                            if (keyVal == null || keyVal == DBNull.Value)
                                throw new ExecutionException($"MongoDB upsert failed at row {rowOrdinal}: key column '{keyCol}' is NULL.");

                            filter[keyCol] = ConvertToBsonValue(keyVal);
                        }

                        var doc = ToDocument(batch, row);

                        writes.Add(new ReplaceOneModel<BsonDocument>(filter, doc) { IsUpsert = true });
                    }

                    var result = await MutationGuard.SendAsync(MutationGuard.CallEffect, this,
                        () => coll.BulkWriteAsync(writes, options: null, cancellationToken: effectiveCancellationToken));
                    confirmed = result is { IsAcknowledged: true } ? confirmed + result.MatchedCount + result.Upserts.Count : null;
                }
                sent += batch.Rows.Count;
            }
            var written = new WriteResult(confirmed);
            written.RequireAll(ConnectorType, sent);
            return written;
        }

        public Task<IEnumerable<string>> GetColumnsAsync() => GetColumnsAsync(CancellationToken.None);

        public Task<IEnumerable<string>> GetColumnsAsync(CancellationToken cancellationToken) =>
            GetColumnsInternalAsync(cancellationToken);

        public async Task<IEnumerable<string>> GetTablesAsync(CancellationToken cancellationToken)
        {
            try
            {
                var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
                var client = GetClient();
                var db = client.GetDatabase(_databaseName);
                using var cursor = await db.ListCollectionNamesAsync(cancellationToken: effectiveCancellationToken);
                return await cursor.ToListAsync(effectiveCancellationToken);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MongoDB", ex);
            }
        }

        public Task<IEnumerable<string>> GetTablesAsync() => GetTablesAsync(CancellationToken.None);

        private async Task<IEnumerable<string>> GetColumnsInternalAsync(CancellationToken cancellationToken = default, bool fromPrimary = false)
        {
            if (string.IsNullOrEmpty(_tableName)) return Enumerable.Empty<string>();
            try
            {
                var client = GetClient();
                var db = client.GetDatabase(_databaseName);
                var coll = db.GetCollection<BsonDocument>(_tableName);
                if (fromPrimary) coll = coll.WithReadPreference(ReadPreference.Primary);
                var firstDoc = await coll
                    .Find(new BsonDocument())
                    .FirstOrDefaultAsync(EffectiveCancellationToken(cancellationToken));
                if (firstDoc != null)
                {
                    return firstDoc.Names;
                }
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("MongoDB", ex);
            }
            return new[] { "_id" };
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public IDataSource WithTable(string tableName)
        {
            return new MongodbDataSource(_context!, _connectionString, _databaseName, tableName, _options, _client);
        }

        public ValueTask DisposeAsync()
        {
            _client = null;
            return ValueTask.CompletedTask;
        }

        private object? ConvertBsonValue(BsonValue val)
        {
            if (val == null || val.IsBsonNull) return null;
            if (val.IsBsonDocument || val.IsBsonArray)
            {
                return val.ToJson();
            }
            try
            {
                return BsonTypeMapper.MapToDotNetValue(val);
            }
            catch
            {
                return val.ToString();
            }
        }

        internal BsonValue ConvertToBsonValue(object? val)
        {
            if (val == null || val == DBNull.Value) return BsonNull.Value;
            if (val is decimal dec) return new BsonDecimal128(dec);
            if (val is string strVal)
            {
                if (_parseJsonStrings
                    && ((strVal.StartsWith('{') && strVal.EndsWith('}'))
                        || (strVal.StartsWith('[') && strVal.EndsWith(']'))))
                {
                    try
                    {
                        return strVal[0] == '{'
                            ? BsonDocument.Parse(strVal)
                            : MongoDB.Bson.Serialization.BsonSerializer.Deserialize<BsonArray>(strVal);
                    }
                    catch (Exception)
                    {
                        return new BsonString(strVal); // it only looks like JSON
                    }
                }
                return new BsonString(strVal);
            }
            return BsonValue.Create(val);
        }

        private static IReadOnlyList<string> ResolveBatchKeyColumns(IReadOnlyList<string> batchColumns, IReadOnlyList<string> configuredKeys)
        {
            var resolved = new List<string>(configuredKeys.Count);
            foreach (var key in configuredKeys)
            {
                var match = batchColumns.FirstOrDefault(c => string.Equals(c, key, StringComparison.OrdinalIgnoreCase));
                if (match == null)
                    throw new ExecutionException($"MongoDB upsert failed: KEY_COLUMNS entry '{key}' was not found in the source batch columns.");
                resolved.Add(match);
            }
            return resolved;
        }

        private static bool ShouldWrapProviderException(Exception ex) =>
            ex is MongoException or InvalidOperationException;

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);
    }
}
