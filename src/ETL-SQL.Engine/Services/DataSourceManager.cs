using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;
using ETL_SQL.Engine.Functions;
using ETL_SQL.Engine.Storage;

namespace ETL_SQL.Engine.Services;
/// <summary>
/// Handles the resolution of table references to physical or virtual data sources.
/// Manages temporary tables, subqueries, and table-level operators (PIVOT/UNPIVOT).
/// </summary>
public class DataSourceManager(
    ILogger logger,
    Evaluator evaluator,
    ExpressionEvaluator expressionEvaluator,
    IJobHistoryStore? jobHistoryStore = null,
    IHostMetricsStore? hostMetricsStore = null,
    IBundleStore? bundleStore = null,
    ETL_SQL.Core.Execution.ISessionStateManager? sessionStateManager = null,
    Microsoft.Extensions.Configuration.IConfiguration? configuration = null,
    ILineageCatalogStore? lineageCatalogStore = null)
{
    private readonly ILogger _logger = logger;
    private readonly Evaluator _evaluator = evaluator;
    private readonly ExpressionEvaluator _expressionEvaluator = expressionEvaluator;
    private readonly IJobHistoryStore? _jobHistoryStore = jobHistoryStore;
    private readonly IHostMetricsStore? _hostMetricsStore = hostMetricsStore;
    private readonly IBundleStore? _bundleStore = bundleStore;
    private readonly ETL_SQL.Core.Execution.ISessionStateManager? _sessionStateManager = sessionStateManager;
    private readonly Microsoft.Extensions.Configuration.IConfiguration? _configuration = configuration;
    private readonly ILineageCatalogStore? _lineageCatalogStore = lineageCatalogStore;
    // The views that are being read by the current call, outermost first. A join reads two views at the same time, so one
    // list for the session took a view and a view that reads it for a recursion (#422).
    private static readonly AsyncLocal<ImmutableList<string>?> s_viewChain = new();

    /// <summary>
    /// Scans all active connections for #temp tables and prepares them for session persistence.
    /// Flushes all in-memory batches to the spill store before returning metadata.
    /// </summary>
    public async Task<IEnumerable<ETL_SQL.Core.Execution.SavedTempTable>> GetTempTablesToSave()
    {
        var result = new List<ETL_SQL.Core.Execution.SavedTempTable>();
        foreach (var kvp in _evaluator.Connections)
        {
            if (kvp.Value is InMemoryDataSource mem && kvp.Key.StartsWith("#"))
            {
                // A table that a handler made itself, such as a quarantine table, has no context yet.
                mem.ExecutionContext ??= _evaluator;
                await mem.FlushToSpillAsync();
                var chunks = mem.GetSpillChunks().ToList();
                result.Add(new ETL_SQL.Core.Execution.SavedTempTable(kvp.Key, SavedColumns(mem), chunks, SavedRules(kvp.Key, mem), mem.EstimatedRowCount, mem.LastIdentity,
                    _evaluator.SchemaManager.IndexesOf(kvp.Key, mem), mem.CarriedTypes));
            }
        }
        return result;
    }

    /// <summary><see cref="SavedRules"/> holds the expressions.</summary>
    private static List<ColumnDefinition> SavedColumns(InMemoryDataSource table) =>
        table.Schema.Values.Select(column => column with
        {
            DefaultExpression = null,
            CheckConstraint = null,
            ForeignKey = null
        }).ToList();

    private static string? SavedRules(string name, InMemoryDataSource table)
    {
        if (table.TableConstraints.Count == 0 && table.Schema.Values.All(column =>
            column is { DefaultExpression: null, CheckConstraint: null, ForeignKey: null })) return null;
        return TableRules.Write(name, table.Schema.Values, table.TableConstraints);
    }

    /// <summary>
    /// Resolves a table reference to a functional IDataSource.
    /// Handles subqueries, function calls, dual table, and temporary tables.
    /// </summary>
    /// <param name="forRead">
    /// True when a statement reads the table. A write target creates a temp table or dataset that
    /// does not exist yet; a read of one fails, where it used to get an empty table.
    /// </param>
    public async Task<IDataSource> ResolveDataSourceAsync(TableReference table, IDictionary<string, IDataSource> connections, TransactionManager transactionManager, bool forRead = false)
    {
        return await ResolveDataSourceCoreAsync(table, connections, transactionManager, forRead);
    }

    /// <summary>
    /// The column names <paramref name="table"/> returned, after its table operators, the last time
    /// it was read; null when it has not been read or named no columns. Kept for a table function or
    /// a table operator only: an outer join asks for it when that side returned no rows, because
    /// running a table function again could repeat a side effect, and a dynamic pivot's names
    /// depend on the rows it read.
    /// </summary>
    public IReadOnlyList<string>? ReturnedColumns(TableReference table) =>
        _returnedColumns.TryGetValue(table, out var columns) ? columns : null;

    // Keyed by reference: a TableReference is a record, but each one in a script is its own entry.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<TableReference, string[]> _returnedColumns = new();

    public TableSchema? ReturnedSchema(TableReference table) => _returnedSchemas.TryGetValue(table, out var schema) ? schema : null;

    public void ForgetReturnedSchema(TableReference table) => _returnedSchemas.Remove(table);

    // Kept for every table that is read, but only until the query that read it has its types.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<TableReference, TableSchema> _returnedSchemas = new();

    private static bool KeepsReturnedColumns(TableReference table) =>
        table.FunctionCall != null || table.TableOperators.Count > 0;

    private void RecordReturnedColumns(TableReference table, IEnumerable<string>? columns)
    {
        if (columns == null || !KeepsReturnedColumns(table)) return;
        var names = columns.ToArray();
        if (names.Length > 0) _returnedColumns.AddOrUpdate(table, names);
    }

    /// <summary>
    /// Passes the batches through, keeping the column names of the first one that names any. An
    /// in-memory result (a table function evaluated here) may hand back no batch when it is empty;
    /// it is asked for its names instead, which reads nothing and runs nothing.
    /// </summary>
    private async IAsyncEnumerable<DataTable> RecordingColumns(TableReference table, IAsyncEnumerable<DataTable> batches, IDataSource? source = null)
    {
        var recorded = !KeepsReturnedColumns(table);
        var hasSchema = false;
        await foreach (var batch in batches)
        {
            if (!hasSchema && batch.Schema.ColumnCount > 0)
            {
                _returnedSchemas.AddOrUpdate(table, batch.Schema.CopyColumns());
                hasSchema = true;
            }
            if (!recorded && batch.Schema.ColumnCount > 0)
            {
                RecordReturnedColumns(table, batch.Schema.ColumnNames);
                recorded = true;
            }
            yield return batch;
        }
        if (!recorded && source is InMemoryDataSource)
            RecordReturnedColumns(table, await source.GetColumnsAsync(_evaluator.CancellationToken));
    }

    private async Task<IDataSource> ResolveDataSourceCoreAsync(TableReference table, IDictionary<string, IDataSource> connections, TransactionManager transactionManager, bool forRead)
    {
        _evaluator.CancellationToken.ThrowIfCancellationRequested();

        if (table.Subquery != null)
        {
            return new StreamingSubqueryDataSource(_evaluator.ExecuteQuery(table.Subquery));
        }

        string name = table.ConnectionName ?? table.TableName;
        IDataSource? source = null;
        var sourceKey = table.GetSourceTables().FirstOrDefault() ?? name;

        if (_evaluator.ReplaySourceOverrides.TryGetValue(sourceKey, out source)
            || _evaluator.ReplaySourceOverrides.TryGetValue(name, out source))
        {
            return source;
        }

        if (_evaluator.LocalSources.TryGetValue(name, out source))
        {
            // Found in local CTE scope
        }
        else if (connections.TryGetValue(name, out source))
        {
            // Found in global connections
        }
        else if (table.ConnectionName == null && (table.TableName.StartsWith("#") || table.TableName.StartsWith("&")))
        {
            if (forRead)
                throw new ExecutionException(
                    $"Unknown source '{name}' at Line {table.Line}. Nothing has created it; check the spelling, or create it before it is read.");

            var mem = new InMemoryDataSource();
            mem.Validator = _evaluator;

            // Configure spill-to-disk protection
            mem.MaxInMemoryBatches = _evaluator.MaxInMemoryBatches;
            mem.ExecutionContext = _evaluator;

            // [STABILIZATION] Always register in global connections to ensure persistence 
            // across statement boundaries within the session.
            connections[name] = mem;
            source = mem;
        }
        else if (table.ValuesRows != null)
        {
            return await BuildValuesDataSourceAsync(table);
        }
        else if (table.FunctionCall != null)
        {
            bool isLocalEng = (table.ConnectionName != null && table.ConnectionName.Equals("eng", StringComparison.OrdinalIgnoreCase) && table.SchemaName == null)
                || (table.SchemaName != null && table.SchemaName.Equals("eng", StringComparison.OrdinalIgnoreCase) && table.ConnectionName == null);

            if (isLocalEng)
            {
                var funcName = table.TableName;
                var evalArgs = new List<string>();
                foreach (var arg in table.FunctionCall.Arguments)
                {
                    var val = ProtectionBoundary.ForDestination(await _expressionEvaluator.EvaluateInternal(arg, new Row()));
                    evalArgs.Add(val?.ToString() ?? "null");
                }

                if (funcName.Equals("job_history", StringComparison.OrdinalIgnoreCase))
                {
                    var filterJob = evalArgs.Count > 0 ? evalArgs[0] : null;
                    return new JobHistoryDataSource(_jobHistoryStore, filterJob);
                }
                if (funcName.Equals("bundle_files", StringComparison.OrdinalIgnoreCase))
                {
                    var filterBundle = evalArgs.Count > 0 ? evalArgs[0] : null;
                    int? filterVersion = null;
                    if (evalArgs.Count > 1 && int.TryParse(evalArgs[1], out var v)) filterVersion = v;
                    return new BundleFilesDataSource(_bundleStore, filterBundle, filterVersion, _evaluator);
                }
                if (funcName.Equals("bundle_dependencies", StringComparison.OrdinalIgnoreCase))
                {
                    var filterBundle = evalArgs.Count > 0 ? evalArgs[0] : null;
                    int? filterVersion = null;
                    if (evalArgs.Count > 1 && int.TryParse(evalArgs[1], out var v)) filterVersion = v;
                    return new BundleDependenciesDataSource(_bundleStore, filterBundle, filterVersion, _evaluator);
                }
            }

            bool isGlobalBuiltin = table.FunctionCall.FunctionName.Equals("LINEAGE", StringComparison.OrdinalIgnoreCase)
                || table.FunctionCall.FunctionName.ToUpperInvariant() is "JSON_TABLE" or "XMLTABLE";

            if (!isGlobalBuiltin && (table.ConnectionName != null || table.SchemaName != null))
            {
                var connName = table.ConnectionName ?? table.SchemaName;
                if (connName != null && connections.TryGetValue(connName, out var connSource))
                {
                    var schemaPart = table.ConnectionName != null && table.SchemaName != null ? $"{table.SchemaName}." : "";
                    var evalArgs = new List<string>();
                    foreach (var arg in table.FunctionCall.Arguments)
                    {
                        var val = ProtectionBoundary.ForNative(await _expressionEvaluator.EvaluateInternal(arg, new Row()));
                        evalArgs.Add(val?.ToString() ?? "null");
                    }
                    var args = string.Join(", ", evalArgs);
                    var target = $"{schemaPart}{table.TableName}({args})";
                    return connSource.WithTable(target);
                }
            }

            if (table.FunctionCall.FunctionName.Equals("LINEAGE", StringComparison.OrdinalIgnoreCase))
            {
                string? targetTbl = table.FunctionCall.Arguments.Count > 0 ? (await _expressionEvaluator.EvaluateInternal(table.FunctionCall.Arguments[0], new Row()))?.ToString() : null;
                string? targetCol = table.FunctionCall.Arguments.Count > 1 ? (await _expressionEvaluator.EvaluateInternal(table.FunctionCall.Arguments[1], new Row()))?.ToString() : null;
                return new LineageDataSource(_evaluator.LineageTracker, targetTbl, targetCol);
            }

            if (table.FunctionCall.JsonTable != null)
            {
                return await BuildJsonTableDataSourceAsync(table.FunctionCall);
            }

            var scope = new ProtectionScope();
            var result = scope.Open(await _expressionEvaluator.EvaluateInternal(table.FunctionCall, new Row()));
            if (result is DataTable dt)
            {
                if (scope.IsProtected) ProtectCells(dt, table.FunctionCall.FunctionName);
                var mem = new InMemoryDataSource { SourceAliases = dt.Schema };
                mem.Validator = _evaluator;
                mem.ExecutionContext = _evaluator;
                mem.MaxInMemoryBatches = _evaluator.MaxInMemoryBatches;

                await MutationGuard.WriteWorkTable(mem, new[] { dt }.ToAsyncEnumerable(), append: false, cancellationToken: _evaluator.CancellationToken);
                return mem;
            }
            else if (result is System.Collections.IEnumerable list && !(result is string))
            {
                var mem = new InMemoryDataSource();
                mem.Validator = _evaluator;
                mem.ExecutionContext = _evaluator;
                mem.MaxInMemoryBatches = _evaluator.MaxInMemoryBatches;

                var dtResult = new DataTable();
                dtResult.SetColumns(new[] { "value" });
                foreach (var item in list) await dtResult.AddRowAsync(new Row { ["value"] = scope.Close(item) });
                await MutationGuard.WriteWorkTable(mem, new[] { dtResult }.ToAsyncEnumerable(), append: false, cancellationToken: _evaluator.CancellationToken);
                return mem;
            }
            throw new ExecutionException($"Function {table.FunctionCall.FunctionName} did not return a table.");
        }
        else if (table.ConnectionName == null && _evaluator.TryGetView(name, out var view))
        {
            return new StreamingSubqueryDataSource(EvaluateViewBatches(name, view!.Query));
        }
        else if (IsEngineVirtualTable(table, "tags"))
        {
            return new LineageTagsDataSource(_evaluator.LineageTracker, "eng.tags");
        }
        else if (IsEngineVirtualTable(table, "columns"))
        {
            return new ColumnsDataSource(connections, _evaluator.LineageTracker);
        }
        else if (IsEngineVirtualTable(table, "connections"))
        {
            return new ConnectionsDataSource(_evaluator);
        }
        else if (IsEngineVirtualTable(table, "tables"))
        {
            return new TablesDataSource(_evaluator);
        }
        else if (IsEngineVirtualTable(table, "views"))
        {
            return new ViewsDataSource(_evaluator);
        }
        else if (IsEngineVirtualTable(table, "sessions"))
        {
            if (_sessionStateManager == null) throw new ExecutionException("Session state manager is not available.");
            return new SessionsDataSource(_sessionStateManager);
        }
        else if (IsEngineVirtualTable(table, "locks"))
        {
            return new LocksDataSource(_configuration);
        }
        else if (IsEngineVirtualTable(table, "variables"))
        {
            return new VariablesDataSource(_evaluator);
        }
        else if (IsEngineVirtualTable(table, "version"))
        {
            return new VersionDataSource();
        }
        else if (IsEngineVirtualTable(table, "safe_zones"))
        {
            return new SafeZonesDataSource(_evaluator.SecurityService);
        }
        else if (IsEngineVirtualTable(table, "profile"))
        {
            return new ProfileDataSource(_evaluator);
        }
        else if (IsEngineVirtualTable(table, "connection_config"))
        {
            return new ConnectionConfigDataSource(_evaluator);
        }
        else if (IsEngineVirtualTable(table, "datasets"))
        {
            return new DatasetsDataSource(_evaluator);
        }
        else if (IsEngineVirtualTable(table, "jobs"))
        {
            return new JobsDataSource(_jobHistoryStore);
        }
        else if (IsEngineVirtualTable(table, "job_history"))
        {
            return new JobHistoryDataSource(_jobHistoryStore);
        }
        else if (IsEngineVirtualTable(table, "data_quality_status"))
        {
            return new DataQualityStatusDataSource(_evaluator, _jobHistoryStore);
        }
        else if (IsEngineVirtualTable(table, "data_quality_failures"))
        {
            return new DataQualityFailuresDataSource(_evaluator, _jobHistoryStore);
        }
        else if (IsEngineVirtualTable(table, "job_statement_metrics"))
        {
            return new JobStatementMetricsDataSource(_evaluator, _jobHistoryStore);
        }
        else if (IsEngineVirtualTable(table, "job_state"))
        {
            JobStateAccess.Require(_evaluator);
            return new JobStateDataSource(_jobHistoryStore);
        }
        else if (IsEngineVirtualTable(table, "host_metrics"))
        {
            return new HostMetricsDataSource(_hostMetricsStore);
        }
        else if (IsEngineVirtualTable(table, "bundles"))
        {
            return new BundlesDataSource(_bundleStore, _evaluator);
        }
        else if (IsEngineVirtualTable(table, "bundle_files"))
        {
            return new BundleFilesDataSource(_bundleStore, context: _evaluator);
        }
        else if (IsEngineVirtualTable(table, "bundle_dependencies"))
        {
            return new BundleDependenciesDataSource(_bundleStore, context: _evaluator);
        }
        else if (IsEngineVirtualTable(table, "lineage"))
        {
            return new LineageDataSource(_evaluator.LineageTracker);
        }
        else if (IsEngineVirtualTable(table, "data_quality_rules"))
        {
            return new DataQualityRulesDataSource(_evaluator);
        }
        else if (IsEngineVirtualTable(table, "stewardship_score"))
        {
            return new StewardshipScoreDataSource(_evaluator, _lineageCatalogStore, _configuration);
        }
        else if (IsEngineVirtualTable(table, "stewardship_gaps"))
        {
            return new StewardshipGapsDataSource(_evaluator, _lineageCatalogStore, _configuration);
        }
        else if (IsEngineVirtualTable(table, "lineage_history"))
        {
            return new LineageHistoryDataSource(_lineageCatalogStore, _configuration);
        }
        else if (IsEngineVirtualTable(table, "missing_tags"))
        {
            return new MissingTagsDataSource(_lineageCatalogStore, _configuration);
        }
        else if (IsEngineVirtualTable(table, "protected_data"))
        {
            return new ProtectedDataDataSource(_lineageCatalogStore, _configuration);
        }
        else if (IsEngineVirtualTable(table, "protected_data_suggestions"))
        {
            return new ProtectedDataSuggestionsDataSource(_lineageCatalogStore, _configuration);
        }
        else if (IsEngineVirtualTable(table, "capabilities"))
        {
            return new CapabilitiesDataSource();
        }
        else if (IsEngineVirtualTable(table, "tenant_context"))
        {
            return new TenantContextDataSource(_evaluator);
        }
        else if (IsEngineVirtualTable(table, "effective_permissions") || IsEngineVirtualTable(table, "permissions"))
        {
            return new EffectivePermissionsDataSource(_evaluator);
        }
        else if (name.Equals("LINEAGE", StringComparison.OrdinalIgnoreCase))
        {
            return new LineageDataSource(_evaluator.LineageTracker);
        }
        else if (name.Equals("LINEAGE_TAGS", StringComparison.OrdinalIgnoreCase))
        {
            return new LineageTagsDataSource(_evaluator.LineageTracker);
        }
        else if (name.Equals("DUAL", StringComparison.OrdinalIgnoreCase))

        {
            if (!connections.ContainsKey("DUAL"))
            {
                var dual = new InMemoryDataSource();
                dual.Validator = _evaluator;
                dual.ExecutionContext = _evaluator;
                dual.MaxInMemoryBatches = _evaluator.MaxInMemoryBatches;

                var dualTable = new DataTable();
                dualTable.SetColumns(new[] { "dummy" });
                await dualTable.AddRowAsync(new Row { ["dummy"] = "X" });
                await MutationGuard.WriteWorkTable(dual, new[] { dualTable }.ToAsyncEnumerable(), append: false, cancellationToken: _evaluator.CancellationToken);
                connections["DUAL"] = dual;
            }
            source = connections["DUAL"];
        }
        else if (name.StartsWith("@"))
        {
            var val = _evaluator.GetVariable(name);
            if (val is System.Collections.IEnumerable list && !(val is string))
            {
                var mem = new InMemoryDataSource();
                mem.Validator = _evaluator;
                mem.ExecutionContext = _evaluator;
                mem.MaxInMemoryBatches = _evaluator.MaxInMemoryBatches;

                var dt = new DataTable();
                dt.SetColumns(new[] { "value" });
                foreach (var item in list) await dt.AddRowAsync(new Row { ["value"] = item });
                await MutationGuard.WriteWorkTable(mem, new[] { dt }.ToAsyncEnumerable(), append: false, cancellationToken: _evaluator.CancellationToken);
                return mem;
            }

            // If it's used as a target in SELECT INTO, or if it's not a collection,
            // return a VariableDataSource so it can be written to and updated in the session.
            return new VariableDataSource(name, _evaluator);
        }


        if (source == null)
        {
            throw new ExecutionException($"Unknown source: {name} at Line {table.Line}");
        }

        _evaluator.CancellationToken.ThrowIfCancellationRequested();

        // GitHub #188, amendment 11 §4: the SQLite connector reads and writes one table name; a schema or
        // database part would otherwise be folded into it and name a different object.
        if (table.ConnectionName != null && SqliteExecutionProfile.Applies(source))
            SqliteExecutionProfile.EnsurePlainTableName(table, _evaluator);

        if (transactionManager.TranCount > 0) await transactionManager.EnlistDataSource(source, _evaluator.CancellationToken);

        if (table.ConnectionName != null)
        {
            var targetTableName = table.SchemaName != null ? $"{table.SchemaName}.{table.TableName}" : table.TableName;
            if (source is ICatalogFunctionSource catalog && table.FunctionCall is { } call
                && string.Equals(table.SchemaName, "eng", StringComparison.OrdinalIgnoreCase))
            {
                var arguments = new List<string>();
                foreach (var arg in call.Arguments)
                {
                    var value = ProtectionBoundary.ForNative(await _expressionEvaluator.EvaluateInternal(arg, new Row()));
                    arguments.Add(value?.ToString() ?? "null");
                }
                return catalog.WithCatalogFunction(targetTableName, arguments);
            }
            return source.WithTable(targetTableName);
        }
        return source;
    }

    private static bool IsEngineVirtualTable(TableReference table, string tableName) =>
        table.ConnectionName != null
        && table.ConnectionName.Equals("eng", StringComparison.OrdinalIgnoreCase)
        && table.TableName.Equals(tableName, StringComparison.OrdinalIgnoreCase);

    private async IAsyncEnumerable<DataTable> EvaluateViewBatches(string viewName, Statement query)
    {
        var outer = s_viewChain.Value ?? [];
        var chain = outer.Add(viewName);
        if (outer.Contains(viewName, StringComparer.OrdinalIgnoreCase))
            throw new ExecutionException($"Recursive view reference detected: {string.Join(" -> ", chain)}");

        // Set again before each read: the value goes to what this read calls, and never back to the caller.
        s_viewChain.Value = chain;
        await using var batches = _evaluator.ExecuteQuery(query).GetAsyncEnumerator(_evaluator.CancellationToken);
        while (true)
        {
            s_viewChain.Value = chain;
            if (!await batches.MoveNextAsync()) break;
            yield return batches.Current;
        }
    }

    private async Task<IDataSource> BuildValuesDataSourceAsync(TableReference table)
    {
        _evaluator.CancellationToken.ThrowIfCancellationRequested();

        var rows = table.ValuesRows ?? new List<List<Expression>>();
        if (rows.Count == 0)
        {
            throw new ExecutionException("VALUES table constructor requires at least one row.");
        }

        int columnCount = rows[0].Count;
        if (columnCount == 0)
        {
            throw new ExecutionException("VALUES table constructor rows must contain at least one expression.");
        }

        foreach (var row in rows)
        {
            if (row.Count != columnCount)
            {
                throw new ExecutionException("All VALUES table constructor rows must have the same number of expressions.");
            }
        }

        var columnNames = table.ColumnAliases != null && table.ColumnAliases.Count > 0
            ? table.ColumnAliases
            : Enumerable.Range(1, columnCount).Select(i => ETL_SQL.Data.GeneratedColumns.Name(i)).ToList();

        if (columnNames.Count != columnCount)
        {
            throw new ExecutionException("VALUES table constructor column alias count must match the row value count.");
        }

        var result = new DataTable();
        if (table.ColumnAliases is { Count: > 0 }) result.SetColumns(columnNames);
        else result.Schema = GeneratedColumns.Headerless(columnNames, "column");

        foreach (var valueRow in rows)
        {
            var dataRow = new Row(result.Schema);
            for (int i = 0; i < valueRow.Count; i++)
            {
                _evaluator.CancellationToken.ThrowIfCancellationRequested();
                dataRow[columnNames[i]] = await _expressionEvaluator.EvaluateInternal(valueRow[i], new Row());
            }
            await result.AddRowAsync(dataRow);
        }

        var mem = new InMemoryDataSource { SourceAliases = result.Schema };
        mem.Validator = _evaluator;
        mem.ExecutionContext = _evaluator;
        mem.MaxInMemoryBatches = _evaluator.MaxInMemoryBatches;
        await MutationGuard.WriteWorkTable(mem, new[] { result }.ToAsyncEnumerable(), append: false, cancellationToken: _evaluator.CancellationToken);
        return mem;
    }

    // The column names of functions that don't take names from their input.
    private static readonly HashSet<string> FixedColumnNames = new(StringComparer.OrdinalIgnoreCase) { "value", "key", "type" };

    /// <summary>
    /// Protects every cell of a table a function made from a protected argument. Column names can't be masked,
    /// so a table that may have taken them from the argument is refused.
    /// </summary>
    private static void ProtectCells(DataTable table, string functionName)
    {
        if (!table.ColumnNames.All(FixedColumnNames.Contains))
            throw new ProtectedValueException(ProtectedValueException.ExpressionFailed,
                $"{functionName} would name columns after a protected value. Use JSON_TABLE with a COLUMNS list instead.");
        ProtectCells(table);
    }

    private static void ProtectCells(DataTable table)
    {
        foreach (var row in table.Rows)
            for (var i = 0; i < table.Schema.ColumnCount; i++) row[i] = ProtectedValue.Protect(row[i]);
    }

    private async Task<IDataSource> BuildJsonTableDataSourceAsync(FunctionCallExpression functionCall)
    {
        _evaluator.CancellationToken.ThrowIfCancellationRequested();

        // Every cell comes from the document, so one protected argument protects the whole table.
        var scope = new ProtectionScope();
        string? json = functionCall.Arguments.Count > 0
            ? scope.Open(await _expressionEvaluator.EvaluateInternal(functionCall.Arguments[0], new Row()))?.ToString()
            : null;
        string? rowPath = functionCall.Arguments.Count > 1
            ? scope.Open(await _expressionEvaluator.EvaluateInternal(functionCall.Arguments[1], new Row()))?.ToString()
            : "$";

        var columns = new List<JsonFunctions.JsonTableColumn>();
        foreach (var column in functionCall.JsonTable?.Columns ?? new List<JsonTableColumnSpec>())
        {
            string? path = column.Path != null
                ? scope.Open(await _expressionEvaluator.EvaluateInternal(column.Path, new Row()))?.ToString()
                : null;
            object? defaultOnEmpty = column.DefaultOnEmpty != null
                ? scope.Open(await _expressionEvaluator.EvaluateInternal(column.DefaultOnEmpty, new Row()))
                : null;
            object? defaultOnError = column.DefaultOnError != null
                ? scope.Open(await _expressionEvaluator.EvaluateInternal(column.DefaultOnError, new Row()))
                : null;

            columns.Add(new JsonFunctions.JsonTableColumn(
                column.Name,
                column.TypeName,
                path,
                column.ForOrdinality,
                column.Exists,
                defaultOnEmpty,
                defaultOnError));
        }

        DataTable dt;
        try
        {
            dt = functionCall.FunctionName.Equals("XMLTABLE", StringComparison.OrdinalIgnoreCase)
                ? await XmlFunctions.BuildXmlTableWithColumns(json, rowPath, columns)
                : await JsonFunctions.BuildJsonTableWithColumns(json, rowPath, columns);
        }
        catch (Exception ex) when (scope.MustReplace(ex)) { throw ProtectedValueException.Failed(ex); }
        if (scope.IsProtected) ProtectCells(dt);
        var mem = new InMemoryDataSource();
        mem.Validator = _evaluator;
        mem.ExecutionContext = _evaluator;
        mem.MaxInMemoryBatches = _evaluator.MaxInMemoryBatches;
        await MutationGuard.WriteWorkTable(mem, new[] { dt }.ToAsyncEnumerable(), append: false, cancellationToken: _evaluator.CancellationToken);
        return mem;
    }

    /// <summary>Restores a temporary table, with its rules, from its persisted spill chunks.</summary>
    public async Task<InMemoryDataSource> RestoreTempTableAsync(TempTableInfo info)
    {
        _evaluator.CancellationToken.ThrowIfCancellationRequested();

        var ds = new InMemoryDataSource { Validator = _evaluator, ExecutionContext = _evaluator };
        // COMPAT_BREAK: 0.24.0 — only NOT NULL and the types came back (#384).
        List<TableConstraint> constraints = [];
        if (info.Rules != null)
        {
            if (TableRules.Read(info.Rules) is not { } create || create.Columns.Count != info.Columns.Count)
                throw new ExecutionException($"The rules of the saved table {info.Name} can't be read, so the session was not opened.");
            for (var i = 0; i < info.Columns.Count; i++)
            {
                info.Columns[i].DefaultExpression = create.Columns[i].DefaultExpression;
                info.Columns[i].CheckConstraint = create.Columns[i].CheckConstraint;
                info.Columns[i].ForeignKey = create.Columns[i].ForeignKey;
            }
            constraints = create.TableConstraints;
        }
        ds.SetSchema(info.Columns, constraints);
        ds.LastIdentity = info.LastIdentity;

        if (info.SpillChunkNames.Count > 0)
        {
            ds.RestoreCarriedTypes(info.CarriedTypes);
            await ds.RehydrateAsync(info.SpillChunkNames, info.RowCount, ((IExecutionContext)_evaluator).EffectiveBatchSize, _evaluator.CancellationToken);
            _logger.Debug("[SESSION] Rehydrated temp table {TableName} from {ChunkCount} spill chunks.", info.Name, info.SpillChunkNames.Count);
        }
        return ds;
    }

    /// <summary>
    /// Reads batches from a data source and applies high-level operators like PIVOT or UNPIVOT.
    /// </summary>
    public async IAsyncEnumerable<DataTable> ResolveAndApplyOperators(TableReference table, IDictionary<string, IDataSource> connections, TransactionManager transactionManager, int batchSize)
    {
        // A name kept from an earlier read (a loop) must not stand in for this one.
        _returnedColumns.Remove(table);
        _returnedSchemas.Remove(table);
        var source = await ResolveDataSourceAsync(table, connections, transactionManager, forRead: true);
        var batches = source.ReadBatches(batchSize, _evaluator.CancellationToken);

        if (table.TableOperators.Count == 0)
        {
            await foreach (var b in RecordingColumns(table, batches, source)) yield return b;
            yield break;
        }

        if (table.TableOperators.Count == 1 && table.TableOperators[0] is UnpivotClause streamingUnpivot)
        {
            string streamingTableName = table.Alias ?? table.TableName;
            var streamingPivotEngine = new Engines.PivotEngine(_evaluator, _logger);
            await foreach (var b in RecordingColumns(table, BatchRows(
                streamingPivotEngine.ApplyUnpivotStream(PrefixRows(batches, streamingTableName), streamingUnpivot),
                batchSize)))
                yield return b;
            yield break;
        }

        if (table.TableOperators.Count == 1 && table.TableOperators[0] is PivotClause streamingPivot)
        {
            string streamingTableName = table.Alias ?? table.TableName;
            var streamingPivotEngine = new Engines.PivotEngine(_evaluator, _logger);
            await foreach (var b in RecordingColumns(table, BatchRows(
                streamingPivotEngine.ApplyPivotStream(PrefixRows(batches, streamingTableName), streamingPivot),
                batchSize)))
                yield return b;
            yield break;
        }

        // Chained table operators retain the compatibility path because each stage may change the next stage's schema.
        var allRows = new List<Row>();
        string tableName = table.Alias ?? table.TableName;
        var containsMatchRecognize = table.TableOperators.Any(op => op is MatchRecognizeClause);
        var warnedMatchRecognizeBuffering = false;
        // The source's names, kept for a result with no rows: bare and qualified, as rows carry them.
        List<string>? names = null;
        await foreach (var batch in batches)
        {
            if (names == null && batch.Schema.ColumnCount > 0)
                names = Engines.OuterJoinShape.Qualified(batch.Schema.ColumnNames, tableName);
            foreach (var row in batch.Rows)
            {
                var r = row.Clone();
                // Prefix columns if not already prefixed
                foreach (var kv in row.Columns.ToList())
                {
                    if (!kv.Key.Contains(".")) r[$"{tableName}.{kv.Key}"] = kv.Value;
                }
                allRows.Add(r);
                if (containsMatchRecognize
                    && !warnedMatchRecognizeBuffering
                    && allRows.Count > _evaluator.JoinSpillThreshold)
                {
                    warnedMatchRecognizeBuffering = true;
                    _logger.Warning($"MATCH_RECOGNIZE input exceeded {_evaluator.JoinSpillThreshold:N0} rows and requires in-memory partition matching. Pre-filter the source or increase available memory.");
                }
            }
        }

        var pivotEngine = new Engines.PivotEngine(_evaluator, _logger);
        var matchRecognizeEngine = new Engines.MatchRecognizeEngine(_evaluator);
        foreach (var op in table.TableOperators)
        {
            var inputEmpty = allRows.Count == 0;
            if (op is PivotClause pivot) allRows = await pivotEngine.ApplyPivot(allRows, pivot);
            else if (op is DuckPivotClause duckPivot) allRows = await pivotEngine.ApplyDuckPivot(allRows, duckPivot);
            else if (op is UnpivotClause unpivot) allRows = await pivotEngine.ApplyUnpivot(allRows, unpivot);
            else if (op is MatchRecognizeClause matchRecognize) allRows = await matchRecognizeEngine.Apply(allRows, matchRecognize);

            // Each stage's names, from its first row or, with none, from what the operator declares.
            names = allRows.Count > 0
                ? allRows[0].Columns.Keys.ToList()
                : names == null ? null : await Engines.PivotEngine.DeclaredColumnsAsync(names, op, _evaluator, inputEmpty);
        }

        var resultTable = new DataTable();
        if (allRows.Count > 0) resultTable.SetColumns(allRows[0].Columns.Keys);
        else if (names != null) resultTable.SetColumns(names.Distinct(StringComparer.OrdinalIgnoreCase));
        RecordReturnedColumns(table, resultTable.Schema.ColumnCount > 0 ? resultTable.Schema.ColumnNames : null);
        foreach (var r in allRows) await resultTable.AddRowAsync(r);

        yield return resultTable;
    }

    private static async IAsyncEnumerable<Row> PrefixRows(IAsyncEnumerable<DataTable> batches, string tableName)
    {
        await foreach (var batch in batches)
        {
            foreach (var row in batch.Rows)
            {
                var r = row.Clone();
                foreach (var kv in row.Columns.ToList())
                {
                    if (!kv.Key.Contains("."))
                        r[$"{tableName}.{kv.Key}"] = kv.Value;
                }
                yield return r;
            }
        }
    }

    private static async IAsyncEnumerable<DataTable> BatchRows(IAsyncEnumerable<Row> rows, int batchSize)
    {
        DataTable? batch = null;
        bool yielded = false;
        await foreach (var row in rows)
        {
            if (batch == null)
            {
                batch = new DataTable();
                batch.SetColumns(row.Columns.Keys);
            }

            await batch.AddRowAsync(row);
            if (batch.Rows.Count >= batchSize)
            {
                yield return batch;
                yielded = true;
                batch = null;
            }
        }

        if (batch != null)
        {
            yield return batch;
            yielded = true;
        }
        else if (!yielded)
        {
            yield return new DataTable();
        }
    }
}
