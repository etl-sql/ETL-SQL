using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using Neo4j.Driver;

namespace ETL_SQL.Connectors.Neo4j
{
    public class Neo4jDataSource : IDatabaseSource, ITransactionalDataSource, ICheckedReplacement
    {
        private readonly string _connectionString;
        private readonly string? _tableName;
        private readonly Dictionary<string, string>? _options;
        private readonly IExecutionContext? _context;
        private readonly string? _uriUser;
        private readonly string? _uriPassword;
        private readonly bool _ownsDriver;
        private readonly bool _ownsTransaction;
        private IDriver? _driver;
        private IAsyncSession? _transactionSession;
        private IAsyncTransaction? _activeTransaction;

        public Neo4jDataSource(
            IExecutionContext context,
            string connectionString,
            string? tableName = null,
            Dictionary<string, string>? options = null,
            IDriver? driver = null,
            bool ownsDriver = false,
            IAsyncSession? transactionSession = null,
            IAsyncTransaction? activeTransaction = null,
            bool ownsTransaction = true)
        {
            _context = context;
            _tableName = tableName;
            _options = options;
            _driver = driver;
            _ownsDriver = driver == null || ownsDriver;
            _transactionSession = transactionSession;
            _activeTransaction = activeTransaction;
            _ownsTransaction = ownsTransaction;

            string connStr = connectionString;
            if (options != null && string.IsNullOrEmpty(connStr))
            {
                var conn = new Neo4jConnector();
                connStr = conn.BuildConnectionString(options);
            }
            _connectionString = StripUserInfo(connStr, out _uriUser, out _uriPassword);
        }

        public string Path => _tableName ?? _options?.GetValueOrDefault("DATABASE", "neo4j") ?? "neo4j";
        public Dictionary<string, string>? Options => _options;
        public string ConnectorType => "NEO4J";
        public WriteContract Writes => Neo4jConnector.Contract;
        public string ConnectionString => _connectionString;
        public string Dialect => "NEO4J";
        public bool SupportsSqlPushdown => false;

        private IDriver GetDriver()
        {
            if (_driver != null) return _driver;

            var connectorOptions = new Dictionary<string, string>(_options ?? new(), StringComparer.OrdinalIgnoreCase);

            string connStr = _connectionString;
            if (string.IsNullOrEmpty(connStr))
            {
                var conn = new Neo4jConnector();
                connStr = conn.BuildConnectionString(connectorOptions);
                connStr = StripUserInfo(connStr, out _, out _);
            }

            connectorOptions.TryGetValue("USER", out var user);
            connectorOptions.TryGetValue("PASSWORD", out var password);
            user ??= _uriUser;
            password ??= _uriPassword;

            if (password != null && password.StartsWith("ENC:") && _context != null)
            {
                password = _context.DecryptValue(password);
            }

            IAuthToken authToken = AuthTokens.None;
            if (!string.IsNullOrEmpty(user) || !string.IsNullOrEmpty(password))
            {
                authToken = AuthTokens.Basic(user ?? "", password ?? "");
            }

            int timeoutSecs = 30;
            if (connectorOptions.TryGetValue("TIMEOUT_SECONDS", out var timeoutStr) && int.TryParse(timeoutStr, out var parsedSecs) && parsedSecs > 0)
            {
                timeoutSecs = parsedSecs;
            }

            _driver = GraphDatabase.Driver(connStr, authToken, o => o.WithConnectionTimeout(TimeSpan.FromSeconds(timeoutSecs)));
            return _driver;
        }

        public async Task<string> GetVersionAsync()
        {
            var driver = GetDriver();
            var database = _options?.GetValueOrDefault("DATABASE", "neo4j") ?? "neo4j";

            try
            {
                var session = driver.AsyncSession(o => o.WithDatabase(database));
                await using (session)
                {
                    var result = await session.RunAsync("CALL dbms.components() YIELD name, versions, edition RETURN versions[0] AS version, edition");
                    if (await result.FetchAsync())
                    {
                        var version = result.Current["version"]?.ToString() ?? "Unknown";
                        var edition = result.Current["edition"]?.ToString() ?? "Unknown";
                        return $"Neo4j Connector v1.0 (Connected - Server Version: {version} {edition})";
                    }
                }
                return "Neo4j Connector v1.0 (Connected)";
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Neo4j", ex);
            }
        }

        public HashSet<string> GetSupportedFunctions() => new();

        public Task<IEnumerable<string>> GetTablesAsync() => GetTablesAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetTablesAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var driver = GetDriver();
            var database = _options?.GetValueOrDefault("DATABASE", "neo4j") ?? "neo4j";

            var tables = new List<string>();
            try
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                var session = driver.AsyncSession(o => o.WithDatabase(database));
                await using (session)
                {
                    var labelResult = await session.RunAsync("CALL db.labels() YIELD label");
                    while (await labelResult.FetchAsync())
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        var label = labelResult.Current["label"]?.ToString();
                        if (!string.IsNullOrEmpty(label))
                        {
                            tables.Add($"NODE_{label.ToUpperInvariant()}");
                        }
                    }

                    var relResult = await session.RunAsync("CALL db.relationshipTypes() YIELD relationshipType");
                    while (await relResult.FetchAsync())
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        var relType = relResult.Current["relationshipType"]?.ToString();
                        if (!string.IsNullOrEmpty(relType))
                        {
                            tables.Add($"EDGE_{relType.ToUpperInvariant()}");
                        }
                    }
                }
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Neo4j", ex);
            }
            return tables;
        }

        public Task<IEnumerable<string>> GetViewsAsync() => Task.FromResult(Enumerable.Empty<string>());

        public Task<IEnumerable<string>> GetViewsAsync(CancellationToken cancellationToken)
        {
            EffectiveCancellationToken(cancellationToken).ThrowIfCancellationRequested();
            return GetViewsAsync();
        }

        public Task<IEnumerable<string>> GetColumnsAsync() => GetColumnsAsync(CancellationToken.None);

        public Task<IEnumerable<string>> GetColumnsAsync(CancellationToken cancellationToken) =>
            GetColumnsInternalAsync(_tableName ?? "", cancellationToken);

        public Task<IEnumerable<string>> GetColumnsAsync(string tableName) => GetColumnsAsync(tableName, CancellationToken.None);

        public Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken) =>
            GetColumnsInternalAsync(tableName, cancellationToken);

        private async Task<IEnumerable<string>> GetColumnsInternalAsync(string tableName, CancellationToken cancellationToken, IAsyncQueryRunner? within = null)
        {
            if (string.IsNullOrEmpty(tableName)) return Enumerable.Empty<string>();
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);

            var driver = GetDriver();
            var database = _options?.GetValueOrDefault("DATABASE", "neo4j") ?? "neo4j";
            var schemaSampleSize = GetNonNegativeIntOption("SCHEMA_SAMPLE_SIZE", 1000);

            var columns = new List<string>();

            if (tableName.StartsWith("NODE_", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var column in NodeColumns) columns.Add(column);

                var label = tableName.Substring(5);
                var actualLabel = await ResolveActualLabelOrTypeAsync(label, isNode: true, effectiveCancellationToken, within);

                try
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    var session = OpenRead(driver, database, within);
                    await using (session)
                    {
                        var labelIdentifier = QuoteCypherIdentifier(actualLabel);
                        var query = schemaSampleSize == 0
                            ? $"MATCH (n:{labelIdentifier}) UNWIND keys(n) AS prop RETURN DISTINCT prop ORDER BY prop"
                            : $"MATCH (n:{labelIdentifier}) WITH n LIMIT $sampleSize UNWIND keys(n) AS prop RETURN DISTINCT prop ORDER BY prop";
                        var result = schemaSampleSize == 0
                            ? await session.Runner.RunAsync(query)
                            : await session.Runner.RunAsync(query, new { sampleSize = schemaSampleSize });
                        while (await result.FetchAsync())
                        {
                            effectiveCancellationToken.ThrowIfCancellationRequested();
                            var propName = result.Current["prop"]?.ToString();
                            if (propName != null && !columns.Contains(propName))
                            {
                                columns.Add(propName);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ShouldWrapProviderException(ex))
                {
                    throw ConnectorExceptionWrapper.Wrap("Neo4j", ex);
                }
            }
            else if (tableName.StartsWith("EDGE_", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var column in EdgeColumns) columns.Add(column);

                var relType = tableName.Substring(5);
                var actualType = await ResolveActualLabelOrTypeAsync(relType, isNode: false, effectiveCancellationToken, within);

                try
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    var session = OpenRead(driver, database, within);
                    await using (session)
                    {
                        var typeIdentifier = QuoteCypherIdentifier(actualType);
                        var query = schemaSampleSize == 0
                            ? $"MATCH ()-[r:{typeIdentifier}]->() UNWIND keys(r) AS prop RETURN DISTINCT prop ORDER BY prop"
                            : $"MATCH ()-[r:{typeIdentifier}]->() WITH r LIMIT $sampleSize UNWIND keys(r) AS prop RETURN DISTINCT prop ORDER BY prop";
                        var result = schemaSampleSize == 0
                            ? await session.Runner.RunAsync(query)
                            : await session.Runner.RunAsync(query, new { sampleSize = schemaSampleSize });
                        while (await result.FetchAsync())
                        {
                            effectiveCancellationToken.ThrowIfCancellationRequested();
                            var propName = result.Current["prop"]?.ToString();
                            if (propName != null && !columns.Contains(propName))
                            {
                                columns.Add(propName);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ShouldWrapProviderException(ex))
                {
                    throw ConnectorExceptionWrapper.Wrap("Neo4j", ex);
                }
            }

            return columns;
        }

        private async Task<string> ResolveActualLabelOrTypeAsync(
            string name,
            bool isNode,
            CancellationToken cancellationToken = default,
            IAsyncQueryRunner? within = null)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var driver = GetDriver();
            var database = _options?.GetValueOrDefault("DATABASE", "neo4j") ?? "neo4j";

            try
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                var session = OpenRead(driver, database, within);
                await using (session)
                {
                    if (isNode)
                    {
                        var result = await session.Runner.RunAsync("CALL db.labels() YIELD label");
                        while (await result.FetchAsync())
                        {
                            effectiveCancellationToken.ThrowIfCancellationRequested();
                            var label = result.Current["label"]?.ToString();
                            if (string.Equals(label, name, StringComparison.OrdinalIgnoreCase))
                            {
                                return label!;
                            }
                        }
                    }
                    else
                    {
                        var result = await session.Runner.RunAsync("CALL db.relationshipTypes() YIELD relationshipType");
                        while (await result.FetchAsync())
                        {
                            effectiveCancellationToken.ThrowIfCancellationRequested();
                            var relType = result.Current["relationshipType"]?.ToString();
                            if (string.Equals(relType, name, StringComparison.OrdinalIgnoreCase))
                            {
                                return relType!;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Neo4j", ex);
            }
            return name;
        }

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(
                ReadBatchesCore(batchSize, cancellationToken),
                "Neo4j",
                ShouldWrapProviderException);

        private async IAsyncEnumerable<DataTable> ReadBatchesCore(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken = default,
            IAsyncQueryRunner? within = null)
        {
            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for Neo4j data source read.");
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);

            var driver = GetDriver();
            var database = _options?.GetValueOrDefault("DATABASE", "neo4j") ?? "neo4j";

            var columnNames = (await GetColumnsInternalAsync(_tableName, effectiveCancellationToken, within)).ToList();

            var currentBatch = new DataTable();
            currentBatch.SetColumns(columnNames);

            var session = OpenRead(driver, database, within);
            await using (session)
            {
                if (_tableName.StartsWith("NODE_", StringComparison.OrdinalIgnoreCase))
                {
                    var label = _tableName.Substring(5);
                    var actualLabel = await ResolveActualLabelOrTypeAsync(label, isNode: true, effectiveCancellationToken, within);
                    var labelIdentifier = QuoteCypherIdentifier(actualLabel);
                    var query = $"MATCH (n:{labelIdentifier}) RETURN n";

                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    var result = await session.Runner.RunAsync(query);
                    while (await result.FetchAsync())
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        var node = result.Current["n"] as INode;
                        if (node == null) continue;

                        var row = currentBatch.NewRow();
                        row["_id"] = node.ElementId;
                        row["_labels"] = string.Join(",", node.Labels);

                        foreach (var col in columnNames)
                        {
                            if (NodeColumns.Contains(col)) continue;
                            if (node.Properties.TryGetValue(col, out var val))
                            {
                                row[col] = val;
                            }
                            else
                            {
                                row[col] = null;
                            }
                        }

                        await currentBatch.AddRowAsync(row);

                        if (currentBatch.Rows.Count >= batchSize)
                        {
                            yield return currentBatch;
                            currentBatch = new DataTable();
                            currentBatch.SetColumns(columnNames);
                        }
                    }
                }
                else if (_tableName.StartsWith("EDGE_", StringComparison.OrdinalIgnoreCase))
                {
                    var relType = _tableName.Substring(5);
                    var actualType = await ResolveActualLabelOrTypeAsync(relType, isNode: false, effectiveCancellationToken, within);
                    var typeIdentifier = QuoteCypherIdentifier(actualType);
                    var query = $"MATCH (from)-[r:{typeIdentifier}]->(to) RETURN r, elementId(from) AS _from_id, labels(from) AS _from_labels, elementId(to) AS _to_id, labels(to) AS _to_labels";

                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    var result = await session.Runner.RunAsync(query);
                    while (await result.FetchAsync())
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        var rel = result.Current["r"] as IRelationship;
                        if (rel == null) continue;

                        var fromId = result.Current["_from_id"]?.ToString();
                        var toId = result.Current["_to_id"]?.ToString();
                        var fromLabels = result.Current["_from_labels"] as IEnumerable<object>;
                        var toLabels = result.Current["_to_labels"] as IEnumerable<object>;

                        var row = currentBatch.NewRow();
                        row["_id"] = rel.ElementId;
                        row["_from_id"] = fromId;
                        row["_to_id"] = toId;
                        row["_from_label"] = fromLabels != null ? string.Join(",", fromLabels) : null;
                        row["_to_label"] = toLabels != null ? string.Join(",", toLabels) : null;

                        foreach (var col in columnNames)
                        {
                            if (EdgeColumns.Contains(col)) continue;
                            if (rel.Properties.TryGetValue(col, out var val))
                            {
                                row[col] = val;
                            }
                            else
                            {
                                row[col] = null;
                            }
                        }

                        await currentBatch.AddRowAsync(row);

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

        /// <summary>
        /// Reads see what the open transaction wrote. Outside it, a statement that rewrites nodes would start from
        /// their old state and lose the transaction's own changes.
        /// </summary>
        private ReadScope OpenRead(IDriver driver, string database, IAsyncQueryRunner? within) =>
            (within ?? _activeTransaction) is { } open
                ? new ReadScope(open, Owned: false)
                : new ReadScope(driver.AsyncSession(o => o.WithDatabase(database)), Owned: true);

        private sealed record ReadScope(IAsyncQueryRunner Runner, bool Owned) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => Owned ? Runner.DisposeAsync() : ValueTask.CompletedTask;
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            WriteAsync(batches, append, null, cancellationToken);

        public Task ReplaceAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck check, CancellationToken cancellationToken) =>
            WriteAsync(batches, append: false, check, cancellationToken);

        /// <summary>
        /// #260: removes the current nodes or relationships. With a check, a write to each one locks it first. New ones
        /// cannot be locked out, so the number removed must match the number checked.
        /// </summary>
        private async Task RemoveCurrentAsync(IAsyncQueryRunner tx, string match, string variable, string delete, CurrentRowsCheck? check, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (check == null)
            {
                await RunToEndAsync(tx, $"{match} {delete} {variable}");
                return;
            }

            await RunToEndAsync(tx, $"{match} SET {variable}.__etlsql_lock = true REMOVE {variable}.__etlsql_lock");
            await EnsureRewriteKeepsEverythingAsync(tx, match, variable, cancellationToken);
            long rows = 0;
            async IAsyncEnumerable<DataTable> Counted()
            {
                await foreach (var batch in ReadBatchesCore(10000, cancellationToken, within: tx))
                {
                    rows += batch.Rows.Count;
                    yield return batch;
                }
            }
            await check(Counted(), cancellationToken);
            var removed = (await RunToEndAsync(tx, $"{match} {delete} {variable}")).Counters;
            if ((variable == "n" ? removed.NodesDeleted : removed.RelationshipsDeleted) != rows) throw new DestinationChangedException(_tableName!);
        }

        // Columns that ETL-SQL adds to a row. They are never written as properties, so a property with such a name is not visible.
        private static readonly string[] NodeColumns = ["_id", "_labels"];
        private static readonly string[] EdgeColumns = ["_id", "_from_id", "_to_id", "_from_label", "_to_label"];
        private static readonly string[] EdgeKeyColumns = ["_from_key", "_to_key"];

        /// <summary>#341: nodes and relationships are deleted and created again from their rows, so everything on them must survive that unchanged.</summary>
        private async Task EnsureRewriteKeepsEverythingAsync(IAsyncQueryRunner tx, string match, string variable, CancellationToken cancellationToken)
        {
            var columns = (await GetColumnsInternalAsync(_tableName!, cancellationToken, tx)).ToHashSet(StringComparer.Ordinal);
            var reserved = variable == "n" ? NodeColumns : [.. EdgeColumns, .. EdgeKeyColumns];
            var found = await tx.RunAsync(variable == "n"
                ? $"{match} RETURN n AS item, size([(n)--() | 1]) AS links"
                : $"{match} RETURN r AS item, 0 AS links");
            while (await found.FetchAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (found.Current["links"].As<long>() > 0) throw Loses("the nodes have relationships, which would be deleted");
                var item = found.Current["item"].As<IEntity>();
                if (item is INode { Labels.Count: > 1 } node) throw Loses($"a node has more than one label ({string.Join(", ", node.Labels)}), and only one would be kept");
                foreach (var (name, value) in item.Properties)
                {
                    if (reserved.Contains(name, StringComparer.OrdinalIgnoreCase))
                        throw Loses($"the property '{name}' has the name of a column that ETL-SQL adds itself, so it would not be written back");
                    if (!columns.Contains(name))
                        throw Loses($"the property '{name}' is not in the sample that ETL-SQL reads its columns from. SCHEMA_SAMPLE_SIZE = 0 reads them all");
                    if (!SurvivesRewrite(value, name))
                        throw Loses($"the property '{name}' holds a value of type {value.GetType().Name} that would be written back differently");
                }
                if (item.Properties.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != item.Properties.Count)
                    throw Loses("two properties have names that differ only in upper and lower case");
            }

            RewriteLosesDataException Loses(string loss) => new(_tableName!, loss, "Use Cypher in EXECUTE to change only the matching nodes or relationships.");
        }

        private static bool SurvivesRewrite(object? value, string name)
        {
            try
            {
                return SameValue(value, NormalizePropertyValue(value, name));
            }
            catch (ExecutionException)
            {
                return false; // it cannot be written at all
            }
        }

        private static bool SameValue(object? one, object? other) =>
            one is IList list && other is IList others
                ? list.Count == others.Count && list.Cast<object?>().Zip(others.Cast<object?>()).All(pair => SameValue(pair.First, pair.Second))
                : one is null ? other is null : one.GetType() == other?.GetType() && one.Equals(other);

        private async Task WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CurrentRowsCheck? check, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (_context != null && _context.IsWhatIf) return;

            if (string.IsNullOrEmpty(_tableName))
                throw new ExecutionException("No table specified for Neo4j data source write.");

            var driver = GetDriver();
            var database = _options?.GetValueOrDefault("DATABASE", "neo4j") ?? "neo4j";

            try
            {
                if (_tableName.StartsWith("NODE_", StringComparison.OrdinalIgnoreCase))
                {
                    var label = _tableName.Substring(5);
                    var actualLabel = await ResolveActualLabelOrTypeAsync(label, isNode: true, effectiveCancellationToken);
                    var labelIdentifier = QuoteCypherIdentifier(actualLabel);
                    var keyColumns = GetOptionList("KEY_COLUMNS");
                    var mergeKey = keyColumns.Count > 0
                        ? "{ " + string.Join(", ", keyColumns.Select(c => $"{QuoteCypherIdentifier(c)}: row.{QuoteCypherIdentifier(c)}")) + " }"
                        : "";
                    // A rewrite creates every row again, so that rows with the same key are not merged into one.
                    var writeCypher = keyColumns.Count > 0 && check == null
                        ? $"UNWIND $rows AS row MERGE (n:{labelIdentifier} {mergeKey}) SET n += row"
                        : $"UNWIND $rows AS row CREATE (n:{labelIdentifier}) SET n += row";

                    async Task WriteNodesAsync(IAsyncQueryRunner tx)
                    {
                        if (!append)
                            await RemoveCurrentAsync(tx, $"MATCH (n:{labelIdentifier})", "n", "DETACH DELETE", check, effectiveCancellationToken);

                        await foreach (var batch in batches.WithCancellation(effectiveCancellationToken))
                        {
                            effectiveCancellationToken.ThrowIfCancellationRequested();
                            if (batch.Rows.Count == 0) continue;

                            var rowsList = new List<Dictionary<string, object?>>();
                            foreach (var row in batch.Rows)
                            {
                                var propDict = new Dictionary<string, object?>();
                                foreach (var col in batch.ColumnNames)
                                {
                                    if (NodeColumns.Contains(col)) continue;
                                    propDict[col] = NormalizePropertyValue(row[col], col);
                                }
                                foreach (var keyColumn in keyColumns)
                                {
                                    if (!propDict.ContainsKey(keyColumn) || propDict[keyColumn] == null)
                                    {
                                        throw new ExecutionException($"Neo4j NODE write requires non-null KEY_COLUMNS value '{keyColumn}'.");
                                    }
                                }
                                rowsList.Add(propDict);
                            }

                            effectiveCancellationToken.ThrowIfCancellationRequested();
                            await RunToEndAsync(tx, writeCypher, new { rows = rowsList });
                        }
                    }

                    await WriteInOneTransactionAsync(driver, database, WriteNodesAsync, replacing: !append, effectiveCancellationToken);
                }
                else if (_tableName.StartsWith("EDGE_", StringComparison.OrdinalIgnoreCase))
                {
                    var relType = _tableName.Substring(5);
                    var actualType = await ResolveActualLabelOrTypeAsync(relType, isNode: false, effectiveCancellationToken);
                    var typeIdentifier = QuoteCypherIdentifier(actualType);
                    var edgeKeyColumns = GetOptionList("KEY_COLUMNS");
                    var fromLabel = GetOption("FROM_LABEL");
                    var toLabel = GetOption("TO_LABEL");
                    var fromKeyColumn = GetOption("FROM_KEY_COLUMN") ?? "id";
                    var toKeyColumn = GetOption("TO_KEY_COLUMN") ?? "id";
                    var canResolveByKey = !string.IsNullOrEmpty(fromLabel) && !string.IsNullOrEmpty(toLabel);
                    // A rewrite must not leave out a relationship that was there.
                    var skipMissingEndpoints = check == null && GetBooleanOption("SKIP_MISSING_ENDPOINTS", defaultValue: false);
                    var edgeMergeCypher = edgeKeyColumns.Count > 0 && check == null
                        ? "MERGE (from)-[r:" + typeIdentifier + " { " + string.Join(", ", edgeKeyColumns.Select(c => $"{QuoteCypherIdentifier(c)}: row.properties.{QuoteCypherIdentifier(c)}")) + " }]->(to)"
                        : $"CREATE (from)-[r:{typeIdentifier}]->(to)";

                    async Task WriteEdgesAsync(IAsyncQueryRunner tx)
                    {
                        if (!append)
                            await RemoveCurrentAsync(tx, $"MATCH ()-[r:{typeIdentifier}]->()", "r", "DELETE", check, effectiveCancellationToken);

                        await foreach (var batch in batches.WithCancellation(effectiveCancellationToken))
                        {
                            effectiveCancellationToken.ThrowIfCancellationRequested();
                            if (batch.Rows.Count == 0) continue;

                            var rowsList = new List<object>();
                            foreach (var row in batch.Rows)
                            {
                                var fromId = row["_from_id"]?.ToString();
                                var toId = row["_to_id"]?.ToString();
                                var fromKey = row["_from_key"]?.ToString();
                                var toKey = row["_to_key"]?.ToString();
                                if (!canResolveByKey && (string.IsNullOrEmpty(fromId) || string.IsNullOrEmpty(toId)))
                                {
                                    if (skipMissingEndpoints) continue;
                                    throw new ExecutionException("Neo4j EDGE write requires non-null _from_id and _to_id values when FROM_LABEL and TO_LABEL are not set.");
                                }
                                if (canResolveByKey && (string.IsNullOrEmpty(fromKey) || string.IsNullOrEmpty(toKey)))
                                {
                                    if (skipMissingEndpoints) continue;
                                    throw new ExecutionException("Neo4j EDGE write requires non-null _from_key and _to_key values when FROM_LABEL and TO_LABEL are set.");
                                }

                                var propDict = new Dictionary<string, object?>();
                                foreach (var col in batch.ColumnNames)
                                {
                                    if (EdgeColumns.Contains(col) || EdgeKeyColumns.Contains(col)) continue;
                                    propDict[col] = NormalizePropertyValue(row[col], col);
                                }
                                foreach (var keyColumn in edgeKeyColumns)
                                {
                                    if (!propDict.ContainsKey(keyColumn) || propDict[keyColumn] == null)
                                    {
                                        throw new ExecutionException($"Neo4j EDGE write requires non-null KEY_COLUMNS value '{keyColumn}'.");
                                    }
                                }

                                rowsList.Add(new
                                {
                                    fromId = fromId,
                                    toId = toId,
                                    fromKey = fromKey,
                                    toKey = toKey,
                                    properties = propDict
                                });
                            }

                            if (rowsList.Count == 0) continue;

                            if (canResolveByKey)
                            {
                                effectiveCancellationToken.ThrowIfCancellationRequested();
                                var cursor = await tx.RunAsync($@"
                                UNWIND $rows AS row
                                MATCH (from:{QuoteCypherIdentifier(fromLabel!)}) WHERE from.{QuoteCypherIdentifier(fromKeyColumn)} = row.fromKey
                                MATCH (to:{QuoteCypherIdentifier(toLabel!)}) WHERE to.{QuoteCypherIdentifier(toKeyColumn)} = row.toKey
                                {edgeMergeCypher}
                                SET r += row.properties
                                RETURN count(r) AS written", new { rows = rowsList });
                                await ValidateEdgeWriteCountAsync(cursor, rowsList.Count, skipMissingEndpoints, effectiveCancellationToken);
                            }
                            else
                            {
                                effectiveCancellationToken.ThrowIfCancellationRequested();
                                var cursor = await tx.RunAsync($@"
                                UNWIND $rows AS row
                                MATCH (from) WHERE elementId(from) = row.fromId
                                MATCH (to) WHERE elementId(to) = row.toId
                                {edgeMergeCypher}
                                SET r += row.properties
                                RETURN count(r) AS written", new { rows = rowsList });
                                await ValidateEdgeWriteCountAsync(cursor, rowsList.Count, skipMissingEndpoints, effectiveCancellationToken);
                            }
                        }
                    }

                    await WriteInOneTransactionAsync(driver, database, WriteEdgesAsync, replacing: !append, effectiveCancellationToken);
                }
                else
                {
                    throw new ExecutionException("Neo4j writes require a virtual table named NODE_<LABEL> or EDGE_<TYPE>.");
                }
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Neo4j", ex);
            }
        }

        public async Task TruncateAsync()
        {
            if (_context != null && _context.IsWhatIf) return;

            var driver = GetDriver();
            var database = _options?.GetValueOrDefault("DATABASE", "neo4j") ?? "neo4j";

            try
            {
                if (!string.IsNullOrEmpty(_tableName) && _tableName.StartsWith("NODE_", StringComparison.OrdinalIgnoreCase))
                {
                    var label = _tableName.Substring(5);
                    var actualLabel = await ResolveActualLabelOrTypeAsync(label, isNode: true);
                    var labelIdentifier = QuoteCypherIdentifier(actualLabel);
                    await RunWriteAsync(driver, database, async tx =>
                    {
                        await tx.RunAsync($"MATCH (n:{labelIdentifier}) DETACH DELETE n");
                    });
                    return;
                }

                if (!string.IsNullOrEmpty(_tableName) && _tableName.StartsWith("EDGE_", StringComparison.OrdinalIgnoreCase))
                {
                    var relType = _tableName.Substring(5);
                    var actualType = await ResolveActualLabelOrTypeAsync(relType, isNode: false);
                    var typeIdentifier = QuoteCypherIdentifier(actualType);
                    await RunWriteAsync(driver, database, async tx =>
                    {
                        await tx.RunAsync($"MATCH ()-[r:{typeIdentifier}]->() DELETE r");
                    });
                    return;
                }

                if (!string.IsNullOrEmpty(_tableName))
                {
                    throw new ExecutionException("Neo4j truncate requires a virtual table named NODE_<LABEL> or EDGE_<TYPE>.");
                }

                await RunWriteAsync(driver, database, async tx =>
                {
                    await tx.RunAsync("MATCH (n) DETACH DELETE n");
                });
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Neo4j", ex);
            }
        }

        public IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null) =>
            ExecuteRawSql(sql, parameters, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql,
            IEnumerable<object?>? parameters,
            CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(
                ExecuteRawSqlCore(sql, parameters, cancellationToken),
                "Neo4j",
                ShouldWrapProviderException);

        private async IAsyncEnumerable<DataTable> ExecuteRawSqlCore(
            string sql,
            IEnumerable<object?>? parameters = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (_context != null && _context.IsWhatIf && IsMutatingCypher(sql))
            {
                yield break;
            }

            var driver = GetDriver();
            var database = _options?.GetValueOrDefault("DATABASE", "neo4j") ?? "neo4j";

            var paramDict = new Dictionary<string, object?>();
            string cypherQuery = RewritePositionalParameters(sql, parameters?.ToList(), paramDict);

            if (_activeTransaction != null)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                var resultCursor = await _activeTransaction.RunAsync(cypherQuery, paramDict);
                await foreach (var batch in ReadResultCursorAsync(resultCursor, effectiveCancellationToken)
                    .WithCancellation(effectiveCancellationToken))
                {
                    yield return batch;
                }
                yield break;
            }

            var session = driver.AsyncSession(o => o.WithDatabase(database));
            await using (session)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                var resultCursor = await session.RunAsync(cypherQuery, paramDict);
                await foreach (var batch in ReadResultCursorAsync(resultCursor, effectiveCancellationToken)
                    .WithCancellation(effectiveCancellationToken))
                {
                    yield return batch;
                }
            }
        }

        private async IAsyncEnumerable<DataTable> ReadResultCursorAsync(
            IResultCursor resultCursor,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var keys = (await resultCursor.KeysAsync()).ToList();
            var currentBatch = new DataTable();
            currentBatch.SetColumns(keys);

            while (await resultCursor.FetchAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = currentBatch.NewRow();
                foreach (var key in keys)
                {
                    row[key] = ConvertNeo4jValue(resultCursor.Current[key]);
                }
                await currentBatch.AddRowAsync(row);

                if (currentBatch.Rows.Count >= 10000)
                {
                    yield return currentBatch;
                    currentBatch = new DataTable();
                    currentBatch.SetColumns(keys);
                }
            }

            if (currentBatch.Rows.Count > 0)
            {
                yield return currentBatch;
            }
        }

        private object? ConvertNeo4jValue(object? val)
        {
            if (val == null) return null;
            if (val is INode node)
            {
                var dict = new Dictionary<string, object?>(node.Properties);
                dict["_id"] = node.ElementId;
                dict["_labels"] = node.Labels;
                return System.Text.Json.JsonSerializer.Serialize(dict);
            }
            if (val is IRelationship rel)
            {
                var dict = new Dictionary<string, object?>(rel.Properties);
                dict["_id"] = rel.ElementId;
                dict["_from_id"] = rel.StartNodeElementId;
                dict["_to_id"] = rel.EndNodeElementId;
                dict["_type"] = rel.Type;
                return System.Text.Json.JsonSerializer.Serialize(dict);
            }
            if (val is IDictionary<string, object> dictVal)
            {
                return System.Text.Json.JsonSerializer.Serialize(dictVal);
            }
            if (val is IEnumerable<object> listVal)
            {
                return System.Text.Json.JsonSerializer.Serialize(listVal);
            }
            return val;
        }

        private static async Task ValidateEdgeWriteCountAsync(
            IResultCursor cursor,
            int expectedRows,
            bool skipMissingEndpoints,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await cursor.FetchAsync()) return;
            cancellationToken.ThrowIfCancellationRequested();

            var written = Convert.ToInt64(cursor.Current["written"]);
            if (!skipMissingEndpoints && written != expectedRows)
            {
                throw new ExecutionException($"Neo4j EDGE write matched {written} relationship endpoint pair(s) for {expectedRows} input row(s). Verify endpoint IDs or endpoint key labels/columns.");
            }
        }

        /// <summary>
        /// Rewrites positional <c>?</c> and <c>?N</c> placeholders to Cypher <c>$pN</c> parameters,
        /// skipping string literals, backtick identifiers and comments: a <c>?</c> inside
        /// <c>'what?'</c> is text, not a parameter. Every supplied value is also bound as
        /// <c>$p1..$pN</c>, so a query may name the parameters directly.
        /// </summary>
        internal static string RewritePositionalParameters(
            string cypher, IReadOnlyList<object?>? parameters, Dictionary<string, object?> bound)
        {
            var sb = new System.Text.StringBuilder(cypher.Length + 8);
            int sequential = 1;
            int len = cypher.Length;
            for (int i = 0; i < len; i++)
            {
                char c = cypher[i];
                if (c is '\'' or '"' or '`')
                {
                    int end = i + 1;
                    while (end < len)
                    {
                        if (c != '`' && cypher[end] == '\\' && end + 1 < len) { end += 2; continue; }
                        if (cypher[end] == c)
                        {
                            if (end + 1 < len && cypher[end + 1] == c) { end += 2; continue; }
                            break;
                        }
                        end++;
                    }
                    int stop = Math.Min(end, len - 1);
                    sb.Append(cypher, i, stop - i + 1);
                    i = stop;
                    continue;
                }
                if (c == '/' && i + 1 < len && (cypher[i + 1] == '/' || cypher[i + 1] == '*'))
                {
                    bool block = cypher[i + 1] == '*';
                    int end = block ? cypher.IndexOf("*/", i + 2, StringComparison.Ordinal) : cypher.IndexOf('\n', i + 2);
                    int stop = end < 0 ? len - 1 : (block ? end + 1 : end);
                    sb.Append(cypher, i, stop - i + 1);
                    i = stop;
                    continue;
                }
                if (c == '?')
                {
                    int j = i + 1;
                    while (j < len && char.IsAsciiDigit(cypher[j])) j++;
                    int index = j > i + 1 ? int.Parse(cypher.AsSpan(i + 1, j - i - 1), System.Globalization.CultureInfo.InvariantCulture) : sequential++;
                    var name = $"p{index}";
                    sb.Append('$').Append(name);
                    if (parameters != null)
                        bound[name] = index >= 1 && index <= parameters.Count ? parameters[index - 1] : null;
                    i = j - 1;
                    continue;
                }
                sb.Append(c);
            }

            if (parameters != null)
            {
                for (int p = 0; p < parameters.Count; p++)
                    bound.TryAdd($"p{p + 1}", parameters[p]);
            }
            return sb.ToString();
        }

        internal static object? NormalizePropertyValue(object? value, string columnName)
        {
            if (value == null || value == DBNull.Value) return null;
            if (value is string or bool or int or long or float or double) return value;
            if (value is short or byte or sbyte or uint or ushort) return Convert.ToInt64(value);
            if (value is ulong ulongValue)
            {
                if (ulongValue > long.MaxValue)
                {
                    throw new ExecutionException($"Neo4j property '{columnName}' contains an unsigned integer larger than Neo4j signed integer storage supports.");
                }
                return Convert.ToInt64(ulongValue);
            }
            // Engine integers are decimal at runtime. Store a whole value as a Neo4j INTEGER so ids keep
            // their type and do not lose precision above 2^53; only a fractional value becomes FLOAT.
            if (value is decimal decimalValue)
            {
                return decimalValue == decimal.Truncate(decimalValue)
                       && decimalValue >= long.MinValue && decimalValue <= long.MaxValue
                    ? (object)decimal.ToInt64(decimalValue)
                    : (object)Convert.ToDouble(decimalValue);
            }
            if (value is char charValue) return charValue.ToString();
            if (value is Guid guidValue) return guidValue.ToString();
            if (value is DateOnly dateOnlyValue) return dateOnlyValue.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            if (value is DateTime dateTimeValue) return dateTimeValue.ToString("O");
            if (value is DateTimeOffset dateTimeOffsetValue) return dateTimeOffsetValue.ToString("O");
            if (value is TimeSpan timeSpanValue) return timeSpanValue.ToString("c");
            if (value is Row rowValue) return SerializePropertyValue(rowValue.Columns, columnName);
            if (value is JsonElement jsonValue) return jsonValue.GetRawText();
            if (value is IDictionary dictionaryValue) return SerializePropertyValue(DictionaryToObject(dictionaryValue), columnName);
            if (value is IEnumerable enumerableValue && value is not byte[])
            {
                var list = new List<object?>();
                foreach (var item in enumerableValue)
                {
                    list.Add(NormalizePropertyValue(item, columnName));
                }
                return new ETL_SQL.Core.Data.ListValue(list);
            }
            if (value.GetType().IsEnum) return value.ToString();

            return SerializePropertyValue(value, columnName);
        }

        private static Dictionary<string, object?> DictionaryToObject(IDictionary dictionary)
        {
            var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry entry in dictionary)
            {
                var key = entry.Key?.ToString() ?? "";
                result[key] = NormalizePropertyValue(entry.Value, key);
            }
            return result;
        }

        private static string SerializePropertyValue(object value, string columnName)
        {
            try
            {
                return JsonSerializer.Serialize(value);
            }
            catch (Exception ex) when (ex is NotSupportedException or JsonException or ArgumentException) // ArgumentException: NaN, as in a 2D point
            {
                throw new ExecutionException($"Neo4j property '{columnName}' contains a value type that cannot be serialized for graph storage.");
            }
        }

        private static string StripUserInfo(string connectionString, out string? user, out string? password)
        {
            user = null;
            password = null;

            if (string.IsNullOrWhiteSpace(connectionString))
            {
                return connectionString;
            }

            try
            {
                var uri = new Uri(connectionString);
                if (string.IsNullOrEmpty(uri.UserInfo))
                {
                    return connectionString;
                }

                var parts = uri.UserInfo.Split(new[] { ':' }, 2);
                user = Uri.UnescapeDataString(parts[0]);
                if (parts.Length > 1)
                {
                    password = Uri.UnescapeDataString(parts[1]);
                }

                var builder = new UriBuilder(uri)
                {
                    UserName = "",
                    Password = ""
                };
                return builder.Uri.ToString();
            }
            catch
            {
                return connectionString;
            }
        }

        private static string QuoteCypherIdentifier(string identifier)
        {
            if (string.IsNullOrEmpty(identifier))
            {
                throw new ExecutionException("Neo4j label or relationship type cannot be empty.");
            }

            return "`" + identifier.Replace("`", "``") + "`";
        }

        private static bool IsMutatingCypher(string cypher)
        {
            if (string.IsNullOrWhiteSpace(cypher)) return false;

            var scrubbed = Regex.Replace(cypher, @"(?s)/\*.*?\*/|//.*?$|'(?:\\.|''|[^'])*'|""(?:\\.|""""|[^""])*""", " ", RegexOptions.Multiline);
            if (Regex.IsMatch(scrubbed, @"^\s*CALL\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                && !Regex.IsMatch(scrubbed, @"^\s*CALL\s+(db\.labels|db\.relationshipTypes|dbms\.components)\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                return true;
            }

            return Regex.IsMatch(
                scrubbed,
                @"\b(CREATE|MERGE|DELETE|DETACH|SET|REMOVE|DROP|LOAD|FOREACH)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private string? GetOption(string key)
        {
            return _options != null && _options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value.Trim()
                : null;
        }

        private List<string> GetOptionList(string key)
        {
            var value = GetOption(key);
            if (value == null) return new List<string>();

            return value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .ToList();
        }

        private int GetNonNegativeIntOption(string key, int defaultValue)
        {
            var value = GetOption(key);
            return int.TryParse(value, out var parsed) && parsed >= 0 ? parsed : defaultValue;
        }

        private bool GetBooleanOption(string key, bool defaultValue)
        {
            var value = GetOption(key);
            if (value == null) return defaultValue;
            // An unquoted TRUE/FALSE literal arrives as ON/OFF.
            if (value.Equals("TRUE", StringComparison.OrdinalIgnoreCase) || value.Equals("ON", StringComparison.OrdinalIgnoreCase)) return true;
            if (value.Equals("FALSE", StringComparison.OrdinalIgnoreCase) || value.Equals("OFF", StringComparison.OrdinalIgnoreCase)) return false;
            throw new ExecutionException($"Neo4j option {key} must be TRUE or FALSE.");
        }

        /// <summary>Reads the result to its end. The driver otherwise reports a failed query only with a later one.</summary>
        private static async Task<IResultSummary> RunToEndAsync(IAsyncQueryRunner tx, string cypher, object? parameters = null)
        {
            var cursor = parameters == null ? await tx.RunAsync(cypher) : await tx.RunAsync(cypher, parameters);
            return await cursor.ConsumeAsync();
        }

        /// <summary>
        /// Transactions that a failed replacement already rolled back (#260). Neo4j has no savepoints, so the whole
        /// transaction goes: the driver then refuses every later query and the commit.
        /// </summary>
        private static readonly ConditionalWeakTable<IAsyncTransaction, object> RolledBack = [];

        /// <summary>
        /// Runs a write once. The driver's ExecuteWriteAsync would run it again after a lost connection, although the
        /// first run may have been committed and the batches may be partly read.
        /// </summary>
        private async Task WriteInOneTransactionAsync(
            IDriver driver, string database, Func<IAsyncQueryRunner, Task> write, bool replacing, CancellationToken cancellationToken)
        {
            if (_activeTransaction is { } open)
            {
                try
                {
                    await write(open);
                }
                catch when (replacing)
                {
                    RolledBack.AddOrUpdate(open, database);
                    await UndoAsync(open);
                    throw;
                }
                return;
            }

            await using var session = driver.AsyncSession(o => o.WithDatabase(database));
            await using var own = await session.BeginTransactionAsync();
            try
            {
                await write(own);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                await UndoAsync(own);
                throw;
            }

            try
            {
                await own.CommitAsync();
            }
            catch (Exception ex) when (ex is ServiceUnavailableException or SessionExpiredException or System.IO.IOException)
            {
                // No transient kind: a retry could write the rows a second time.
                throw new ExecutionException(
                    "Neo4j connector error: the connection was lost while the write was being committed, so its outcome is unknown. "
                    + "Either all of it was saved or nothing. Check the graph before you run the statement again.");
            }
        }

        /// <summary>The first failure stays the reported one. Without a connection the server discards the work itself.</summary>
        private async Task UndoAsync(IAsyncTransaction transaction)
        {
            try
            {
                await transaction.RollbackAsync();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                _context?.Logger.Warning("Neo4j had already ended a transaction whose write failed: {Message}", ex.Message);
            }
        }

        private async Task RunWriteAsync(IDriver driver, string database, Func<IAsyncQueryRunner, Task> action)
        {
            if (_activeTransaction != null)
            {
                await action(_activeTransaction);
                return;
            }

            var session = driver.AsyncSession(o => o.WithDatabase(database));
            await using (session)
            {
                await session.ExecuteWriteAsync(action);
            }
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public async Task BeginTransactionAsync()
        {
            if (_activeTransaction != null) return;

            var driver = GetDriver();
            var database = _options?.GetValueOrDefault("DATABASE", "neo4j") ?? "neo4j";
            var session = driver.AsyncSession(o => o.WithDatabase(database));
            try
            {
                _transactionSession = session;
                _activeTransaction = await session.BeginTransactionAsync();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                await session.DisposeAsync();
                _transactionSession = null;
                _activeTransaction = null;
                throw ConnectorExceptionWrapper.Wrap("Neo4j", ex);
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
                throw ConnectorExceptionWrapper.Wrap("Neo4j", ex);
            }
            finally
            {
                await DisposeTransactionAsync();
            }
        }

        public async Task RollbackAsync()
        {
            if (_activeTransaction == null) return;

            try
            {
                if (!RolledBack.TryGetValue(_activeTransaction, out _)) await _activeTransaction.RollbackAsync();
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Neo4j", ex);
            }
            finally
            {
                await DisposeTransactionAsync();
            }
        }

        private async Task DisposeTransactionAsync()
        {
            if (_activeTransaction != null)
            {
                await _activeTransaction.DisposeAsync();
                _activeTransaction = null;
            }

            if (_transactionSession != null)
            {
                await _transactionSession.DisposeAsync();
                _transactionSession = null;
            }
        }

        public IDataSource WithTable(string tableName)
        {
            return new Neo4jDataSource(
                _context!,
                _connectionString,
                tableName,
                _options,
                _driver,
                ownsDriver: _driver == null,
                transactionSession: _transactionSession,
                activeTransaction: _activeTransaction,
                ownsTransaction: false);
        }

        public async ValueTask DisposeAsync()
        {
            if (_ownsTransaction && _activeTransaction != null)
            {
                await RollbackAsync();
            }

            if (_driver != null && _ownsDriver)
            {
                await _driver.DisposeAsync();
                _driver = null;
            }
        }

        private static bool ShouldWrapProviderException(Exception ex) =>
            ex is Neo4jException or InvalidOperationException;

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);
    }
}
