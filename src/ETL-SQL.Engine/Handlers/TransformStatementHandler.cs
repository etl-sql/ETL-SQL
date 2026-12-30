using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Services;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;

/// <summary>
/// Handles TRANSFORM statement and its supported algorithms (e.g. FILL_DATES, INTERPOLATE, DEDUPLICATE, PIVOT, TOP_N_OTHERS, PERIOD_COMPARISON, SHARE_OF_TOTAL, NORMALIZE, ROLLING_AGGREGATE).
/// </summary>
public class TransformStatementHandler(ILogger logger) : IStatementHandler
{
    private static readonly HashSet<string> SupportedAggregates = new(StringComparer.OrdinalIgnoreCase)
    {
        "SUM", "AVG", "COUNT", "MIN", "MAX"
    };

    private readonly ILogger _logger = logger;

    public Type SupportedStatementType => typeof(TransformStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (TransformStatement)statement;

        // GitHub #188, amendment 11A: the output sink empties a database destination before the result
        // exists, so the SQLite cases are refused here, before anything is read or written.
        await ETL_SQL.Engine.Services.SqliteExecutionProfile.EnsureTransformAllowedAsync(stmt, context);

        switch (stmt.Algorithm.ToUpperInvariant())
        {
            case "FILL_DATES":
                await ExecuteFillDates(stmt, context);
                break;
            case "INTERPOLATE":
                await ExecuteInterpolate(stmt, context);
                break;
            case "DEDUPLICATE":
                await ExecuteDeduplicate(stmt, context);
                break;
            case "PIVOT":
                await ExecutePivot(stmt, context);
                break;
            case "UNPIVOT":
            case "MELT":
                await ExecuteUnpivot(stmt, context);
                break;
            case "CLEAN":
                await ExecuteClean(stmt, context);
                break;
            case "BIN":
            case "BUCKETIZE":
                await ExecuteBin(stmt, context);
                break;
            case "OUTLIERS":
                await ExecuteOutliers(stmt, context);
                break;
            case "IMPUTE":
                await ExecuteImpute(stmt, context);
                break;
            case "SPLIT":
            case "EXPLODE":
                await ExecuteSplit(stmt, context);
                break;
            case "MASK_PII":
                await ExecuteMaskPii(stmt, context);
                break;
            case "SCD2":
                await ExecuteScd2(stmt, context);
                break;
            case "TOP_N_OTHERS":
                await ExecuteTopNOthers(stmt, context);
                break;
            case "PERIOD_COMPARISON":
                await ExecutePeriodComparison(stmt, context);
                break;
            case "SHARE_OF_TOTAL":
                await ExecuteShareOfTotal(stmt, context);
                break;
            case "NORMALIZE":
                await ExecuteNormalize(stmt, context);
                break;
            case "ROLLING_AGGREGATE":
                await ExecuteRollingAggregate(stmt, context);
                break;
            default:
                throw new ExecutionException($"Unsupported table transformation algorithm: {stmt.Algorithm}");
        }
    }

    private sealed record StagedTransformSource(
        List<Row> Rows,
        List<string> Columns,
        Dictionary<string, ColumnDefinition> SourceSchema,
        string SourceName,
        RewriteBaseline? Baseline,
        IMemoryGrantLease Lease) : IDisposable
    {
        public void Dispose() => Lease.Dispose();
    }

    private static async Task<StagedTransformSource> StageSourceRows(
        TransformStatement stmt,
        IExecutionContext context,
        string algorithmName)
    {
        var sourceTable = stmt.SourceTable ?? stmt.TargetTable;
        var source = await context.ResolveReadSourceAsync(sourceTable)
            ?? throw new ExecutionException($"Could not resolve source dataset: {sourceTable.TableName}");

        var sourceSchema = await ResolveSourceSchemaAsync(source, sourceTable, context);
        var rows = new List<Row>();
        var columns = (await source.GetColumnsAsync(context.CancellationToken)).ToList();
        long retainedBytes = 0;
        long operatorBudget = context.OperatorMemoryGrantMB > 0
            ? (long)context.OperatorMemoryGrantMB * 1024L * 1024L
            : 0L;

        var batches = source.ReadBatches(context.EffectiveBatchSize, context.CancellationToken);
        var baseline = IsSameTable(sourceTable, stmt.TargetTable) ? RememberRows(source, ref batches, context) : null;

        var lease = context.MemoryArbiter.AcquireLease();
        try
        {
            await foreach (var batch in batches)
            {
                foreach (var row in batch.Rows)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    var clone = row.Clone();
                    retainedBytes = checked(retainedBytes + clone.EstimateHeapBytes());
                    if ((operatorBudget > 0 && retainedBytes > operatorBudget) || lease.RegisterAndCheckSpill(retainedBytes))
                    {
                        throw new ExecutionException(
                            $"{algorithmName} exceeded its bounded memory grant while staging the source series. " +
                            "Increase Engine:OperatorMemoryGrantMB or reduce the data scope.");
                    }
                    rows.Add(clone);
                }
            }

            if (columns.Count == 0)
            {
                throw new ExecutionException($"Source dataset {sourceTable.TableName} has no columns.");
            }

            foreach (var col in columns)
            {
                sourceSchema.TryAdd(col, new ColumnDefinition(col, "UNKNOWN", false));
            }

            return new StagedTransformSource(rows, columns, sourceSchema, sourceTable.TableName, baseline, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>
    /// COMPAT_BREAK: 0.24.0 — a result column with the name of a source column replaced its values, also with the default
    /// names, and cut the result to the type of that column (#580).
    /// </summary>
    private static void RefuseToOverwriteSourceColumns(TransformStatement stmt, List<string> sourceColumns)
    {
        string[] options = stmt.Algorithm.ToUpperInvariant() switch
        {
            "BIN" or "BUCKETIZE" => ["BIN_START_COL", "BIN_END_COL", "BIN_LABEL_COL"],
            "OUTLIERS" => ["FLAG_COL"],
            "NORMALIZE" => ["NORM_COL"],
            "ROLLING_AGGREGATE" => ["ROLLING_COL"],
            "SHARE_OF_TOTAL" => ["SHARE_COL"],
            "PERIOD_COMPARISON" => ["DIFF_COL", "PCT_COL"],
            // The others check their own names, or replace a column because that is their purpose.
            _ => []
        };
        if (options.Length == 0) return;

        var added = TransformSchemaProjection.GetComputedColumns(stmt).Where(c => !c.ReplacesExisting).ToList();
        var taken = added.FindIndex(c => sourceColumns.Contains(c.TargetColumn, StringComparer.OrdinalIgnoreCase));
        if (taken >= 0)
            throw new ExecutionException(
                $"{stmt.Algorithm.ToUpperInvariant()} would overwrite the source column '{added[taken].TargetColumn}'. Nothing was changed. " +
                $"Give the result another name with {options[Math.Min(taken, options.Length - 1)]}.", null, stmt.Line, stmt.Column);
    }

    private static bool IsSameTable(TableReference left, TableReference right) =>
        string.Equals(left.FullyQualifiedName, right.FullyQualifiedName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Remembers the rows read from a table that this statement writes back. The write then fails when another session
    /// changed them meanwhile, as for MERGE, instead of undoing that change (#587).
    /// </summary>
    private static RewriteBaseline? RememberRows(IDataSource table, ref IAsyncEnumerable<DataTable> batches, IExecutionContext context)
    {
        if (!DestinationReplacement.ChecksRewrites(table)) return null;
        var baseline = new RewriteBaseline();
        batches = baseline.Observe(batches, context.CancellationToken);
        return baseline;
    }

    private static async Task<Dictionary<string, ColumnDefinition>> ResolveSourceSchemaAsync(
        IDataSource source,
        TableReference sourceTable,
        IExecutionContext context)
    {
        var schema = new Dictionary<string, ColumnDefinition>(StringComparer.OrdinalIgnoreCase);

        if (source is InMemoryDataSource inMemory)
        {
            foreach (var kv in inMemory.Schema)
            {
                schema[kv.Key] = kv.Value;
            }
        }
        else if (source is AppendOnlyColumnDataSource colStore)
        {
            foreach (var kv in colStore.LogicalSchema)
            {
                schema[kv.Key] = kv.Value;
            }
        }
        else if (source.GetCatalogProvider() is { } catalog)
        {
            var catCols = await catalog.GetColumnMetadataAsync(sourceTable.SchemaName ?? string.Empty, sourceTable.TableName, context.CancellationToken);
            foreach (var col in catCols)
            {
                schema[col.ColumnName] = new ColumnDefinition(col.ColumnName, col.DataType, false) { IsNullable = col.IsNullable };
            }
        }

        return schema;
    }

    private static List<ColumnDefinition> BuildTargetSchemaDefinitions(
        TransformStatement stmt,
        IReadOnlyList<string> columns,
        IReadOnlyDictionary<string, ColumnDefinition> sourceSchema,
        bool forceNullablePassThrough = false)
    {
        var sourceMeta = columns
            .Select(col => new ColumnMetadata(
                col,
                sourceSchema.TryGetValue(col, out var def) ? def.DataType : "UNKNOWN"))
            .ToList();

        var projected = TransformSchemaProjection.ProjectColumns(stmt, sourceMeta);
        var result = new List<ColumnDefinition>(projected.Count);
        foreach (var col in projected)
        {
            if (sourceSchema.TryGetValue(col.Name, out var srcDef) &&
                string.Equals(srcDef.DataType, col.DataType, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(CloneColumnDefinition(srcDef, forceNullablePassThrough ? true : srcDef.IsNullable));
            }
            else
            {
                result.Add(new ColumnDefinition(col.Name, col.DataType, false) { IsNullable = true });
            }
        }

        return result;
    }

    private static List<ColumnDefinition> CopySourceSchemaDefinitions(
        IReadOnlyList<string> columns,
        IReadOnlyDictionary<string, ColumnDefinition> sourceSchema,
        bool forceNullable = false)
    {
        var result = new List<ColumnDefinition>(columns.Count);
        foreach (var col in columns)
        {
            if (sourceSchema.TryGetValue(col, out var srcDef))
            {
                result.Add(CloneColumnDefinition(srcDef, forceNullable ? true : srcDef.IsNullable));
            }
            else
            {
                result.Add(new ColumnDefinition(col, "UNKNOWN", false) { IsNullable = true });
            }
        }
        return result;
    }

    private static ColumnDefinition CloneColumnDefinition(ColumnDefinition src, bool isNullable)
    {
        return new ColumnDefinition(src.ColumnName, src.DataType, false, src.DefaultExpression, src.Metadata)
        {
            IsNullable = isNullable
        };
    }

    private async Task ExecuteFillDates(TransformStatement stmt, IExecutionContext context)
    {
        ValidateAllowedOptions(stmt, "FILL_DATES", "DATE_COL", "GAPS_FILL", "BY_GROUP", "INTERVAL", "START_DATE", "END_DATE");
        var dateColumn = GetStringOption(stmt.Options, "DATE_COL", "FILL_DATES");
        var interval = stmt.Options.ContainsKey("INTERVAL")
            ? GetStringOption(stmt.Options, "INTERVAL", "FILL_DATES").ToUpperInvariant()
            : "DAY";
        ValidateFillInterval(interval);

        var gapFillValueExpr = stmt.Options.TryGetValue("GAPS_FILL", out var grp)
            ? grp
            : new LiteralExpression(0m, TokenType.NUMERIC);
        bool isForwardFill = gapFillValueExpr is IdentifierExpression gapId &&
                             string.Equals(gapId.Name, "FORWARD", StringComparison.OrdinalIgnoreCase);
        object? gapFillValue = null;
        if (!isForwardFill)
        {
            gapFillValue = await context.EvaluationContext.EvaluateOperand(gapFillValueExpr, Row.Empty);
            if (gapFillValue is string gapStr && string.Equals(gapStr, "FORWARD", StringComparison.OrdinalIgnoreCase))
            {
                isForwardFill = true;
            }
        }

        DateTime? explicitStart = await EvaluateOptionalBucketDateAsync(stmt.Options, "START_DATE", interval, context);
        DateTime? explicitEnd = await EvaluateOptionalBucketDateAsync(stmt.Options, "END_DATE", interval, context);
        if (explicitStart.HasValue && explicitEnd.HasValue && explicitStart.Value > explicitEnd.Value)
        {
            throw new ExecutionException("FILL_DATES START_DATE cannot be after END_DATE.");
        }

        var groupColumns = GetOptionalColumnList(stmt.Options, "BY_GROUP");

        using var staged = await StageSourceRows(stmt, context, "FILL_DATES");
        var (rows, columns, sourceSchema, sourceName) = (staged.Rows, staged.Columns, staged.SourceSchema, staged.SourceName);
        ValidateColumnsExist(sourceName, columns, "FILL_DATES",
            ("DATE_COL", [dateColumn]),
            ("BY_GROUP", groupColumns));

        bool nullableOutputs = isForwardFill || GetValue(gapFillValue) == null;
        var targetSchemaDefs = BuildTargetSchemaDefinitions(stmt, columns, sourceSchema, forceNullablePassThrough: nullableOutputs);
        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, "FILL_DATES", targetSchemaDefs, staged.Baseline, _logger);

        bool isHourly = string.Equals(interval, "HOUR", StringComparison.OrdinalIgnoreCase);

        foreach (var group in rows.GroupBy(row => BuildGroupKey(row, groupColumns, context.CaseSensitiveComparison)).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var timedRows = new List<(DateTime RawDate, DateTime Bucket, Row Row)>();
            var byBucket = new Dictionary<DateTime, List<Row>>();
            Row? template = null;

            foreach (var row in group)
            {
                if (!TryGetDateTime(row[dateColumn], out var dt))
                {
                    throw new ExecutionException($"FILL_DATES could not convert a value in column '{dateColumn}' to a date.");
                }
                template ??= row;
                var bucket = NormalizeIntervalBucket(dt, interval);
                timedRows.Add((dt, bucket, row));
                if (!byBucket.TryGetValue(bucket, out var bucketRows))
                {
                    bucketRows = new List<Row>();
                    byBucket[bucket] = bucketRows;
                }
                bucketRows.Add(row);
            }

            if (byBucket.Count == 0 || template == null) continue;
            var minDate = explicitStart ?? byBucket.Keys.Min();
            var maxDate = explicitEnd ?? byBucket.Keys.Max();

            // COMPAT_BREAK: 0.25
            DateTime PeriodStart(DateTime date) => interval switch
            {
                "WEEK" => date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7)),
                "MONTH" => new DateTime(date.Year, date.Month, 1),
                "QUARTER" => new DateTime(date.Year, (date.Month - 1) / 3 * 3 + 1, 1),
                "YEAR" => new DateTime(date.Year, 1, 1),
                _ => date
            };

            var orderedRows = timedRows

                .OrderBy(item => item.Bucket)
                .ToList();
            int rowIndex = 0;
            Row? lastEmittedRow = null;

            // Bound calendar arithmetic before stepping, and stream the grid instead of retaining
            // every generated date. This also keeps wide hourly ranges cancellable.
            var lastStep = minDate > maxDate ? -1 : LastFillStep(minDate, maxDate, interval);
            for (int step = 0; step <= lastStep; step++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var stepDate = StepFromStart(minDate, interval, step);
                if (stepDate > maxDate) break;

                while (rowIndex < orderedRows.Count && orderedRows[rowIndex].Bucket < stepDate)
                {
                    var offRow = orderedRows[rowIndex++].Row.Clone();
                    await sink.WriteRowAsync(offRow);
                    lastEmittedRow = offRow;
                }

                if (byBucket.TryGetValue(stepDate, out var existingRows))
                {
                    foreach (var existing in existingRows)
                    {
                        var clone = existing.Clone();
                        await sink.WriteRowAsync(clone);
                        lastEmittedRow = clone;
                        rowIndex++;
                    }
                }
                else if ((rowIndex == 0 || PeriodStart(orderedRows[rowIndex - 1].Bucket) != PeriodStart(stepDate)) &&
                         (rowIndex == orderedRows.Count || PeriodStart(orderedRows[rowIndex].Bucket) != PeriodStart(stepDate)))
                {
                    await sink.WriteRowAsync(
                        CreateGapRow(
                            sink.Schema,
                            columns,
                            dateColumn,
                            groupColumns,
                            template,
                            stepDate,
                            isForwardFill,
                            lastEmittedRow,
                            gapFillValue,
                            isHourly));
                }
            }

            while (rowIndex < orderedRows.Count)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                await sink.WriteRowAsync(orderedRows[rowIndex++].Row.Clone());
            }
        }

        await sink.CompleteAsync();
    }

    private async Task ExecuteInterpolate(TransformStatement stmt, IExecutionContext context)
    {
        ValidateAllowedOptions(stmt, "INTERPOLATE", "VALUE_COL", "VALUE_COLS", "ORDER_COL", "METHOD", "BY_GROUP");
        var valueCols = GetValueColumnList(stmt.Options, "INTERPOLATE");
        var orderCol = GetStringOption(stmt.Options, "ORDER_COL", "INTERPOLATE");
        var method = stmt.Options.ContainsKey("METHOD")
            ? GetStringOption(stmt.Options, "METHOD", "INTERPOLATE")
            : "LINEAR";
        var groupColumns = GetOptionalColumnList(stmt.Options, "BY_GROUP");

        bool isForward = string.Equals(method, "FORWARD", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(method, "FORWARD_FILL", StringComparison.OrdinalIgnoreCase);
        bool isBackward = string.Equals(method, "BACKWARD", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(method, "BACKWARD_FILL", StringComparison.OrdinalIgnoreCase);
        bool isLinear = string.Equals(method, "LINEAR", StringComparison.OrdinalIgnoreCase);
        if (!isForward && !isBackward && !isLinear)
        {
            throw new ExecutionException($"Unsupported INTERPOLATE method: {method}");
        }

        using var staged = await StageSourceRows(stmt, context, "INTERPOLATE");
        var (rows, columns, sourceSchema, sourceName) = (staged.Rows, staged.Columns, staged.SourceSchema, staged.SourceName);
        ValidateColumnsExist(sourceName, columns, "INTERPOLATE",
            ("VALUE_COLS", valueCols),
            ("ORDER_COL", [orderCol]),
            ("BY_GROUP", groupColumns));

        foreach (var numericCol in valueCols) ValidateNumericColumn(rows, numericCol, "INTERPOLATE");
        var targetSchemaDefs = BuildTargetSchemaDefinitions(stmt, columns, sourceSchema);
        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, "INTERPOLATE", targetSchemaDefs, staged.Baseline, _logger);

        foreach (var group in rows.GroupBy(row => BuildGroupKey(row, groupColumns, context.CaseSensitiveComparison)))
        {
            var sortedGroup = group
                .Select(row => (Row: row, Order: GetOrderValue(row[orderCol], "INTERPOLATE", orderCol)))
                .OrderBy(item => item.Order)
                .ToList();
            int n = sortedGroup.Count;

            foreach (var valueCol in valueCols)
            {
                if (isForward)
                {
                    object? lastVal = null;
                    for (int i = 0; i < n; i++)
                    {
                        var val = GetValue(sortedGroup[i].Row[valueCol]);
                        if (val != null)
                        {
                            lastVal = val;
                        }
                        else if (lastVal != null)
                        {
                            sortedGroup[i].Row[valueCol] = lastVal;
                        }
                    }
                }
                else if (isBackward)
                {
                    object? nextVal = null;
                    for (int i = n - 1; i >= 0; i--)
                    {
                        var val = GetValue(sortedGroup[i].Row[valueCol]);
                        if (val != null)
                        {
                            nextVal = val;
                        }
                        else if (nextVal != null)
                        {
                            sortedGroup[i].Row[valueCol] = nextVal;
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (GetValue(sortedGroup[i].Row[valueCol]) != null) continue;

                        int prevIdx = -1;
                        for (int p = i - 1; p >= 0; p--)
                        {
                            if (GetValue(sortedGroup[p].Row[valueCol]) != null)
                            {
                                prevIdx = p;
                                break;
                            }
                        }

                        int nextIdx = -1;
                        for (int nx = i + 1; nx < n; nx++)
                        {
                            if (GetValue(sortedGroup[nx].Row[valueCol]) != null)
                            {
                                nextIdx = nx;
                                break;
                            }
                        }

                        if (prevIdx != -1 && nextIdx != -1)
                        {
                            var y0 = ToDecimal(GetValue(sortedGroup[prevIdx].Row[valueCol])!, "INTERPOLATE", valueCol);
                            var y1 = ToDecimal(GetValue(sortedGroup[nextIdx].Row[valueCol])!, "INTERPOLATE", valueCol);
                            var x0 = sortedGroup[prevIdx].Order;
                            var x1 = sortedGroup[nextIdx].Order;
                            var x = sortedGroup[i].Order;

                            sortedGroup[i].Row[valueCol] = x1 == x0
                                ? y0
                                : LinearInterpolate(y0, y1, x0, x1, x);
                        }
                    }
                }
            }

            foreach (var item in sortedGroup)
            {
                await sink.WriteRowAsync(item.Row);
            }
        }

        await sink.CompleteAsync();
    }

    private async Task ExecuteDeduplicate(TransformStatement stmt, IExecutionContext context)
    {
        ValidateAllowedOptions(stmt, "DEDUPLICATE", "KEY_COLS", "ORDER_BY", "KEEP", "REJECT_INTO");
        if (!stmt.Options.TryGetValue("KEY_COLS", out var kExpr))
        {
            throw new ExecutionException("DEDUPLICATE algorithm requires KEY_COLS parameter");
        }
        var keyCols = GetGroupColumns(kExpr);
        if (keyCols.Count == 0)
        {
            throw new ExecutionException("DEDUPLICATE KEY_COLS must specify at least one column.");
        }

        var orderByStr = stmt.Options.ContainsKey("ORDER_BY")
            ? GetStringOption(stmt.Options, "ORDER_BY", "DEDUPLICATE")
            : null;
        var keep = stmt.Options.ContainsKey("KEEP")
            ? GetStringOption(stmt.Options, "KEEP", "DEDUPLICATE").ToUpperInvariant()
            : "FIRST";

        if (keep is not ("FIRST" or "LAST" or "UNIQUE_ONLY"))
        {
            throw new ExecutionException($"Unsupported DEDUPLICATE KEEP option: {keep}");
        }

        string? rejectInto = stmt.Options.ContainsKey("REJECT_INTO")
            ? GetStringOption(stmt.Options, "REJECT_INTO", "DEDUPLICATE")
            : null;
        if (rejectInto != null)
        {
            if (!rejectInto.StartsWith("#", StringComparison.Ordinal))
            {
                throw new ExecutionException($"DEDUPLICATE REJECT_INTO target '{rejectInto}' must be a temporary table starting with '#'.");
            }
            if (string.Equals(rejectInto, stmt.TargetTable.TableName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ExecutionException($"DEDUPLICATE REJECT_INTO target '{rejectInto}' cannot be the same as the target table.");
            }
            // COMPAT_BREAK: 0.24.0 — the rejected rows replaced the source (#574).
            if (stmt.SourceTable != null && string.Equals(rejectInto, stmt.SourceTable.TableName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ExecutionException($"DEDUPLICATE REJECT_INTO target '{rejectInto}' cannot be the same as the source table.");
            }
        }

        List<SortKey>? sortKeys = !string.IsNullOrWhiteSpace(orderByStr) ? ParseOrderBy(orderByStr) : null;

        using var staged = await StageSourceRows(stmt, context, "DEDUPLICATE");
        var (rows, columns, sourceSchema, sourceName) = (staged.Rows, staged.Columns, staged.SourceSchema, staged.SourceName);
        ValidateColumnsExist(sourceName, columns, "DEDUPLICATE",
            ("KEY_COLS", keyCols),
            ("ORDER_BY", sortKeys?.Select(sk => sk.ColumnName) ?? []));

        var targetSchemaDefs = CopySourceSchemaDefinitions(columns, sourceSchema);
        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, "DEDUPLICATE", targetSchemaDefs, staged.Baseline, _logger);
        TransformOutputSink? rejectSink = rejectInto != null
            ? await TransformOutputSink.CreateForTableAsync(
                new TableReference(rejectInto),
                stmt,
                context,
                "DEDUPLICATE (REJECT_INTO)",
                CopySourceSchemaDefinitions(columns, sourceSchema),
                _logger)
            : null;

        try
        {
            var comparer = sortKeys is { Count: > 0 } ? new RowComparer(sortKeys, context.CaseSensitiveComparison) : null;
            foreach (var group in rows.GroupBy(row => BuildGroupKey(row, keyCols, context.CaseSensitiveComparison)))
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                // LINQ OrderBy is a stable merge sort in .NET, preserving input order on ties.
                var groupRows = comparer != null
                    ? group.OrderBy(r => r, comparer).ToList()
                    : group.ToList();
                if (groupRows.Count == 0) continue;

                if (keep == "UNIQUE_ONLY")
                {
                    if (groupRows.Count == 1)
                    {
                        await sink.WriteRowAsync(groupRows[0]);
                    }
                    else if (rejectSink != null)
                    {
                        foreach (var rejected in groupRows)
                        {
                            await rejectSink.WriteRowAsync(rejected.Clone());
                        }
                    }
                    continue;
                }

                int keepIdx = keep == "LAST" ? groupRows.Count - 1 : 0;
                await sink.WriteRowAsync(groupRows[keepIdx]);

                if (rejectSink != null)
                {
                    for (int i = 0; i < groupRows.Count; i++)
                    {
                        if (i != keepIdx)
                        {
                            await rejectSink.WriteRowAsync(groupRows[i].Clone());
                        }
                    }
                }
            }

            await sink.CompleteAsync();
            if (rejectSink != null)
            {
                await rejectSink.CompleteAsync(primary: false); // COMPAT_BREAK: 0.25
            }
        }
        finally
        {
            if (rejectSink != null)
            {
                await rejectSink.DisposeAsync();
            }
        }
    }

    private async Task ExecutePivot(TransformStatement stmt, IExecutionContext context)
    {
        ValidateAllowedOptions(stmt, "PIVOT", "ROW_FIELDS", "PIVOT_FIELD", "VALUE_FIELD", "AGGREGATE");
        if (!stmt.Options.TryGetValue("ROW_FIELDS", out var rfExpr))
        {
            throw new ExecutionException("PIVOT algorithm requires ROW_FIELDS parameter");
        }
        var rowFields = GetGroupColumns(rfExpr);
        var pivotField = GetStringOption(stmt.Options, "PIVOT_FIELD", "PIVOT");
        var valueField = GetStringOption(stmt.Options, "VALUE_FIELD", "PIVOT");
        var aggregate = stmt.Options.ContainsKey("AGGREGATE")
            ? GetStringOption(stmt.Options, "AGGREGATE", "PIVOT")
            : "SUM";
        ValidateAggregate(aggregate, "PIVOT");

        using var staged = await StageSourceRows(stmt, context, "PIVOT");
        var (rows, columns, sourceSchema, sourceName) = (staged.Rows, staged.Columns, staged.SourceSchema, staged.SourceName);
        ValidateColumnsExist(sourceName, columns, "PIVOT",
            ("ROW_FIELDS", rowFields),
            ("PIVOT_FIELD", [pivotField]),
            ("VALUE_FIELD", [valueField]));

        var pivotEntries = rows
            .Select(r => GetValue(r[pivotField]))
            .Select(v => (IsNull: v == null, ColumnName: v?.ToString() ?? "NULL"))
            .GroupBy(x => (x.IsNull, x.ColumnName.ToUpperInvariant()))
            .Select(g => g.First())
            .OrderBy(x => x.ColumnName, StringComparer.Ordinal)
            .ToList();

        var targetSchemaDefs = CopySourceSchemaDefinitions(rowFields, sourceSchema);
        var seenCols = new HashSet<string>(rowFields, StringComparer.OrdinalIgnoreCase);
        var valueSourceType = sourceSchema.TryGetValue(valueField, out var valDef) ? valDef.DataType : "DECIMAL";
        var pivotColType = TransformSchemaProjection.InferAggregateType(aggregate, valueSourceType);
        foreach (var entry in pivotEntries)
        {
            // COMPAT_BREAK: 0.25
            if (string.IsNullOrWhiteSpace(entry.ColumnName))
                throw new ExecutionException($"PIVOT_FIELD '{pivotField}' in '{sourceName}' produced a blank output column name.",
                    null, stmt.Line, stmt.Column);
            // COMPAT_BREAK: 0.23 - do not overwrite a grouping key or another pivot value.
            if (!seenCols.Add(entry.ColumnName))
            {
                throw new ExecutionException($"PIVOT output column '{entry.ColumnName}' is ambiguous. Rename the grouping column or pivot value before transforming.");
            }
            targetSchemaDefs.Add(new ColumnDefinition(entry.ColumnName, pivotColType, false) { IsNullable = true });
        }

        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, "PIVOT", targetSchemaDefs, staged.Baseline, _logger);

        foreach (var group in rows.GroupBy(row => BuildGroupKey(row, rowFields, context.CaseSensitiveComparison)))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var groupRows = group.ToList();
            var firstRow = groupRows[0];

            var outRow = new Row(sink.Schema);
            foreach (var rf in rowFields)
            {
                outRow[rf] = firstRow[rf];
            }

            foreach (var entry in pivotEntries)
            {
                var matchingValues = groupRows
                    .Where(r =>
                    {
                        var val = GetValue(r[pivotField]);
                        return entry.IsNull
                            ? val == null
                            : val != null && string.Equals(val.ToString(), entry.ColumnName, StringComparison.OrdinalIgnoreCase);
                    })
                    .Select(r => r[valueField])
                    .ToList();

                outRow[entry.ColumnName] = AggregateValues(matchingValues, aggregate, "PIVOT", context.CaseSensitiveComparison);
            }

            await sink.WriteRowAsync(outRow);
        }

        await sink.CompleteAsync();
    }

    private async Task ExecuteUnpivot(TransformStatement stmt, IExecutionContext context)
    {
        var algoName = stmt.Algorithm.ToUpperInvariant();
        ValidateAllowedOptions(stmt, algoName, "ID_COLS", "VALUE_COLS", "NAME_COL", "VALUE_COL", "INCLUDE_NULLS");

        var idCols = GetOptionalColumnList(stmt.Options, "ID_COLS");
        if (!stmt.Options.TryGetValue("VALUE_COLS", out var vcExpr))
        {
            throw new ExecutionException($"{algoName} algorithm requires VALUE_COLS parameter");
        }
        var valueCols = GetGroupColumns(vcExpr);
        if (valueCols.Count == 0)
        {
            throw new ExecutionException($"{algoName} VALUE_COLS must specify at least one column.");
        }

        var distinctValueCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var vc in valueCols)
        {
            if (!distinctValueCols.Add(vc))
                throw new ExecutionException($"{algoName} VALUE_COLS contains duplicate column '{vc}'.");
        }

        var nameCol = stmt.Options.ContainsKey("NAME_COL")
            ? GetStringOption(stmt.Options, "NAME_COL", algoName)
            : "name";
        var valueCol = stmt.Options.ContainsKey("VALUE_COL")
            ? GetStringOption(stmt.Options, "VALUE_COL", algoName)
            : "value";

        bool includeNulls = false;
        if (stmt.Options.ContainsKey("INCLUDE_NULLS"))
        {
            var rawNulls = GetStringOption(stmt.Options, "INCLUDE_NULLS", algoName).Trim().ToUpperInvariant();
            if (rawNulls == "ON")
                includeNulls = true;
            else if (rawNulls == "OFF")
                includeNulls = false;
            else
                throw new ExecutionException($"{algoName} INCLUDE_NULLS must be ON or OFF, got '{rawNulls}'.");
        }

        using var staged = await StageSourceRows(stmt, context, algoName);
        var (rows, columns, sourceSchema, sourceName) = (staged.Rows, staged.Columns, staged.SourceSchema, staged.SourceName);
        ValidateColumnsExist(sourceName, columns, algoName,
            ("ID_COLS", idCols),
            ("VALUE_COLS", valueCols));

        var seenCols = new HashSet<string>(idCols, StringComparer.OrdinalIgnoreCase);
        if (!seenCols.Add(nameCol))
            throw new ExecutionException($"{algoName} output column NAME_COL '{nameCol}' collides with ID_COLS.");
        if (!seenCols.Add(valueCol))
            throw new ExecutionException($"{algoName} output column VALUE_COL '{valueCol}' collides with ID_COLS or NAME_COL.");

        var sourceTypeMap = sourceSchema.ToDictionary(kv => kv.Key, kv => kv.Value.DataType, StringComparer.OrdinalIgnoreCase);
        var valueColType = TransformSchemaProjection.InferUnpivotValueType(valueCols, sourceTypeMap);

        var targetSchemaDefs = CopySourceSchemaDefinitions(idCols, sourceSchema);
        targetSchemaDefs.Add(new ColumnDefinition(nameCol, "VARCHAR", false) { IsNullable = false });
        targetSchemaDefs.Add(new ColumnDefinition(valueCol, valueColType, false) { IsNullable = true });

        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, algoName, targetSchemaDefs, staged.Baseline, _logger);

        foreach (var row in rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            foreach (var vc in valueCols)
            {
                var cellValue = GetValue(row[vc]);
                if (cellValue == null && !includeNulls)
                    continue;

                var outRow = new Row(sink.Schema);
                foreach (var idCol in idCols)
                {
                    outRow[idCol] = row[idCol];
                }
                outRow[nameCol] = vc;
                outRow[valueCol] = cellValue;
                await sink.WriteRowAsync(outRow);
            }
        }

        await sink.CompleteAsync();
    }

    private async Task ExecuteTopNOthers(TransformStatement stmt, IExecutionContext context)
    {
        ValidateAllowedOptions(stmt, "TOP_N_OTHERS", "N", "VALUE_COL", "CATEGORY_COL", "OTHERS_LABEL", "AGGREGATE", "BY_GROUP");
        var n = await EvaluateIntOption(stmt.Options, "N", "TOP_N_OTHERS", 5, context);
        if (n < 0)
        {
            throw new ExecutionException($"TOP_N_OTHERS N must be >= 0, got {n}.");
        }
        var valueCol = GetStringOption(stmt.Options, "VALUE_COL", "TOP_N_OTHERS");
        var categoryCol = GetStringOption(stmt.Options, "CATEGORY_COL", "TOP_N_OTHERS");
        var othersLabel = stmt.Options.ContainsKey("OTHERS_LABEL")
            ? GetStringOption(stmt.Options, "OTHERS_LABEL", "TOP_N_OTHERS")
            : "Others";
        var aggregate = stmt.Options.ContainsKey("AGGREGATE")
            ? GetStringOption(stmt.Options, "AGGREGATE", "TOP_N_OTHERS")
            : "SUM";
        ValidateAggregate(aggregate, "TOP_N_OTHERS");
        var groupColumns = GetOptionalColumnList(stmt.Options, "BY_GROUP");

        using var staged = await StageSourceRows(stmt, context, "TOP_N_OTHERS");
        var (rows, columns, sourceSchema, sourceName) = (staged.Rows, staged.Columns, staged.SourceSchema, staged.SourceName);
        ValidateColumnsExist(sourceName, columns, "TOP_N_OTHERS",
            ("VALUE_COL", [valueCol]),
            ("CATEGORY_COL", [categoryCol]),
            ("BY_GROUP", groupColumns));

        var targetSchemaDefs = BuildTargetSchemaDefinitions(stmt, columns, sourceSchema, forceNullablePassThrough: true);
        columns = targetSchemaDefs.Select(column => column.ColumnName).ToList();
        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, "TOP_N_OTHERS", targetSchemaDefs, staged.Baseline, _logger);

        foreach (var group in rows.GroupBy(row => BuildGroupKey(row, groupColumns, context.CaseSensitiveComparison)))
        {
            var groupRows = group.ToList();
            if (groupRows.Count == 0) continue;

            var categoryAggs = groupRows
                .GroupBy(r =>
                {
                    var cat = GetValue(r[categoryCol]);
                    var raw = cat?.ToString() ?? string.Empty;
                    return (IsNull: cat == null, Key: context.CaseSensitiveComparison ? raw : raw.ToUpperInvariant());
                })
                .Select(cg =>
                {
                    var catRows = cg.ToList();
                    var aggRaw = AggregateValues(catRows.Select(r => r[valueCol]).ToList(), aggregate, "TOP_N_OTHERS", context.CaseSensitiveComparison);
                    decimal? aggVal = aggRaw == null ? null : Convert.ToDecimal(aggRaw, CultureInfo.InvariantCulture);
                    return new
                    {
                        RawCategory = catRows[0][categoryCol],
                        Rows = catRows,
                        AggRaw = aggRaw,
                        AggValue = aggVal
                    };
                })
                .OrderByDescending(c => c.AggValue.HasValue)
                .ThenByDescending(c => c.AggValue)
                .ToList();

            var topEntries = categoryAggs.Take(n).ToList();
            var otherEntries = categoryAggs.Skip(n).ToList();
            // COMPAT_BREAK: 0.25
            if (otherEntries.Count > 0 && categoryAggs.Any(entry =>
                string.Equals(GetValue(entry.RawCategory)?.ToString(), othersLabel,
                    context.CaseSensitiveComparison ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)))
            {
                throw new ExecutionException("TOP_N_OTHERS found a category matching the rollup label. Set OTHERS_LABEL to an unused name.");
            }

            foreach (var entry in topEntries)
            {
                var outRow = new Row(sink.Schema);
                var template = entry.Rows[0];
                foreach (var col in columns)
                {
                    if (groupColumns.Contains(col, StringComparer.OrdinalIgnoreCase))
                    {
                        outRow[col] = template[col];
                    }
                    else if (string.Equals(col, categoryCol, StringComparison.OrdinalIgnoreCase))
                    {
                        outRow[col] = entry.RawCategory;
                    }
                    else if (string.Equals(col, valueCol, StringComparison.OrdinalIgnoreCase))
                    {
                        outRow[col] = entry.AggRaw;
                    }
                    else
                    {
                        outRow[col] = null;
                    }
                }
                await sink.WriteRowAsync(outRow);
            }

            if (otherEntries.Count > 0)
            {
                var otherRows = otherEntries.SelectMany(e => e.Rows).ToList();
                var othersRow = new Row(sink.Schema);
                var firstOther = otherRows[0];
                foreach (var col in columns)
                {
                    if (groupColumns.Contains(col, StringComparer.OrdinalIgnoreCase))
                    {
                        othersRow[col] = firstOther[col];
                    }
                    else if (string.Equals(col, categoryCol, StringComparison.OrdinalIgnoreCase))
                    {
                        othersRow[col] = othersLabel;
                    }
                    else if (string.Equals(col, valueCol, StringComparison.OrdinalIgnoreCase))
                    {
                        othersRow[col] = AggregateValues(otherRows.Select(r => r[valueCol]).ToList(), aggregate, "TOP_N_OTHERS", context.CaseSensitiveComparison);
                    }
                    else
                    {
                        othersRow[col] = null;
                    }
                }
                await sink.WriteRowAsync(othersRow);
            }
        }

        await sink.CompleteAsync();
    }

    private async Task ExecutePeriodComparison(TransformStatement stmt, IExecutionContext context)
    {
        ValidateAllowedOptions(stmt, "PERIOD_COMPARISON", "DATE_COL", "VALUE_COL", "PERIOD", "BY_GROUP", "DIFF_COL", "PCT_COL");
        var dateCol = GetStringOption(stmt.Options, "DATE_COL", "PERIOD_COMPARISON");
        var valueCol = GetStringOption(stmt.Options, "VALUE_COL", "PERIOD_COMPARISON");
        var period = GetStringOption(stmt.Options, "PERIOD", "PERIOD_COMPARISON");
        ValidatePeriod(period);
        var groupColumns = GetOptionalColumnList(stmt.Options, "BY_GROUP");
        var diffCol = stmt.Options.ContainsKey("DIFF_COL")
            ? GetStringOption(stmt.Options, "DIFF_COL", "PERIOD_COMPARISON")
            : $"{valueCol}_diff";
        var pctCol = stmt.Options.ContainsKey("PCT_COL")
            ? GetStringOption(stmt.Options, "PCT_COL", "PERIOD_COMPARISON")
            : $"{valueCol}_pct";

        using var staged = await StageSourceRows(stmt, context, "PERIOD_COMPARISON");
        var (rows, columns, sourceSchema, sourceName) = (staged.Rows, staged.Columns, staged.SourceSchema, staged.SourceName);
        ValidateColumnsExist(sourceName, columns, "PERIOD_COMPARISON",
            ("DATE_COL", [dateCol]),
            ("VALUE_COL", [valueCol]),
            ("BY_GROUP", groupColumns));

        ValidateNumericColumn(rows, valueCol, "PERIOD_COMPARISON");
        var targetSchemaDefs = BuildTargetSchemaDefinitions(stmt, columns, sourceSchema);
        RefuseToOverwriteSourceColumns(stmt, staged.Columns);
        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, "PERIOD_COMPARISON", targetSchemaDefs, staged.Baseline, _logger);

        foreach (var group in rows.GroupBy(row => BuildGroupKey(row, groupColumns, context.CaseSensitiveComparison)))
        {
            var sortedGroup = group
                .Select(row =>
                {
                    if (!TryGetDate(row[dateCol], out var dt))
                    {
                        throw new ExecutionException($"PERIOD_COMPARISON could not convert a value in column '{dateCol}' to a date.");
                    }
                    return (Row: row, Date: dt);
                })
                .OrderBy(item => item.Date)
                .ToList();

            var byDate = new Dictionary<DateTime, decimal?>();
            foreach (var item in sortedGroup)
            {
                var value = GetValue(item.Row[valueCol]);
                // COMPAT_BREAK: 0.25
                if (!byDate.TryAdd(item.Date.Date, value == null ? null : ToDecimal(value, "PERIOD_COMPARISON", valueCol)))
                {
                    var keys = string.Join(", ", groupColumns.Select(c => $"{c}={GetValue(item.Row[c])}"));
                    var scope = keys.Length == 0 ? "" : $" in group {keys}";
                    throw new ExecutionException($"PERIOD_COMPARISON found duplicate date {item.Date:yyyy-MM-dd}{scope}. Aggregate to one row per date and group first.");
                }
            }

            foreach (var item in sortedGroup)
            {
                var row = item.Row;
                var currentDate = item.Date;

                var outRow = new Row(sink.Schema);
                foreach (var col in columns)
                {
                    outRow[col] = row[col];
                }

                var rawCurVal = GetValue(row[valueCol]);
                if (rawCurVal != null && TryLookupPriorValue(byDate, currentDate, period, out var priorVal) && priorVal.HasValue)
                {
                    var curVal = ToDecimal(rawCurVal, "PERIOD_COMPARISON", valueCol);
                    outRow[diffCol] = curVal - priorVal.Value;
                    outRow[pctCol] = priorVal.Value != 0m ? (curVal - priorVal.Value) / priorVal.Value * 100m : null;
                }
                else
                {
                    outRow[diffCol] = null;
                    outRow[pctCol] = null;
                }

                await sink.WriteRowAsync(outRow);
            }
        }

        await sink.CompleteAsync();
    }

    private static bool TryLookupPriorValue(
        Dictionary<DateTime, decimal?> byDate,
        DateTime currentDate,
        string period,
        out decimal? priorValue)
    {
        var exactPrior = AddPeriod(currentDate, period, -1);
        if (byDate.TryGetValue(exactPrior.Date, out priorValue))
        {
            return true;
        }

        // Month-end alignment: e.g., 2026-02-28 (month end) looks back to 2026-01-31 (MONTH) or 2025-11-30 (QUARTER).
        if ((string.Equals(period, "MONTH", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(period, "QUARTER", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(period, "YEAR", StringComparison.OrdinalIgnoreCase)) &&
            currentDate.Day == DateTime.DaysInMonth(currentDate.Year, currentDate.Month))
        {
            var monthEndPrior = new DateTime(
                exactPrior.Year,
                exactPrior.Month,
                DateTime.DaysInMonth(exactPrior.Year, exactPrior.Month));
            if (byDate.TryGetValue(monthEndPrior, out priorValue))
            {
                return true;
            }
        }

        priorValue = null;
        return false;
    }

    private static DateTime AddPeriod(DateTime dt, string period, int count)
    {
        return period.ToUpperInvariant() switch
        {
            "DAY" => dt.AddDays(count),
            "WEEK" => dt.AddDays(count * 7),
            "MONTH" => dt.AddMonths(count),
            "QUARTER" => dt.AddMonths(count * 3),
            "YEAR" => dt.AddYears(count),
            _ => throw new ExecutionException($"Unsupported comparison period: {period}")
        };
    }

    private async Task ExecuteShareOfTotal(TransformStatement stmt, IExecutionContext context)
    {
        ValidateAllowedOptions(stmt, "SHARE_OF_TOTAL", "VALUE_COL", "BY_GROUP", "SHARE_COL");
        var valueCol = GetStringOption(stmt.Options, "VALUE_COL", "SHARE_OF_TOTAL");
        var groupColumns = GetOptionalColumnList(stmt.Options, "BY_GROUP");
        var shareCol = stmt.Options.ContainsKey("SHARE_COL")
            ? GetStringOption(stmt.Options, "SHARE_COL", "SHARE_OF_TOTAL")
            : $"{valueCol}_share";

        using var staged = await StageSourceRows(stmt, context, "SHARE_OF_TOTAL");
        var (rows, columns, sourceSchema, sourceName) = (staged.Rows, staged.Columns, staged.SourceSchema, staged.SourceName);
        ValidateColumnsExist(sourceName, columns, "SHARE_OF_TOTAL",
            ("VALUE_COL", [valueCol]),
            ("BY_GROUP", groupColumns));

        ValidateNumericColumn(rows, valueCol, "SHARE_OF_TOTAL");
        var targetSchemaDefs = BuildTargetSchemaDefinitions(stmt, columns, sourceSchema);
        RefuseToOverwriteSourceColumns(stmt, staged.Columns);
        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, "SHARE_OF_TOTAL", targetSchemaDefs, staged.Baseline, _logger);

        foreach (var group in rows.GroupBy(row => BuildGroupKey(row, groupColumns, context.CaseSensitiveComparison)))
        {
            var groupRows = group.ToList();
            var totalSum = groupRows
                .Select(r => GetValue(r[valueCol]))
                .Where(v => v != null)
                .Select(v => ToDecimal(v!, "SHARE_OF_TOTAL", valueCol))
                .Sum();

            foreach (var row in groupRows)
            {
                var outRow = new Row(sink.Schema);
                foreach (var col in columns)
                {
                    outRow[col] = row[col];
                }

                var rawVal = GetValue(row[valueCol]);
                if (rawVal == null)
                {
                    outRow[shareCol] = null;
                }
                else
                {
                    var val = ToDecimal(rawVal, "SHARE_OF_TOTAL", valueCol);
                    outRow[shareCol] = totalSum != 0m ? val / totalSum : 0m;
                }

                await sink.WriteRowAsync(outRow);
            }
        }

        await sink.CompleteAsync();
    }

    private async Task ExecuteNormalize(TransformStatement stmt, IExecutionContext context)
    {
        ValidateAllowedOptions(stmt, "NORMALIZE", "VALUE_COL", "VALUE_COLS", "METHOD", "BY_GROUP", "NORM_COL");
        var valueCols = GetValueColumnList(stmt.Options, "NORMALIZE");
        var method = stmt.Options.ContainsKey("METHOD")
            ? GetStringOption(stmt.Options, "METHOD", "NORMALIZE")
            : "MIN_MAX";
        var groupColumns = GetOptionalColumnList(stmt.Options, "BY_GROUP");

        var explicitNormCols = GetOptionalColumnList(stmt.Options, "NORM_COL");
        if (explicitNormCols.Count > 0 && explicitNormCols.Count != valueCols.Count)
        {
            throw new ExecutionException(
                $"NORMALIZE NORM_COL count ({explicitNormCols.Count}) must match VALUE_COLS count ({valueCols.Count}).");
        }
        var normCols = valueCols
            .Select((col, idx) => explicitNormCols.Count > 0 ? explicitNormCols[idx] : $"{col}_normalized")
            .ToList();

        bool isMinMax = string.Equals(method, "MIN_MAX", StringComparison.OrdinalIgnoreCase);
        bool isZScore = string.Equals(method, "Z_SCORE", StringComparison.OrdinalIgnoreCase);
        if (!isMinMax && !isZScore)
        {
            throw new ExecutionException($"Unsupported NORMALIZE method: {method}");
        }

        using var staged = await StageSourceRows(stmt, context, "NORMALIZE");
        var (rows, columns, sourceSchema, sourceName) = (staged.Rows, staged.Columns, staged.SourceSchema, staged.SourceName);
        ValidateColumnsExist(sourceName, columns, "NORMALIZE",
            ("VALUE_COLS", valueCols),
            ("BY_GROUP", groupColumns));

        foreach (var numericCol in valueCols) ValidateNumericColumn(rows, numericCol, "NORMALIZE");
        var targetSchemaDefs = BuildTargetSchemaDefinitions(stmt, columns, sourceSchema);
        RefuseToOverwriteSourceColumns(stmt, staged.Columns);
        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, "NORMALIZE", targetSchemaDefs, staged.Baseline, _logger);

        foreach (var group in rows.GroupBy(row => BuildGroupKey(row, groupColumns, context.CaseSensitiveComparison)))
        {
            var groupRows = group.ToList();
            if (groupRows.Count == 0) continue;

            var computedByRow = new Dictionary<string, decimal?[]>(StringComparer.OrdinalIgnoreCase);
            for (int colIdx = 0; colIdx < valueCols.Count; colIdx++)
            {
                var valueCol = valueCols[colIdx];
                var normCol = normCols[colIdx];
                var normalized = new decimal?[groupRows.Count];

                if (isMinMax)
                {
                    var nonNullVals = groupRows
                        .Select(r => GetValue(r[valueCol]))
                        .Where(v => v != null)
                        .Select(v => ToDecimal(v!, "NORMALIZE", valueCol))
                        .ToList();
                    var min = nonNullVals.Count > 0 ? nonNullVals.Min() : 0m;
                    var max = nonNullVals.Count > 0 ? nonNullVals.Max() : 0m;
                    var range = max - min;

                    for (int rIdx = 0; rIdx < groupRows.Count; rIdx++)
                    {
                        var rawVal = GetValue(groupRows[rIdx][valueCol]);
                        if (rawVal != null)
                        {
                            var val = ToDecimal(rawVal, "NORMALIZE", valueCol);
                            normalized[rIdx] = range != 0m ? (val - min) / range : 0m;
                        }
                    }
                }
                else
                {
                    var nonNullVals = groupRows
                        .Select(r => GetValue(r[valueCol]))
                        .Where(v => v != null)
                        .Select(v => ToDouble(v!, "NORMALIZE", valueCol))
                        .ToList();
                    var count = nonNullVals.Count;
                    var mean = count > 0 ? nonNullVals.Average() : 0.0;
                    var sumOfSquares = count > 0 ? nonNullVals.Select(v => Math.Pow(v - mean, 2)).Sum() : 0.0;
                    var stddev = count > 0 ? Math.Sqrt(sumOfSquares / count) : 0.0;

                    for (int rIdx = 0; rIdx < groupRows.Count; rIdx++)
                    {
                        var rawVal = GetValue(groupRows[rIdx][valueCol]);
                        if (rawVal != null)
                        {
                            var val = ToDouble(rawVal, "NORMALIZE", valueCol);
                            normalized[rIdx] = stddev != 0.0 ? (decimal)((val - mean) / stddev) : 0m;
                        }
                    }
                }

                computedByRow[normCol] = normalized;
            }

            for (int rIdx = 0; rIdx < groupRows.Count; rIdx++)
            {
                var row = groupRows[rIdx];
                var outRow = new Row(sink.Schema);
                foreach (var col in columns)
                {
                    outRow[col] = row[col];
                }
                foreach (var normCol in normCols)
                {
                    outRow[normCol] = computedByRow[normCol][rIdx];
                }
                await sink.WriteRowAsync(outRow);
            }
        }

        await sink.CompleteAsync();
    }

    private async Task ExecuteRollingAggregate(TransformStatement stmt, IExecutionContext context)
    {
        ValidateAllowedOptions(stmt, "ROLLING_AGGREGATE", "VALUE_COL", "ORDER_COL", "WINDOW_SIZE", "AGGREGATE", "BY_GROUP", "ROLLING_COL");
        var valueCol = GetStringOption(stmt.Options, "VALUE_COL", "ROLLING_AGGREGATE");
        var orderCol = GetStringOption(stmt.Options, "ORDER_COL", "ROLLING_AGGREGATE");
        var windowSize = await EvaluateIntOption(stmt.Options, "WINDOW_SIZE", "ROLLING_AGGREGATE", 7, context);
        if (windowSize < 1)
        {
            throw new ExecutionException($"ROLLING_AGGREGATE WINDOW_SIZE must be >= 1, got {windowSize}.");
        }
        var aggregate = stmt.Options.ContainsKey("AGGREGATE")
            ? GetStringOption(stmt.Options, "AGGREGATE", "ROLLING_AGGREGATE")
            : "AVG";
        ValidateAggregate(aggregate, "ROLLING_AGGREGATE");
        var groupColumns = GetOptionalColumnList(stmt.Options, "BY_GROUP");
        var rollingCol = stmt.Options.ContainsKey("ROLLING_COL")
            ? GetStringOption(stmt.Options, "ROLLING_COL", "ROLLING_AGGREGATE")
            : $"{valueCol}_rolling";

        using var staged = await StageSourceRows(stmt, context, "ROLLING_AGGREGATE");
        var (rows, columns, sourceSchema, sourceName) = (staged.Rows, staged.Columns, staged.SourceSchema, staged.SourceName);
        ValidateColumnsExist(sourceName, columns, "ROLLING_AGGREGATE",
            ("VALUE_COL", [valueCol]),
            ("ORDER_COL", [orderCol]),
            ("BY_GROUP", groupColumns));

        var targetSchemaDefs = BuildTargetSchemaDefinitions(stmt, columns, sourceSchema);
        RefuseToOverwriteSourceColumns(stmt, staged.Columns);
        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, "ROLLING_AGGREGATE", targetSchemaDefs, staged.Baseline, _logger);

        foreach (var group in rows.GroupBy(row => BuildGroupKey(row, groupColumns, context.CaseSensitiveComparison)))
        {
            var sortedGroup = group
                .Select(row => (Row: row, Order: GetOrderValue(row[orderCol], "ROLLING_AGGREGATE", orderCol)))
                .OrderBy(item => item.Order)
                .ToList();
            int n = sortedGroup.Count;

            for (int i = 0; i < n; i++)
            {
                var startIdx = Math.Max(0, i - windowSize + 1);
                var windowValues = new List<object?>(i - startIdx + 1);
                for (int w = startIdx; w <= i; w++)
                {
                    windowValues.Add(sortedGroup[w].Row[valueCol]);
                }

                var outRow = new Row(sink.Schema);
                foreach (var col in columns)
                {
                    outRow[col] = sortedGroup[i].Row[col];
                }

                outRow[rollingCol] = AggregateValues(windowValues, aggregate, "ROLLING_AGGREGATE", context.CaseSensitiveComparison);
                await sink.WriteRowAsync(outRow);
            }
        }

        await sink.CompleteAsync();
    }

    private static List<string> GetValueColumnList(Dictionary<string, Expression> options, string algorithm)
    {
        bool hasSingle = options.ContainsKey("VALUE_COL");
        bool hasMulti = options.ContainsKey("VALUE_COLS");
        if (hasSingle && hasMulti)
        {
            throw new ExecutionException($"{algorithm} accepts either VALUE_COL or VALUE_COLS, not both.");
        }
        if (!hasSingle && !hasMulti)
        {
            throw new ExecutionException($"Algorithm {algorithm} requires option 'VALUE_COL' or 'VALUE_COLS'");
        }

        var key = hasMulti ? "VALUE_COLS" : "VALUE_COL";
        var cols = GetGroupColumns(options[key]);
        if (cols.Count == 0)
        {
            throw new ExecutionException($"{algorithm} {key} must specify at least one column.");
        }
        return cols;
    }

    private static void ValidateAllowedOptions(
        TransformStatement stmt,
        string algorithm,
        params string[] allowedKeys)
    {
        var allowed = new HashSet<string>(allowedKeys, StringComparer.OrdinalIgnoreCase);
        foreach (var key in stmt.Options.Keys)
        {
            if (!allowed.Contains(key))
            {
                throw new ExecutionException(
                    $"Unknown option '{key}' for TRANSFORM {algorithm}. Allowed options: {string.Join(", ", allowedKeys)}.");
            }
        }
    }

    private static void ValidateColumnsExist(
        string sourceTableName,
        IReadOnlyCollection<string> columns,
        string algorithm,
        params (string OptionName, IEnumerable<string> ColumnNames)[] checks)
    {
        foreach (var (optionName, columnNames) in checks)
        {
            foreach (var col in columnNames)
            {
                if (!columns.Contains(col, StringComparer.OrdinalIgnoreCase))
                {
                    throw new ExecutionException(
                        $"{algorithm} {optionName} column '{col}' was not found in {sourceTableName}.");
                }
            }
        }
    }

    private static void ValidateAggregate(string aggregate, string algorithm)
    {
        if (!SupportedAggregates.Contains(aggregate))
        {
            throw new ExecutionException($"Unsupported {algorithm} aggregate function: {aggregate}");
        }
    }

    private static void ValidateFillInterval(string interval)
    {
        if (interval is not ("HOUR" or "DAY" or "WEEK" or "MONTH" or "QUARTER" or "YEAR"))
        {
            throw new ExecutionException($"Unsupported FILL_DATES INTERVAL: {interval}");
        }
    }

    private static DateTime NormalizeIntervalBucket(DateTime dt, string interval) => interval.ToUpperInvariant() switch
    {
        "HOUR" => new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, 0, 0, dt.Kind),
        _ => dt.Date
    };

    private static DateTime StepFromStart(DateTime start, string interval, int step) => interval.ToUpperInvariant() switch
    {
        "HOUR" => start.AddHours(step),
        "DAY" => start.AddDays(step),
        "WEEK" => start.AddDays(step * 7),
        "MONTH" => start.AddMonths(step),
        "QUARTER" => start.AddMonths(step * 3),
        "YEAR" => start.AddYears(step),
        _ => throw new ExecutionException($"Unsupported FILL_DATES INTERVAL: {interval}")
    };

    private static int LastFillStep(DateTime start, DateTime end, string interval) => interval switch
    {
        "HOUR" => (int)((end.Ticks - start.Ticks) / TimeSpan.TicksPerHour),
        "DAY" => (end - start).Days,
        "WEEK" => (end - start).Days / 7,
        "MONTH" => (end.Year - start.Year) * 12 + end.Month - start.Month,
        "QUARTER" => ((end.Year - start.Year) * 12 + end.Month - start.Month) / 3,
        "YEAR" => end.Year - start.Year,
        _ => throw new ExecutionException($"Unsupported FILL_DATES INTERVAL: {interval}")
    };

    private static async Task<DateTime?> EvaluateOptionalBucketDateAsync(
        Dictionary<string, Expression> options,
        string key,
        string interval,
        IExecutionContext context)
    {
        if (!options.TryGetValue(key, out var expr))
            return null;

        var raw = GetValue(await context.EvaluationContext.EvaluateOperand(expr, Row.Empty));
        if (!TryGetDateTime(raw, out var dt))
        {
            throw new ExecutionException($"FILL_DATES {key} value '{TypeConverter.MessageText(raw)}' could not be converted to a date.");
        }
        return NormalizeIntervalBucket(dt, interval);
    }

    private static void ValidatePeriod(string period)
    {
        if (!string.Equals(period, "DAY", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(period, "WEEK", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(period, "MONTH", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(period, "QUARTER", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(period, "YEAR", StringComparison.OrdinalIgnoreCase))
        {
            throw new ExecutionException($"Unsupported comparison period: {period}");
        }
    }

    private static async Task<int> EvaluateIntOption(
        Dictionary<string, Expression> options,
        string key,
        string algorithm,
        int defaultValue,
        IExecutionContext context)
    {
        if (!options.TryGetValue(key, out var expr))
        {
            return defaultValue;
        }

        var raw = GetValue(await context.EvaluationContext.EvaluateOperand(expr, Row.Empty));
        if (raw == null)
        {
            throw new ExecutionException($"{algorithm} {key} cannot be NULL.");
        }

        try
        {
            return Convert.ToInt32(raw, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            throw new ExecutionException($"{algorithm} {key} value '{TypeConverter.MessageText(raw)}' must be an integer.", ex);
        }
    }

    private static string GetStringOption(Dictionary<string, Expression> options, string key, string algorithm)
    {
        if (!options.TryGetValue(key, out var expr))
            throw new ExecutionException($"Algorithm {algorithm} requires option '{key}'");

        if (expr is LiteralExpression { Value: string s })
            return s;
        if (expr is IdentifierExpression id)
            return id.Name;
        throw new ExecutionException($"Option '{key}' for algorithm {algorithm} must be a string literal or identifier");
    }

    private static List<string> GetOptionalColumnList(Dictionary<string, Expression> options, string key)
    {
        return options.TryGetValue(key, out var expr) ? GetGroupColumns(expr) : new List<string>();
    }

    private static List<string> GetGroupColumns(Expression expr)
    {
        string val;
        if (expr is LiteralExpression { Value: string s })
            val = s;
        else if (expr is IdentifierExpression id)
            val = id.Name;
        else
            throw new ExecutionException("Option must be a string literal or identifier");

        return val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    private static string BuildGroupKey(Row row, IReadOnlyList<string> groupColumns, bool caseSensitive)
    {
        if (groupColumns.Count == 0) return string.Empty;

        var parts = new string[groupColumns.Count];
        for (int i = 0; i < groupColumns.Count; i++)
        {
            var val = GetValue(row[groupColumns[i]]);
            if (val == null)
            {
                parts[i] = "N";
                continue;
            }

            string text = val switch
            {
                string s => ValueComparison.Comparable(caseSensitive ? s : s.ToUpperInvariant()),
                byte[] bytes => Convert.ToBase64String(bytes),
                decimal dec => (dec / 1.00000000000000000000000000000m).ToString(CultureInfo.InvariantCulture),
                DateTime dt => dt.Ticks.ToString(CultureInfo.InvariantCulture),
                DateOnly dOnly => dOnly.ToDateTime(TimeOnly.MinValue).Ticks.ToString(CultureInfo.InvariantCulture),
                _ => Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty
            };
            parts[i] = $"V{text.Length}:{text}";
        }
        return string.Join('|', parts);
    }

    private static Row CreateGapRow(
        TableSchema schema,
        IReadOnlyList<string> columns,
        string dateColumn,
        List<string> groupColumns,
        Row template,
        DateTime date,
        bool isForwardFill,
        Row? lastEmittedRow,
        object? gapFillValue,
        bool isHourly)
    {
        var row = new Row(schema);
        foreach (var column in columns)
        {
            if (column.Equals(dateColumn, StringComparison.OrdinalIgnoreCase))
            {
                // Keep the column's type: hourly intervals require DateTime; daily+ preserve DateOnly when present.
                row[column] = !isHourly && template[column] is DateOnly ? DateOnly.FromDateTime(date) : date;
            }
            else if (groupColumns.Contains(column, StringComparer.OrdinalIgnoreCase))
            {
                row[column] = template[column];
            }
            else if (isForwardFill)
            {
                row[column] = lastEmittedRow != null ? lastEmittedRow[column] : null;
            }
            else
            {
                row[column] = gapFillValue;
            }
        }
        return row;
    }

    private static bool TryGetDateTime(object? value, out DateTime dateTime)
    {
        var v = GetValue(value);
        if (v == null)
        {
            dateTime = default;
            return false;
        }
        return EvaluationUtils.TryToDateTime(v, out dateTime);
    }

    private static bool TryGetDate(object? value, out DateTime date)
    {
        if (!TryGetDateTime(value, out var dt))
        {
            date = default;
            return false;
        }
        date = dt.Date;
        return true;
    }

    private static object? GetValue(object? val)
    {
        if (val == null || val == DBNull.Value) return null;
        return val;
    }

    private static decimal GetOrderValue(object? val, string algorithm, string orderCol)
    {
        var v = GetValue(val);
        if (v == null)
        {
            throw new ExecutionException($"{algorithm} ORDER_COL '{orderCol}' cannot contain NULL values.");
        }
        if (v is DateTime dt) return dt.Ticks;
        if (v is DateOnly dateOnly) return dateOnly.ToDateTime(TimeOnly.MinValue).Ticks;
        if (v is DateTimeOffset dto) return dto.DateTime.Ticks;
        if (v is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
        {
            return Convert.ToDecimal(v, CultureInfo.InvariantCulture);
        }
        if (v is string s)
        {
            if (NumberText.TryParse(s, NumberStyles.Any, out var d))
            {
                return d;
            }
            if (EvaluationUtils.TryToDateTime(s, out var parsedDate))
            {
                return parsedDate.Ticks;
            }
        }
        throw new ExecutionException($"Cannot convert a value in {algorithm} ORDER_COL '{orderCol}' to a numeric or date value.");
    }

    private static decimal LinearInterpolate(decimal y0, decimal y1, decimal x0, decimal x1, decimal x)
    {
        try
        {
            return y0 + (y1 - y0) * (x - x0) / (x1 - x0);
        }
        catch (OverflowException)
        {
            double frac = (double)(x - x0) / (double)(x1 - x0);
            return (decimal)((double)y0 + ((double)(y1 - y0) * frac));
        }
    }

    private static decimal ToDecimal(object value, string algorithm, string column)
    {
        try
        {
            return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            // Without the inner error, which quotes the value.
            throw new ExecutionException($"{algorithm} column '{column}' has a value that is not numeric.");
        }
    }

    private static double ToDouble(object value, string algorithm, string column)
    {
        try
        {
            return Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            // Without the inner error, which quotes the value.
            throw new ExecutionException($"{algorithm} column '{column}' has a value that is not numeric.");
        }
    }

    private record SortKey(string ColumnName, bool Descending);

    private static List<SortKey> ParseOrderBy(string orderBy)
    {
        var result = new List<SortKey>();
        var parts = orderBy.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            var subParts = part.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (subParts.Length == 0) continue;
            if (subParts.Length > 2)
            {
                throw new ExecutionException($"Invalid DEDUPLICATE ORDER_BY clause: '{part}'.");
            }
            var colName = subParts[0];
            bool descending = false;
            if (subParts.Length == 2)
            {
                if (string.Equals(subParts[1], "DESC", StringComparison.OrdinalIgnoreCase))
                {
                    descending = true;
                }
                else if (!string.Equals(subParts[1], "ASC", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ExecutionException($"Invalid DEDUPLICATE ORDER_BY sort direction '{subParts[1]}' in '{part}'. Expected ASC or DESC.");
                }
            }
            result.Add(new SortKey(colName, descending));
        }
        return result;
    }

    private class RowComparer(List<SortKey> sortKeys, bool caseSensitive) : IComparer<Row>
    {
        public int Compare(Row? x, Row? y)
        {
            if (x == null && y == null) return 0;
            if (x == null) return -1;
            if (y == null) return 1;

            foreach (var sk in sortKeys)
            {
                var vx = x[sk.ColumnName];
                var vy = y[sk.ColumnName];
                int cmp = CompareValues(vx, vy, caseSensitive);
                if (cmp != 0)
                {
                    return sk.Descending ? -cmp : cmp;
                }
            }
            return 0;
        }
    }

    private static int CompareValues(object? x, object? y, bool caseSensitive)
    {
        return EvaluationUtils.CompareConstants(x, y, caseSensitive: caseSensitive);
    }

    private static object? AggregateValues(List<object?> values, string aggregate, string algorithm, bool caseSensitive)
    {
        var nonNulls = values.Select(GetValue).Where(v => v != null).Cast<object>().ToList();
        if (string.Equals(aggregate, "COUNT", StringComparison.OrdinalIgnoreCase))
        {
            return (decimal)nonNulls.Count;
        }

        if (nonNulls.Count == 0) return null;

        if (string.Equals(aggregate, "SUM", StringComparison.OrdinalIgnoreCase))
        {
            return NumericResult.Of(nonNulls.Sum(NumericResult.Operand), nonNulls.Exists(NumericResult.IsFloat));
        }
        if (string.Equals(aggregate, "AVG", StringComparison.OrdinalIgnoreCase))
        {
            return NumericResult.Average(nonNulls.Sum(NumericResult.Operand), nonNulls.Count, nonNulls.Exists(NumericResult.IsFloat));
        }
        if (string.Equals(aggregate, "MIN", StringComparison.OrdinalIgnoreCase))
        {
            nonNulls.Sort((a, b) => CompareValues(a, b, caseSensitive));
            return nonNulls[0];
        }
        if (string.Equals(aggregate, "MAX", StringComparison.OrdinalIgnoreCase))
        {
            nonNulls.Sort((a, b) => CompareValues(a, b, caseSensitive));
            return nonNulls[^1];
        }

        throw new ExecutionException($"Unsupported {algorithm} aggregate function: {aggregate}");
    }

    private async Task ExecuteClean(TransformStatement stmt, IExecutionContext context)
    {
        ValidateAllowedOptions(stmt, "CLEAN", "COLS", "RULES");

        var colsSpec = stmt.Options.ContainsKey("COLS")
            ? GetStringOption(stmt.Options, "COLS", "CLEAN")
            : "*";
        var rulesSpec = stmt.Options.ContainsKey("RULES")
            ? GetStringOption(stmt.Options, "RULES", "CLEAN")
            : null;
        var rules = ETL_SQL.Engine.Functions.TextCleaningEngine.ParseRules(rulesSpec);

        using var staged = await StageSourceRows(stmt, context, "CLEAN");
        var columns = staged.Columns;
        var sourceSchema = staged.SourceSchema;

        var targetCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (colsSpec.Trim() == "*")
        {
            foreach (var col in columns)
            {
                if (sourceSchema.TryGetValue(col, out var def))
                {
                    if (IsTextColumnType(def.DataType))
                        targetCols.Add(col);
                }
                else if (staged.Rows.Any(r => r.TryGetValue(col, out var v) && v is string))
                {
                    targetCols.Add(col);
                }
            }
        }
        else
        {
            var requested = colsSpec
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            if (requested.Count == 0)
                throw new ExecutionException("CLEAN requires COLS = '*' or a non-empty comma-separated list of column names.");

            var knownCols = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
            foreach (var col in requested)
            {
                if (!knownCols.Contains(col))
                    throw new ExecutionException($"CLEAN column '{col}' does not exist in source table '{staged.SourceName}'.");
                // COMPAT_BREAK: 0.25
                if (sourceSchema.TryGetValue(col, out var definition) &&
                    definition.DataType.ToUpperInvariant() is "INT" or "INTEGER" or "BIGINT" or "SMALLINT" or "TINYINT" &&
                    rulesSpec?.Trim().ToUpperInvariant() is "UPPER" or "LOWER")
                    _logger.Warning("CLEAN case conversion has no effect on integer column {Column}.", col);
                targetCols.Add(col);
            }
        }

        var targetColumnDefs = CopySourceSchemaDefinitions(columns, sourceSchema);

        long unknownPhones = 0;
        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, "CLEAN", targetColumnDefs, staged.Baseline, _logger);
        foreach (var row in staged.Rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var outRow = new Row(sink.Schema);
            foreach (var col in columns)
            {
                var val = GetValue(row[col]);
                if (val != null && targetCols.Contains(col))
                {
                    var text = TypeConverter.ToInvariantText(val);
                    outRow[col] = ETL_SQL.Engine.Functions.TextCleaningEngine.ApplyRules(text, rules, out var unknownPhone);
                    if (unknownPhone) unknownPhones++;
                }
                else
                {
                    outRow[col] = val;
                }
            }
            await sink.WriteRowAsync(outRow);
        }

        await sink.CompleteAsync();
        if (unknownPhones > 0)
            _logger.Warning("CLEAN could not standardize {Count} PHONE values.", unknownPhones);
    }

    private static bool IsTextColumnType(string? dataType)
    {
        if (string.IsNullOrWhiteSpace(dataType)) return false;
        var upper = dataType.Trim().ToUpperInvariant();
        return upper is "STRING" or "VARCHAR" or "NVARCHAR" or "CHAR" or "NCHAR" or "TEXT" or "CLOB"
            || upper.StartsWith("VARCHAR(", StringComparison.Ordinal)
            || upper.StartsWith("NVARCHAR(", StringComparison.Ordinal)
            || upper.StartsWith("CHAR(", StringComparison.Ordinal)
            || upper.StartsWith("NCHAR(", StringComparison.Ordinal);
    }

    private async Task ExecuteBin(TransformStatement stmt, IExecutionContext context)
    {
        var algoName = stmt.Algorithm.ToUpperInvariant();
        ValidateAllowedOptions(stmt, algoName,
            "VALUE_COL", "BINS", "METHOD", "THRESHOLDS", "BY_GROUP", "BIN_START_COL", "BIN_END_COL", "BIN_LABEL_COL");

        var valueCol = GetStringOption(stmt.Options, "VALUE_COL", algoName);
        var method = stmt.Options.ContainsKey("METHOD")
            ? GetStringOption(stmt.Options, "METHOD", algoName).Trim().ToUpperInvariant()
            : "EQUAL_WIDTH";
        if (method is not ("EQUAL_WIDTH" or "QUANTILE" or "THRESHOLDS"))
            throw new ExecutionException($"{algoName} METHOD must be EQUAL_WIDTH, QUANTILE, or THRESHOLDS, got '{method}'.");

        var startCol = stmt.Options.ContainsKey("BIN_START_COL") ? GetStringOption(stmt.Options, "BIN_START_COL", algoName) : "bin_start";
        var endCol = stmt.Options.ContainsKey("BIN_END_COL") ? GetStringOption(stmt.Options, "BIN_END_COL", algoName) : "bin_end";
        var labelCol = stmt.Options.ContainsKey("BIN_LABEL_COL") ? GetStringOption(stmt.Options, "BIN_LABEL_COL", algoName) : "bin_label";
        var groupCols = GetOptionalColumnList(stmt.Options, "BY_GROUP");

        int binCount = 5;
        List<decimal>? customThresholds = null;
        if (method == "THRESHOLDS")
        {
            var rawSpec = stmt.Options.ContainsKey("THRESHOLDS")
                ? GetStringOption(stmt.Options, "THRESHOLDS", algoName)
                : stmt.Options.ContainsKey("BINS")
                    ? GetStringOption(stmt.Options, "BINS", algoName)
                    : throw new ExecutionException($"{algoName} with METHOD = 'THRESHOLDS' requires THRESHOLDS or BINS option.");
            customThresholds = ParseThresholds(rawSpec, algoName);
        }
        else if (stmt.Options.ContainsKey("BINS"))
        {
            binCount = await EvaluateIntOption(stmt.Options, "BINS", algoName, 5, context);
            if (binCount < 1)
                throw new ExecutionException($"{algoName} BINS must be a positive integer, got {binCount}.");
        }

        using var staged = await StageSourceRows(stmt, context, algoName);
        ValidateColumnsExist(staged.SourceName, staged.Columns, algoName,
            ("VALUE_COL", [valueCol]),
            ("BY_GROUP", groupCols));
        // Fail on a non-numeric VALUE_COL before the sink truncates the target, not mid-write.
        ValidateNumericColumn(staged.Rows, valueCol, algoName);

        var targetColumnDefs = CopySourceSchemaDefinitions(staged.Columns, staged.SourceSchema);
        AddOrUpdateColumnDef(targetColumnDefs, startCol, "DECIMAL", isNullable: true);
        AddOrUpdateColumnDef(targetColumnDefs, endCol, "DECIMAL", isNullable: true);
        AddOrUpdateColumnDef(targetColumnDefs, labelCol, "VARCHAR", isNullable: true);

        RefuseToOverwriteSourceColumns(stmt, staged.Columns);
        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, algoName, targetColumnDefs, staged.Baseline, _logger);

        var groups = groupCols.Count > 0
            ? staged.Rows.GroupBy(r => BuildGroupKey(r, groupCols, context.CaseSensitiveComparison)).Select(g => g.ToList()).ToList()
            : staged.Rows.Count > 0 ? new List<List<Row>> { staged.Rows } : new List<List<Row>>();

        foreach (var groupRows in groups)
        {
            var nonNulls = new List<decimal>();
            foreach (var r in groupRows)
            {
                if (TryGetNumericDecimal(GetValue(r[valueCol]), algoName, valueCol, out var d))
                    nonNulls.Add(d);
            }

            List<decimal>? edges = null;
            if (method == "THRESHOLDS")
            {
                edges = customThresholds;
            }
            else if (nonNulls.Count > 0)
            {
                nonNulls.Sort();
                edges = method == "EQUAL_WIDTH"
                    ? BuildEqualWidthEdges(nonNulls[0], nonNulls[^1], binCount)
                    : BuildQuantileEdges(nonNulls, binCount);
            }

            foreach (var row in groupRows)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var outRow = new Row(sink.Schema);
                foreach (var col in staged.Columns)
                    outRow[col] = GetValue(row[col]);

                var raw = GetValue(row[valueCol]);
                if (edges == null || !TryGetNumericDecimal(raw, algoName, valueCol, out var val))
                {
                    outRow[startCol] = null;
                    outRow[endCol] = null;
                    outRow[labelCol] = null;
                }
                else
                {
                    var (bStart, bEnd, bLabel) = AssignBin(val, edges, method == "THRESHOLDS");
                    outRow[startCol] = bStart;
                    outRow[endCol] = bEnd;
                    outRow[labelCol] = bLabel;
                }
                await sink.WriteRowAsync(outRow);
            }
        }

        await sink.CompleteAsync();
    }

    private async Task ExecuteOutliers(TransformStatement stmt, IExecutionContext context)
    {
        const string algoName = "OUTLIERS";
        ValidateAllowedOptions(stmt, algoName,
            "VALUE_COL", "METHOD", "ACTION", "THRESHOLD", "LOWER_PCT", "UPPER_PCT", "FLAG_COL", "BY_GROUP");

        var valueCol = GetStringOption(stmt.Options, "VALUE_COL", algoName);
        var method = stmt.Options.ContainsKey("METHOD")
            ? GetStringOption(stmt.Options, "METHOD", algoName).Trim().ToUpperInvariant()
            : "IQR";
        if (method is not ("IQR" or "Z_SCORE" or "PERCENTILE"))
            throw new ExecutionException($"{algoName} METHOD must be IQR, Z_SCORE, or PERCENTILE, got '{method}'.");

        var action = stmt.Options.ContainsKey("ACTION")
            ? GetStringOption(stmt.Options, "ACTION", algoName).Trim().ToUpperInvariant()
            : "CLIP";
        if (action is not ("CLIP" or "FLAG" or "FILTER" or "NULL"))
            throw new ExecutionException($"{algoName} ACTION must be CLIP, FLAG, FILTER, or NULL, got '{action}'.");

        var flagCol = stmt.Options.ContainsKey("FLAG_COL")
            ? GetStringOption(stmt.Options, "FLAG_COL", algoName)
            : $"{valueCol}_is_outlier";
        var groupCols = GetOptionalColumnList(stmt.Options, "BY_GROUP");

        double defaultThreshold = method switch
        {
            "IQR" => 1.5,
            "Z_SCORE" => 3.0,
            _ => 5.0
        };
        double threshold = stmt.Options.ContainsKey("THRESHOLD")
            ? await EvaluateDoubleOption(stmt.Options, "THRESHOLD", algoName, defaultThreshold, context)
            : defaultThreshold;
        if (threshold <= 0)
            throw new ExecutionException($"{algoName} THRESHOLD must be positive, got {threshold}.");

        if (method != "PERCENTILE")
        {
            foreach (var option in new[] { "LOWER_PCT", "UPPER_PCT" })
                if (stmt.Options.ContainsKey(option))
                    _logger.Warning("OUTLIERS {Option} has no effect with METHOD {Method}.", option, method);
        }

        double lowerPct = stmt.Options.ContainsKey("LOWER_PCT")
            ? await EvaluateDoubleOption(stmt.Options, "LOWER_PCT", algoName, threshold, context)
            : threshold;
        double upperPct = stmt.Options.ContainsKey("UPPER_PCT")
            ? await EvaluateDoubleOption(stmt.Options, "UPPER_PCT", algoName, 100.0 - lowerPct, context)
            : 100.0 - lowerPct;
        if (method == "PERCENTILE" && (lowerPct < 0 || upperPct > 100 || lowerPct >= upperPct))
            throw new ExecutionException($"{algoName} PERCENTILE requires 0 <= LOWER_PCT < UPPER_PCT <= 100, got [{lowerPct}, {upperPct}].");

        using var staged = await StageSourceRows(stmt, context, algoName);
        ValidateColumnsExist(staged.SourceName, staged.Columns, algoName,
            ("VALUE_COL", [valueCol]),
            ("BY_GROUP", groupCols));
        // Fail on a non-numeric VALUE_COL before the sink truncates the target, not mid-write.
        ValidateNumericColumn(staged.Rows, valueCol, algoName);

        var targetColumnDefs = CopySourceSchemaDefinitions(staged.Columns, staged.SourceSchema);
        if (action == "FLAG")
        {
            AddOrUpdateColumnDef(targetColumnDefs, flagCol, "INT", isNullable: true);
        }
        else if (action == "CLIP")
        {
            var existing = targetColumnDefs.FindIndex(c => c.ColumnName.Equals(valueCol, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0 && IsIntegralDataType(targetColumnDefs[existing].DataType))
                targetColumnDefs[existing] = new ColumnDefinition(targetColumnDefs[existing].ColumnName, "DECIMAL", isIdentity: false) { IsNullable = targetColumnDefs[existing].IsNullable };
        }
        else if (action == "NULL")
        {
            // ACTION = NULL writes NULL into VALUE_COL, so it must accept NULL even if the source did not.
            var existing = targetColumnDefs.FindIndex(c => c.ColumnName.Equals(valueCol, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0 && !targetColumnDefs[existing].IsNullable)
                targetColumnDefs[existing].IsNullable = true;
        }

        RefuseToOverwriteSourceColumns(stmt, staged.Columns);
        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, algoName, targetColumnDefs, staged.Baseline, _logger);

        var groups = groupCols.Count > 0
            ? staged.Rows.GroupBy(r => BuildGroupKey(r, groupCols, context.CaseSensitiveComparison)).Select(g => g.ToList()).ToList()
            : staged.Rows.Count > 0 ? new List<List<Row>> { staged.Rows } : new List<List<Row>>();

        foreach (var groupRows in groups)
        {
            var nonNulls = new List<double>();
            foreach (var r in groupRows)
            {
                if (TryGetNumericDecimal(GetValue(r[valueCol]), algoName, valueCol, out var d))
                    nonNulls.Add((double)d);
            }

            double? lowBound = null;
            double? highBound = null;
            if (nonNulls.Count > 0)
            {
                nonNulls.Sort();
                if (method == "IQR")
                {
                    var q1 = ComputePercentile(nonNulls, 0.25);
                    var q3 = ComputePercentile(nonNulls, 0.75);
                    var iqr = q3 - q1;
                    lowBound = q1 - threshold * iqr;
                    highBound = q3 + threshold * iqr;
                }
                else if (method == "Z_SCORE")
                {
                    var mean = nonNulls.Average();
                    var variance = nonNulls.Sum(x => (x - mean) * (x - mean)) / nonNulls.Count;
                    var std = Math.Sqrt(variance);
                    if (std > 0)
                    {
                        lowBound = mean - threshold * std;
                        highBound = mean + threshold * std;
                    }
                }
                else
                {
                    lowBound = ComputePercentile(nonNulls, lowerPct / 100.0);
                    highBound = ComputePercentile(nonNulls, upperPct / 100.0);
                }
            }

            foreach (var row in groupRows)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var raw = GetValue(row[valueCol]);
                decimal decVal = 0m;
                bool isNull = !TryGetNumericDecimal(raw, algoName, valueCol, out decVal);
                bool isOutlier = !isNull && lowBound.HasValue && highBound.HasValue
                    && ((double)decVal < lowBound.Value || (double)decVal > highBound.Value);

                if (action == "FILTER" && isOutlier)
                    continue;

                var outRow = new Row(sink.Schema);
                foreach (var col in staged.Columns)
                    outRow[col] = GetValue(row[col]);

                if (action == "FLAG")
                {
                    outRow[flagCol] = isNull ? null : (isOutlier ? 1m : 0m);
                }
                else if (action == "NULL" && isOutlier)
                {
                    outRow[valueCol] = null;
                }
                else if (action == "CLIP" && isOutlier && lowBound.HasValue && highBound.HasValue)
                {
                    var clipped = (double)decVal < lowBound.Value ? lowBound.Value : highBound.Value;
                    outRow[valueCol] = Convert.ToDecimal(Math.Round(clipped, 10), CultureInfo.InvariantCulture);
                }

                await sink.WriteRowAsync(outRow);
            }
        }

        await sink.CompleteAsync();
    }

    private static async Task<double> EvaluateDoubleOption(
        Dictionary<string, Expression> options,
        string key,
        string algorithm,
        double defaultValue,
        IExecutionContext context)
    {
        if (!options.TryGetValue(key, out var expr))
            return defaultValue;

        var raw = GetValue(await context.EvaluationContext.EvaluateOperand(expr, Row.Empty));
        if (raw == null)
            throw new ExecutionException($"{algorithm} {key} cannot be NULL.");

        try
        {
            return Convert.ToDouble(raw, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            throw new ExecutionException($"{algorithm} {key} value '{TypeConverter.MessageText(raw)}' must be a number.", ex);
        }
    }

    private static void AddOrUpdateColumnDef(List<ColumnDefinition> defs, string name, string dataType, bool isNullable)
    {
        var idx = defs.FindIndex(c => c.ColumnName.Equals(name, StringComparison.OrdinalIgnoreCase));
        var def = new ColumnDefinition(name, dataType, isIdentity: false) { IsNullable = isNullable };
        if (idx >= 0) defs[idx] = def;
        else defs.Add(def);
    }

    private static bool IsIntegralDataType(string? dataType)
    {
        if (string.IsNullOrWhiteSpace(dataType)) return false;
        var u = dataType.Trim().ToUpperInvariant();
        return u is "INT" or "INTEGER" or "BIGINT" or "SMALLINT" or "TINYINT";
    }

    private static void ValidateNumericColumn(List<Row> rows, string column, string algorithm)
    {
        foreach (var row in rows)
            TryGetNumericDecimal(GetValue(row[column]), algorithm, column, out _);
    }

    // NULL is "no value" (false); any other value must be numeric. A non-numeric value fails the
    // statement like the other algorithms' ToDecimal, instead of silently becoming NULL.
    private static bool TryGetNumericDecimal(object? val, string algorithm, string column, out decimal result)
    {
        result = 0m;
        if (val == null) return false;
        if (val is double dbl && !double.IsFinite(dbl) || val is float flt && !float.IsFinite(flt))
            throw new ExecutionException($"{algorithm} column '{column}' has a value that is not a finite number.");
        result = ToDecimal(val, algorithm, column);
        return true;
    }

    private static List<decimal> ParseThresholds(string rawSpec, string algoName)
    {
        var parts = rawSpec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
            throw new ExecutionException($"{algoName} THRESHOLDS requires at least two comma-separated numeric bounds.");

        var edges = new List<decimal>(parts.Length);
        foreach (var part in parts)
        {
            if (!decimal.TryParse(part, NumberStyles.Any, CultureInfo.InvariantCulture, out var val))
                throw new ExecutionException($"{algoName} THRESHOLDS contains non-numeric bound '{part}'.");
            if (edges.Count > 0 && val <= edges[^1])
                throw new ExecutionException($"{algoName} THRESHOLDS must be strictly ascending.");
            edges.Add(val);
        }
        return edges;
    }

    private static List<decimal> BuildEqualWidthEdges(decimal min, decimal max, int bins)
    {
        if (min == max) return [min, max];
        var edges = new List<decimal>(bins + 1);
        decimal width = (max - min) / bins;
        for (int i = 0; i < bins; i++)
            edges.Add(min + i * width);
        edges.Add(max);
        return edges;
    }

    private static List<decimal> BuildQuantileEdges(List<decimal> sorted, int bins)
    {
        var doubles = sorted.Select(d => (double)d).ToList();
        var edges = new List<decimal>(bins + 1);
        for (int i = 0; i <= bins; i++)
        {
            var q = ComputePercentile(doubles, (double)i / bins);
            edges.Add(Convert.ToDecimal(Math.Round(q, 10), CultureInfo.InvariantCulture));
        }
        return edges;
    }

    private static double ComputePercentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        if (sorted.Count == 1) return sorted[0];
        var clamped = Math.Clamp(p, 0.0, 1.0);
        var pos = clamped * (sorted.Count - 1);
        int lo = (int)Math.Floor(pos);
        int hi = (int)Math.Ceiling(pos);
        if (lo == hi) return sorted[lo];
        return sorted[lo] + (pos - lo) * (sorted[hi] - sorted[lo]);
    }

    private static (decimal? Start, decimal? End, string Label) AssignBin(decimal value, List<decimal> edges, bool openEnds)
    {
        if (openEnds && value < edges[0])
            return (null, edges[0], $"< {FormatBinEdge(edges[0])}");
        if (openEnds && value > edges[^1])
            return (edges[^1], null, $"> {FormatBinEdge(edges[^1])}");

        int lastBin = edges.Count - 2;
        for (int i = 0; i <= lastBin; i++)
        {
            bool inBin = i == lastBin
                ? value <= edges[i + 1]
                : value < edges[i + 1];
            if (inBin)
            {
                var close = i == lastBin ? "]" : ")";
                return (edges[i], edges[i + 1], $"[{FormatBinEdge(edges[i])}, {FormatBinEdge(edges[i + 1])}{close}");
            }
        }

        return (edges[lastBin], edges[^1], $"[{FormatBinEdge(edges[lastBin])}, {FormatBinEdge(edges[^1])}]");
    }

    private static string FormatBinEdge(decimal d) =>
        (d / 1.00000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);

    private async Task ExecuteImpute(TransformStatement stmt, IExecutionContext context)
    {
        const string algoName = "IMPUTE";
        ValidateAllowedOptions(stmt, algoName, "COLS", "VALUE_COLS", "VALUE_COL", "METHOD", "VALUE", "BY_GROUP");

        var cols = GetOptionalColumnList(stmt.Options, "COLS");
        if (cols.Count == 0) cols = GetOptionalColumnList(stmt.Options, "VALUE_COLS");
        if (cols.Count == 0 && stmt.Options.ContainsKey("VALUE_COL"))
            cols = [GetStringOption(stmt.Options, "VALUE_COL", algoName)];
        if (cols.Count == 0)
            throw new ExecutionException($"{algoName} requires COLS (or VALUE_COLS / VALUE_COL) specifying at least one column.");

        var method = stmt.Options.ContainsKey("METHOD")
            ? GetStringOption(stmt.Options, "METHOD", algoName).Trim().ToUpperInvariant()
            : "MEAN";
        if (method is not ("MEAN" or "MEDIAN" or "MODE" or "CONSTANT"))
            throw new ExecutionException($"{algoName} METHOD must be MEAN, MEDIAN, MODE, or CONSTANT, got '{method}'.");

        object? constantValue = null;
        if (method != "CONSTANT" && stmt.Options.ContainsKey("VALUE"))
            _logger.Warning("IMPUTE VALUE has no effect with METHOD {Method}.", method);
        if (method == "CONSTANT")
        {
            if (!stmt.Options.TryGetValue("VALUE", out var valExpr))
                throw new ExecutionException($"{algoName} with METHOD = 'CONSTANT' requires VALUE option.");
            constantValue = GetValue(await context.EvaluationContext.EvaluateOperand(valExpr, Row.Empty));
        }

        var groupCols = GetOptionalColumnList(stmt.Options, "BY_GROUP");

        using var staged = await StageSourceRows(stmt, context, algoName);
        ValidateColumnsExist(staged.SourceName, staged.Columns, algoName,
            ("COLS", cols),
            ("BY_GROUP", groupCols));

        if (method is "MEAN" or "MEDIAN")
        {
            foreach (var col in cols)
                ValidateNumericColumn(staged.Rows, col, algoName);
        }

        var targetColumnDefs = CopySourceSchemaDefinitions(staged.Columns, staged.SourceSchema);
        if (method is "MEAN" or "MEDIAN")
        {
            foreach (var col in cols)
            {
                var idx = targetColumnDefs.FindIndex(c => c.ColumnName.Equals(col, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0 && IsIntegralDataType(targetColumnDefs[idx].DataType))
                    targetColumnDefs[idx] = new ColumnDefinition(targetColumnDefs[idx].ColumnName, "DECIMAL", false) { IsNullable = true };
            }
        }

        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, algoName, targetColumnDefs, staged.Baseline, _logger);

        var groups = groupCols.Count > 0
            ? staged.Rows.GroupBy(r => BuildGroupKey(r, groupCols, context.CaseSensitiveComparison)).Select(g => g.ToList()).ToList()
            : staged.Rows.Count > 0 ? new List<List<Row>> { staged.Rows } : new List<List<Row>>();

        foreach (var groupRows in groups)
        {
            var fillValues = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var col in cols)
            {
                fillValues[col] = ComputeImputeFillValue(groupRows, col, method, constantValue, algoName, context.CaseSensitiveComparison);
            }

            foreach (var row in groupRows)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var outRow = new Row(sink.Schema);
                foreach (var col in staged.Columns)
                {
                    var val = GetValue(row[col]);
                    outRow[col] = val == null && fillValues.TryGetValue(col, out var fill) ? fill : val;
                }
                await sink.WriteRowAsync(outRow);
            }
        }

        await sink.CompleteAsync();
    }

    private static object? ComputeImputeFillValue(
        List<Row> groupRows,
        string col,
        string method,
        object? constantValue,
        string algoName,
        bool caseSensitive)
    {
        if (method == "CONSTANT") return constantValue;

        if (method is "MEAN" or "MEDIAN")
        {
            var nums = new List<decimal>();
            foreach (var r in groupRows)
            {
                if (TryGetNumericDecimal(GetValue(r[col]), algoName, col, out var d))
                    nums.Add(d);
            }
            if (nums.Count == 0) return null;
            if (method == "MEAN") return nums.Average();
            nums.Sort();
            int mid = nums.Count / 2;
            return nums.Count % 2 == 1 ? nums[mid] : (nums[mid - 1] + nums[mid]) / 2m;
        }

        // MODE: most frequent non-null value; ties broken by first appearance.
        var counts = new Dictionary<string, (object Value, int Count, int FirstSeen)>(
            caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        int order = 0;
        foreach (var r in groupRows)
        {
            var v = GetValue(r[col]);
            if (v == null) continue;
            var key = v is decimal dec
                ? (dec / 1.00000000000000000000000000000m).ToString(CultureInfo.InvariantCulture)
                : Convert.ToString(v, CultureInfo.InvariantCulture) ?? string.Empty;
            if (counts.TryGetValue(key, out var entry))
                counts[key] = (entry.Value, entry.Count + 1, entry.FirstSeen);
            else
                counts[key] = (v, 1, order++);
        }

        if (counts.Count == 0) return null;
        return counts.Values
            .OrderByDescending(e => e.Count)
            .ThenBy(e => e.FirstSeen)
            .First().Value;
    }

    private async Task ExecuteSplit(TransformStatement stmt, IExecutionContext context)
    {
        var algoName = stmt.Algorithm.ToUpperInvariant();
        ValidateAllowedOptions(stmt, algoName,
            "SOURCE_COL", "MODE", "DELIMITER", "JSON_PATH", "OUTPUT_COL", "PREFIX", "MAX_PARTS", "INDEX_COL", "TRIM", "KEEP_EMPTY");

        var sourceCol = GetStringOption(stmt.Options, "SOURCE_COL", algoName);
        var mode = stmt.Options.ContainsKey("MODE")
            ? GetStringOption(stmt.Options, "MODE", algoName).Trim().ToUpperInvariant()
            : "ROWS";
        if (mode is not ("ROWS" or "COLUMNS"))
            throw new ExecutionException($"{algoName} MODE must be ROWS or COLUMNS, got '{mode}'.");

        var delimiter = stmt.Options.ContainsKey("DELIMITER") ? GetStringOption(stmt.Options, "DELIMITER", algoName) : null;
        var jsonPath = stmt.Options.ContainsKey("JSON_PATH") ? GetStringOption(stmt.Options, "JSON_PATH", algoName) : null;
        if (delimiter == null && jsonPath == null)
            throw new ExecutionException($"{algoName} requires either DELIMITER or JSON_PATH.");
        if (delimiter != null && jsonPath != null)
            throw new ExecutionException($"{algoName} options DELIMITER and JSON_PATH are mutually exclusive.");
        if (delimiter != null && delimiter.Length == 0)
            throw new ExecutionException($"{algoName} DELIMITER cannot be empty.");

        var outputCol = stmt.Options.ContainsKey("OUTPUT_COL") ? GetStringOption(stmt.Options, "OUTPUT_COL", algoName) : null;
        var prefix = stmt.Options.ContainsKey("PREFIX") ? GetStringOption(stmt.Options, "PREFIX", algoName) : null;
        var indexCol = stmt.Options.ContainsKey("INDEX_COL") ? GetStringOption(stmt.Options, "INDEX_COL", algoName) : null;
        int? maxParts = null;
        if (stmt.Options.ContainsKey("MAX_PARTS"))
        {
            var mp = await EvaluateIntOption(stmt.Options, "MAX_PARTS", algoName, 0, context);
            if (mp < 1)
                throw new ExecutionException($"{algoName} MAX_PARTS must be a positive integer, got {mp}.");
            maxParts = mp;
        }

        bool trimParts = stmt.Options.ContainsKey("TRIM") && ParseOnOffOption(stmt.Options, "TRIM", algoName);
        bool keepEmpty = !stmt.Options.ContainsKey("KEEP_EMPTY") || ParseOnOffOption(stmt.Options, "KEEP_EMPTY", algoName);

        using var staged = await StageSourceRows(stmt, context, algoName);
        ValidateColumnsExist(staged.SourceName, staged.Columns, algoName, ("SOURCE_COL", [sourceCol]));

        // Pre-parse all rows before creating the output sink so invalid JSON never truncates the target.
        if (jsonPath != null)
        {
            await ExecuteSplitJson(stmt, context, staged, algoName, sourceCol, mode, jsonPath, outputCol, prefix, maxParts, indexCol, keepEmpty);
        }
        else
        {
            await ExecuteSplitDelimited(stmt, context, staged, algoName, sourceCol, mode, delimiter!, outputCol, prefix, maxParts, indexCol, trimParts, keepEmpty);
        }
    }

    // New SPLIT columns may replace only SOURCE_COL. Any other clash would overwrite a parent column
    // (for example a JSON object's own "Id" replacing the parent key) without a word.
    private static void EnsureSplitColumnsDoNotOverwrite(IReadOnlyList<string> sourceColumns, string sourceCol, IEnumerable<string?> newColumns, string algoName)
    {
        var clashes = newColumns
            .Where(c => !string.IsNullOrEmpty(c) && !c!.Equals(sourceCol, StringComparison.OrdinalIgnoreCase)
                        && sourceColumns.Contains(c, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (clashes.Count > 0)
            throw new ExecutionException(
                $"{algoName} output column(s) {string.Join(", ", clashes.Select(c => $"'{c}'"))} already exist in the source and would be overwritten; " +
                "set PREFIX, OUTPUT_COL or INDEX_COL to a new name.");
    }

    private static bool ParseOnOffOption(Dictionary<string, Expression> options, string key, string algoName)
    {
        var raw = GetStringOption(options, key, algoName).Trim().ToUpperInvariant();
        if (raw is "ON" or "TRUE") return true;
        if (raw is "OFF" or "FALSE") return false;
        throw new ExecutionException($"{algoName} {key} must be ON or OFF, got '{raw}'.");
    }

    private async Task ExecuteSplitDelimited(
        TransformStatement stmt,
        IExecutionContext context,
        StagedTransformSource staged,
        string algoName,
        string sourceCol,
        string mode,
        string delimiter,
        string? outputCol,
        string? prefix,
        int? maxParts,
        string? indexCol,
        bool trimParts,
        bool keepEmpty)
    {
        var parsedRows = new List<(Row Source, List<string>? Parts)>(staged.Rows.Count);
        int observedMax = 0;

        foreach (var row in staged.Rows)
        {
            var raw = GetValue(row[sourceCol]);
            // COMPAT_BREAK: 0.25
            if (raw == null || (mode == "ROWS" && raw is ""))
            {
                parsedRows.Add((row, null));
                continue;
            }

            var text = Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty;
            var split = text.Split(delimiter, StringSplitOptions.None)
                .Select(p => trimParts ? p.Trim() : p)
                .ToList();
            if (split.Count > observedMax) observedMax = split.Count;
            parsedRows.Add((row, split));
        }

        var targetColumnDefs = CopySourceSchemaDefinitions(staged.Columns, staged.SourceSchema);
        if (mode == "ROWS")
        {
            var targetCol = outputCol ?? sourceCol;
            EnsureSplitColumnsDoNotOverwrite(staged.Columns, sourceCol, new[] { targetCol, indexCol }, algoName);
            AddOrUpdateColumnDef(targetColumnDefs, targetCol, "VARCHAR", isNullable: true);
            if (!string.IsNullOrEmpty(indexCol))
                AddOrUpdateColumnDef(targetColumnDefs, indexCol, "INT", isNullable: true);

            await using var sink = await TransformOutputSink.CreateAsync(stmt, context, algoName, targetColumnDefs, staged.Baseline, _logger);
            foreach (var (row, parts) in parsedRows)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (parts == null || parts.Count == 0)
                {
                    if (!keepEmpty) continue;
                    var emptyRow = new Row(sink.Schema);
                    foreach (var col in staged.Columns) emptyRow[col] = GetValue(row[col]);
                    emptyRow[targetCol] = null;
                    if (!string.IsNullOrEmpty(indexCol)) emptyRow[indexCol] = null;
                    await sink.WriteRowAsync(emptyRow);
                    continue;
                }

                for (int i = 0; i < parts.Count; i++)
                {
                    var outRow = new Row(sink.Schema);
                    foreach (var col in staged.Columns) outRow[col] = GetValue(row[col]);
                    outRow[targetCol] = parts[i];
                    if (!string.IsNullOrEmpty(indexCol)) outRow[indexCol] = (decimal)(i + 1);
                    await sink.WriteRowAsync(outRow);
                }
            }
            await sink.CompleteAsync();
        }
        else
        {
            var colPrefix = prefix ?? $"{sourceCol}_";
            int colCount = maxParts ?? Math.Max(1, observedMax);
            for (int i = 1; i <= colCount; i++)
                AddOrUpdateColumnDef(targetColumnDefs, $"{colPrefix}{i}", "VARCHAR", isNullable: true);
            EnsureSplitColumnsDoNotOverwrite(staged.Columns, sourceCol, Enumerable.Range(1, colCount).Select(i => $"{colPrefix}{i}"), algoName);

            await using var sink = await TransformOutputSink.CreateAsync(stmt, context, algoName, targetColumnDefs, staged.Baseline, _logger);
            foreach (var (row, parts) in parsedRows)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var outRow = new Row(sink.Schema);
                foreach (var col in staged.Columns) outRow[col] = GetValue(row[col]);
                for (int i = 0; i < colCount; i++)
                    outRow[$"{colPrefix}{i + 1}"] = parts != null && i < parts.Count ? parts[i] : null;
                // More parts than columns: the last column keeps the rest, delimiter included, so nothing is dropped.
                if (parts != null && parts.Count > colCount)
                    outRow[$"{colPrefix}{colCount}"] = string.Join(delimiter, parts.Skip(colCount - 1));
                await sink.WriteRowAsync(outRow);
            }
            await sink.CompleteAsync();
        }
    }

    private async Task ExecuteSplitJson(
        TransformStatement stmt,
        IExecutionContext context,
        StagedTransformSource staged,
        string algoName,
        string sourceCol,
        string mode,
        string jsonPath,
        string? outputCol,
        string? prefix,
        int? maxParts,
        string? indexCol,
        bool keepEmpty)
    {
        var parsedRows = new List<(Row Source, List<object?>? Elements)>(staged.Rows.Count);
        var objectKeys = new List<string>();
        var seenObjKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasObjects = false;
        bool hasScalars = false;
        int observedMax = 0;

        foreach (var row in staged.Rows)
        {
            var raw = GetValue(row[sourceCol]);
            // COMPAT_BREAK: 0.25
            if (raw == null || (mode == "ROWS" && raw is ""))
            {
                parsedRows.Add((row, null));
                continue;
            }

            var jsonText = Convert.ToString(raw, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(jsonText))
            {
                parsedRows.Add((row, null));
                continue;
            }

            System.Text.Json.JsonDocument doc;
            try
            {
                doc = System.Text.Json.JsonDocument.Parse(jsonText);
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new ExecutionException($"{algoName} invalid JSON in column '{sourceCol}': {ex.Message}", ex);
            }

            using (doc)
            {
                if (!TryNavigateJsonPath(doc.RootElement, jsonPath, out var target) || target.ValueKind == System.Text.Json.JsonValueKind.Null)
                {
                    parsedRows.Add((row, null));
                    continue;
                }

                if (target.ValueKind != System.Text.Json.JsonValueKind.Array)
                {
                    throw new ExecutionException($"{algoName} JSON_PATH '{jsonPath}' in column '{sourceCol}' resolved to {target.ValueKind}, expected a JSON array.");
                }

                var elements = new List<object?>(target.GetArrayLength());
                foreach (var elem in target.EnumerateArray())
                {
                    if (mode == "ROWS" && elem.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        hasObjects = true;
                        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                        foreach (var prop in elem.EnumerateObject())
                        {
                            var colName = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}{prop.Name}";
                            if (seenObjKeys.Add(colName)) objectKeys.Add(colName);
                            dict[colName] = ExtractJsonScalar(prop.Value);
                        }
                        elements.Add(dict);
                    }
                    else
                    {
                        var value = ExtractJsonScalar(elem);
                        hasScalars |= value is not null;
                        elements.Add(value);
                    }
                }

                observedMax = Math.Max(observedMax, elements.Count);
                parsedRows.Add((row, elements));
            }
        }

        var targetColumnDefs = CopySourceSchemaDefinitions(staged.Columns, staged.SourceSchema);
        if (mode == "ROWS")
        {
            // Objects become columns and scalars become one value column; a mix would drop the scalars.
            if (hasObjects && hasScalars)
                throw new ExecutionException(
                    $"{algoName} JSON_PATH '{jsonPath}' in column '{sourceCol}' mixes JSON objects and scalar values; " +
                    "split them with separate statements so no value is dropped.");
            EnsureSplitColumnsDoNotOverwrite(staged.Columns, sourceCol,
                hasObjects ? objectKeys.Append(indexCol) : new[] { outputCol ?? sourceCol, indexCol }, algoName);
            if (hasObjects)
            {
                foreach (var key in objectKeys)
                    AddOrUpdateColumnDef(targetColumnDefs, key, "VARCHAR", isNullable: true);
            }
            else
            {
                var targetCol = outputCol ?? sourceCol;
                AddOrUpdateColumnDef(targetColumnDefs, targetCol, "VARCHAR", isNullable: true);
            }
            if (!string.IsNullOrEmpty(indexCol))
                AddOrUpdateColumnDef(targetColumnDefs, indexCol, "INT", isNullable: true);

            await using var sink = await TransformOutputSink.CreateAsync(stmt, context, algoName, targetColumnDefs, staged.Baseline, _logger);
            var scalarTargetCol = outputCol ?? sourceCol;

            foreach (var (row, elements) in parsedRows)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (elements is not { Count: > 0 })
                {
                    if (!keepEmpty) continue;
                    var emptyRow = new Row(sink.Schema);
                    foreach (var col in staged.Columns) emptyRow[col] = GetValue(row[col]);
                    if (hasObjects)
                    {
                        foreach (var key in objectKeys) emptyRow[key] = null;
                    }
                    else
                    {
                        emptyRow[scalarTargetCol] = null;
                    }
                    if (!string.IsNullOrEmpty(indexCol)) emptyRow[indexCol] = null;
                    await sink.WriteRowAsync(emptyRow);
                    continue;
                }

                for (int i = 0; i < elements.Count; i++)
                {
                    var value = elements[i];
                    if (value is null && !keepEmpty) continue;
                    var outRow = new Row(sink.Schema);
                    foreach (var col in staged.Columns) outRow[col] = GetValue(row[col]);
                    if (hasObjects)
                    {
                        var fields = (Dictionary<string, object?>?)value;
                        foreach (var key in objectKeys)
                            outRow[key] = fields?.GetValueOrDefault(key);
                    }
                    else
                    {
                        outRow[scalarTargetCol] = value;
                    }
                    if (!string.IsNullOrEmpty(indexCol)) outRow[indexCol] = (decimal)(i + 1);
                    await sink.WriteRowAsync(outRow);
                }
            }
            await sink.CompleteAsync();
        }
        else
        {
            var colPrefix = prefix ?? $"{sourceCol}_";
            int colCount = maxParts ?? Math.Max(1, observedMax);
            if (observedMax > colCount)
                throw new ExecutionException(
                    $"{algoName} JSON_PATH '{jsonPath}' has an array with {observedMax} elements but MAX_PARTS is {colCount}; " +
                    "raise MAX_PARTS or use MODE = 'ROWS' so no element is dropped.");
            for (int i = 1; i <= colCount; i++)
                AddOrUpdateColumnDef(targetColumnDefs, $"{colPrefix}{i}", "VARCHAR", isNullable: true);
            EnsureSplitColumnsDoNotOverwrite(staged.Columns, sourceCol, Enumerable.Range(1, colCount).Select(i => $"{colPrefix}{i}"), algoName);

            await using var sink = await TransformOutputSink.CreateAsync(stmt, context, algoName, targetColumnDefs, staged.Baseline, _logger);
            foreach (var (row, elements) in parsedRows)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var outRow = new Row(sink.Schema);
                foreach (var col in staged.Columns) outRow[col] = GetValue(row[col]);
                for (int i = 0; i < colCount; i++)
                    outRow[$"{colPrefix}{i + 1}"] = elements != null && i < elements.Count ? elements[i] : null;
                await sink.WriteRowAsync(outRow);
            }
            await sink.CompleteAsync();
        }
    }

    private static bool TryNavigateJsonPath(System.Text.Json.JsonElement root, string path, out System.Text.Json.JsonElement result)
    {
        var trimmed = path.Trim();
        if (trimmed == "$" || trimmed.Length == 0)
        {
            result = root;
            return true;
        }

        if (trimmed.StartsWith("$.", StringComparison.Ordinal))
            trimmed = trimmed[2..];
        else if (trimmed.StartsWith("$", StringComparison.Ordinal))
            trimmed = trimmed[1..];

        var current = root;
        foreach (var segment in trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (current.ValueKind != System.Text.Json.JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                result = default;
                return false;
            }
        }

        result = current;
        return true;
    }

    private static object? ExtractJsonScalar(System.Text.Json.JsonElement elem) => elem.ValueKind switch
    {
        System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined => null,
        System.Text.Json.JsonValueKind.String => elem.GetString(),
        System.Text.Json.JsonValueKind.Number => elem.TryGetDecimal(out var d) ? d : elem.GetDouble(),
        System.Text.Json.JsonValueKind.True => true,
        System.Text.Json.JsonValueKind.False => false,
        _ => elem.GetRawText()
    };

    private async Task ExecuteMaskPii(TransformStatement stmt, IExecutionContext context)
    {
        const string algoName = "MASK_PII";
        ValidateAllowedOptions(stmt, algoName, "COLS", "VALUE_COLS", "VALUE_COL", "METHOD", "SALT", "MASK_CHAR", "MAX_DAYS", "SEED");

        var cols = GetOptionalColumnList(stmt.Options, "COLS");
        if (cols.Count == 0) cols = GetOptionalColumnList(stmt.Options, "VALUE_COLS");
        if (cols.Count == 0 && stmt.Options.ContainsKey("VALUE_COL"))
            cols = [GetStringOption(stmt.Options, "VALUE_COL", algoName)];
        if (cols.Count == 0)
            throw new ExecutionException($"{algoName} requires COLS specifying at least one column.");

        var method = GetStringOption(stmt.Options, "METHOD", algoName).Trim().ToUpperInvariant();
        if (method is not ("REDACT_EMAIL" or "MASK_LAST_4" or "HASH_SHA256" or "PERTURB_DATE"))
            throw new ExecutionException($"{algoName} METHOD must be REDACT_EMAIL, MASK_LAST_4, HASH_SHA256, or PERTURB_DATE, got '{method}'.");

        string? salt = null;
        if (stmt.Options.TryGetValue("SALT", out var saltExpr))
        {
            var evaluated = GetValue(await context.EvaluationContext.EvaluateValue(saltExpr, Row.Empty, decryptSensitive: true));
            salt = evaluated?.ToString();
        }
        // SSNs, phone numbers and most emails come from a space small enough to hash in full, so an
        // unkeyed SHA-256 is reversible by lookup. Require a secret key.
        // SECRET: and ${ENV} references are resolved only in connection options. Here they would reach
        // the hash as their literal text, a key anyone reading the script knows.
        if (salt != null && (salt.TrimStart().StartsWith("SECRET:", StringComparison.OrdinalIgnoreCase)
                             || salt.TrimStart().StartsWith("${", StringComparison.Ordinal)))
            throw new ExecutionException(
                $"{algoName} SALT is an unresolved secret reference; TRANSFORM options do not resolve SECRET: or ${{ENV}}. " +
                "Pass an ENC: value or a sensitive variable instead.");
        if (method == "HASH_SHA256" && string.IsNullOrEmpty(salt))
            throw new ExecutionException(
                $"{algoName} METHOD = 'HASH_SHA256' requires SALT (a secret key, given as an ENC: value or a sensitive variable): " +
                "without one, hashed SSNs, phone numbers and emails can be reversed by hashing every possible value.");

        char maskChar = '*';
        if (stmt.Options.ContainsKey("MASK_CHAR"))
        {
            var rawChar = GetStringOption(stmt.Options, "MASK_CHAR", algoName);
            if (rawChar.Length != 1)
                throw new ExecutionException($"{algoName} MASK_CHAR must be a single character.");
            maskChar = rawChar[0];
        }

        int maxDays = 15;
        if (stmt.Options.ContainsKey("MAX_DAYS"))
        {
            maxDays = await EvaluateIntOption(stmt.Options, "MAX_DAYS", algoName, 15, context);
            if (maxDays < 1)
                throw new ExecutionException($"{algoName} MAX_DAYS must be a positive integer, got {maxDays}.");
        }

        Random? seededRandom = null;
        if (stmt.Options.ContainsKey("SEED"))
        {
            int seed = await EvaluateIntOption(stmt.Options, "SEED", algoName, 0, context);
            seededRandom = new Random(seed);
        }

        using var staged = await StageSourceRows(stmt, context, algoName);
        ValidateColumnsExist(staged.SourceName, staged.Columns, algoName, ("COLS", cols));

        // Pre-validate dates before opening the sink so a bad row never truncates the target,
        // and never echo raw unmasked PII values in the error message.
        if (method == "PERTURB_DATE")
        {
            foreach (var col in cols)
            {
                foreach (var row in staged.Rows)
                {
                    var raw = GetValue(row[col]);
                    if (raw == null) continue;
                    if (!TryGetDateTime(raw, out _))
                        throw new ExecutionException($"{algoName} PERTURB_DATE could not parse a date value in column '{col}'.");
                }
            }
        }

        var targetCols = new HashSet<string>(cols, StringComparer.OrdinalIgnoreCase);
        var targetColumnDefs = CopySourceSchemaDefinitions(staged.Columns, staged.SourceSchema);
        if (method != "PERTURB_DATE")
        {
            foreach (var col in cols)
                AddOrUpdateColumnDef(targetColumnDefs, col, "VARCHAR", isNullable: true);
        }

        await using var sink = await TransformOutputSink.CreateAsync(stmt, context, algoName, targetColumnDefs, staged.Baseline, _logger);

        foreach (var row in staged.Rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var outRow = new Row(sink.Schema);
            foreach (var col in staged.Columns)
            {
                var raw = GetValue(row[col]);
                if (raw == null || !targetCols.Contains(col))
                {
                    outRow[col] = raw;
                    continue;
                }

                outRow[col] = method switch
                {
                    "REDACT_EMAIL" => RedactEmailValue(TypeConverter.ToInvariantText(raw) ?? string.Empty, maskChar),
                    "MASK_LAST_4" => MaskLast4Value(TypeConverter.ToInvariantText(raw) ?? string.Empty, maskChar),
                    "HASH_SHA256" => HashSha256Value(TypeConverter.ToInvariantText(raw) ?? string.Empty, salt),
                    "PERTURB_DATE" => PerturbDateValue(raw, maxDays, seededRandom, col),
                    _ => throw new ExecutionException($"{algoName} unsupported method '{method}'.")
                };
            }
            await sink.WriteRowAsync(outRow);
        }

        await sink.CompleteAsync();
    }

    private static string RedactEmailValue(string text, char maskChar)
    {
        var trimmed = text.Trim();
        // With two of them, the text between is no part of the domain (#586).
        var atIdx = trimmed.LastIndexOf('@');
        var mask = new string(maskChar, 3);
        if (atIdx <= 0 || atIdx == trimmed.Length - 1)
            return mask;

        var domain = trimmed[(atIdx + 1)..];
        return $"{trimmed[0]}{mask}@{domain}";
    }

    private static string MaskLast4Value(string text, char maskChar)
    {
        if (text.Length <= 4)
            return new string(maskChar, Math.Max(4, text.Length));
        return new string(maskChar, text.Length - 4) + text[^4..];
    }

    // HMAC-SHA256 keyed by SALT: the same value and key always give the same token (joins still work
    // across tables), and without the key the token cannot be recomputed from a guessed value.
    private static string HashSha256Value(string text, string? salt)
    {
        var key = System.Text.Encoding.UTF8.GetBytes(salt ?? string.Empty);
        var bytes = System.Security.Cryptography.HMACSHA256.HashData(key, System.Text.Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static object PerturbDateValue(object raw, int maxDays, Random? seededRandom, string col)
    {
        if (!TryGetDateTime(raw, out var dt))
            throw new ExecutionException($"MASK_PII PERTURB_DATE could not parse a date value in column '{col}'.");

        int offset = seededRandom != null
            ? seededRandom.Next(-maxDays, maxDays + 1)
            : System.Security.Cryptography.RandomNumberGenerator.GetInt32(-maxDays, maxDays + 1);
        if (offset == 0) offset = 1;

        var shifted = dt.AddDays(offset);
        return raw is DateOnly ? DateOnly.FromDateTime(shifted) : shifted;
    }

    private async Task ExecuteScd2(TransformStatement stmt, IExecutionContext context)
    {
        const string algoName = "SCD2";
        ValidateAllowedOptions(stmt, algoName,
            "KEY_COLS", "TRACK_COLS", "EFFECTIVE_DATE", "EFFECTIVE_FROM_COL", "EFFECTIVE_TO_COL", "IS_CURRENT_COL");

        if (stmt.SourceTable == null)
            throw new ExecutionException($"{algoName} requires a FROM <source_table> distinct from target '{stmt.TargetTable.TableName}'.");
        if (string.Equals(stmt.SourceTable.TableName, stmt.TargetTable.TableName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(stmt.SourceTable.ConnectionName, stmt.TargetTable.ConnectionName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ExecutionException($"{algoName} FROM source table must be distinct from target table '{stmt.TargetTable.TableName}'.");
        }

        foreach (var option in new[] { "KEY_COLS", "TRACK_COLS" })
        {
            if (stmt.Options.TryGetValue(option, out var value) && value is not (LiteralExpression { Value: string } or IdentifierExpression))
                throw new ExecutionException($"{algoName} {option} must be a string literal or identifier.", null, stmt.Line, stmt.Column);
        }

        var keyCols = GetOptionalColumnList(stmt.Options, "KEY_COLS");
        if (keyCols.Count == 0)
            throw new ExecutionException($"{algoName} requires KEY_COLS specifying at least one business key column.");

        var trackCols = GetOptionalColumnList(stmt.Options, "TRACK_COLS");
        if (trackCols.Count == 0)
            throw new ExecutionException($"{algoName} requires TRACK_COLS specifying at least one tracked attribute column.");

        var fromCol = stmt.Options.ContainsKey("EFFECTIVE_FROM_COL") ? GetStringOption(stmt.Options, "EFFECTIVE_FROM_COL", algoName) : "effective_from";
        var toCol = stmt.Options.ContainsKey("EFFECTIVE_TO_COL") ? GetStringOption(stmt.Options, "EFFECTIVE_TO_COL", algoName) : "effective_to";
        var curCol = stmt.Options.ContainsKey("IS_CURRENT_COL") ? GetStringOption(stmt.Options, "IS_CURRENT_COL", algoName) : "is_current";

        DateTime effectiveDate = DateTime.UtcNow.Date;
        if (stmt.Options.TryGetValue("EFFECTIVE_DATE", out var effExpr))
        {
            var rawDate = GetValue(await context.EvaluationContext.EvaluateOperand(effExpr, Row.Empty));
            if (rawDate == null || !TryGetDateTime(rawDate, out var parsedDate))
                throw new ExecutionException($"{algoName} EFFECTIVE_DATE could not be converted to a date.");
            effectiveDate = parsedDate;
        }

        using var stagedSource = await StageSourceRows(stmt, context, algoName);
        ValidateColumnsExist(stagedSource.SourceName, stagedSource.Columns, algoName,
            ("KEY_COLS", keyCols),
            ("TRACK_COLS", trackCols));

        // Read existing target history (if target already exists) before creating the sink so WHAT_IF is non-mutating.
        var existingRows = new List<Row>();
        var targetExists = stmt.TargetTable.TableName.StartsWith("#", StringComparison.Ordinal)
            ? context.Connections.ContainsKey(stmt.TargetTable.TableName)
            : await context.ResolveReadSourceAsync(stmt.TargetTable) != null;

        IDataSource? existingTarget = null;
        RewriteBaseline? baseline = null;
        if (targetExists)
        {
            existingTarget = await context.ResolveReadSourceAsync(stmt.TargetTable);
            if (existingTarget != null)
            {
                var batches = existingTarget.ReadBatches(context.EffectiveBatchSize, context.CancellationToken);
                baseline = RememberRows(existingTarget, ref batches, context);
                await foreach (var batch in batches)
                {
                    foreach (var r in batch.Rows)
                        existingRows.Add(r.Clone());
                }
            }
        }

        var historyNames = new[] { fromCol, toCol, curCol };
        var targetColumnDefs = await BuildScd2ColumnsAsync(
            stmt, context, stagedSource, existingTarget, existingRows.Count > 0, historyNames);
        (fromCol, toCol, curCol) = (historyNames[0], historyNames[1], historyNames[2]);
        var businessCols = targetColumnDefs.Select(c => c.ColumnName)
            .Where(c => !new[] { fromCol, toCol, curCol }.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();

        // COMPAT_BREAK: 0.24.0 — the time was dropped without a message (#568).
        if (effectiveDate.TimeOfDay != TimeSpan.Zero &&
            targetColumnDefs.FirstOrDefault(c => IsScd2DateColumn(c, fromCol) || IsScd2DateColumn(c, toCol)) is { } dateOnly)
        {
            throw new ExecutionException(
                $"{algoName} EFFECTIVE_DATE has a time, but column '{dateOnly.ColumnName}' has the type {dateOnly.DataType} and would lose it. " +
                "Use CAST(... AS DATE), or a target column that holds a date and a time.", null, stmt.Line, stmt.Column);
        }

        // Verify incoming snapshot has unique business keys before touching the target.
        var incomingByKey = new Dictionary<string, Row>(StringComparer.Ordinal);
        HashSet<string>? duplicateKeys = null;
        var incomingOrder = new List<string>(stagedSource.Rows.Count);
        var convertsHere = existingTarget != null && DestinationReplacement.IsTempTable(existingTarget);
        foreach (var srcRow in stagedSource.Rows)
        {
            // The dimension stores the converted value, so that is the one to compare. Otherwise a value that the
            // conversion rounds would look changed on every load.
            if (convertsHere) ConvertScd2Row(srcRow, targetColumnDefs, stmt);
            var key = BuildGroupKey(srcRow, keyCols, context.CaseSensitiveComparison);
            if (incomingByKey.TryAdd(key, srcRow))
                incomingOrder.Add(key);
            else
                (duplicateKeys ??= new(StringComparer.Ordinal)).Add(key);
        }

        // COMPAT_BREAK: 0.25
        if (duplicateKeys != null)
            throw new ExecutionException(
                $"{algoName} incoming source '{stagedSource.SourceName}' contains more than one row for a key ({string.Join(", ", keyCols)}). " +
                $"Found {duplicateKeys.Count} duplicate {(duplicateKeys.Count == 1 ? "key" : "keys")}.",
                null, stmt.Line, stmt.Column);

        // The latest date that each key of the snapshot has in the history. A new version may not start before it.
        var historyEnds = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var currentKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var existing in existingRows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var key = BuildGroupKey(existing, keyCols, context.CaseSensitiveComparison);
            var isCurrent = IsScd2CurrentRow(existing, curCol);
            // COMPAT_BREAK: 0.24.0 — one source row added a version for every open row (#569).
            if (isCurrent && !currentKeys.Add(key))
                throw new ExecutionException(
                    $"{algoName} target '{stmt.TargetTable.TableName}' has more than one current row for a key ({string.Join(", ", keyCols)}). " +
                    $"Nothing was changed. Keep one row per key with {curCol} = 1, then run the load again.", null, stmt.Line, stmt.Column);
            if (!incomingByKey.ContainsKey(key)) continue;
            // The end of a current row is open, or a far date that stands for open.
            foreach (var column in isCurrent ? new[] { fromCol } : [fromCol, toCol])
            {
                if (existing.TryGetValue(column, out var raw) && TryGetDateTime(raw, out var date) &&
                    (!historyEnds.TryGetValue(key, out var latest) || date > latest))
                    historyEnds[key] = date;
            }
        }

        // The target is the only copy of the dimension's history, so compute every output row before the sink opens:
        // a comparison or conversion error then leaves the existing history untouched.
        var output = new List<Dictionary<string, object?>>(existingRows.Count + incomingOrder.Count);
        var matchedKeys = new HashSet<string>(StringComparer.Ordinal);

        Dictionary<string, object?> OpenVersion(string key)
        {
            var incoming = incomingByKey[key];
            // COMPAT_BREAK: 0.24.0 — a late date wrote versions that end before they start, or overlap (#568).
            if (historyEnds.TryGetValue(key, out var latest) && effectiveDate < latest)
                throw new ExecutionException(
                    $"{algoName} EFFECTIVE_DATE {DescribeScd2Date(effectiveDate)} is before " +
                    $"the latest date in the history of a changed key ({string.Join(", ", keyCols)}). Nothing was changed. " +
                    "Load snapshots in the order of their dates.", null, stmt.Line, stmt.Column);
            return BuildNewScd2Row(incoming, businessCols, fromCol, toCol, curCol, effectiveDate);
        }

        // COMPAT_BREAK: 0.25 — count the versions this load closes and opens.
        long closedVersions = 0;
        foreach (var existing in existingRows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var row = CopyScd2Row(existing, businessCols, fromCol, toCol, curCol);
            output.Add(row);
            if (!IsScd2CurrentRow(existing, curCol)) continue;

            var key = BuildGroupKey(existing, keyCols, context.CaseSensitiveComparison);
            if (!incomingByKey.TryGetValue(key, out var incoming)) continue;

            matchedKeys.Add(key);
            if (trackCols.All(tc => CompareValues(GetValue(existing[tc]), GetValue(incoming[tc]), context.CaseSensitiveComparison) == 0)) continue;

            row[toCol] = effectiveDate;
            row[curCol] = 0m;
            closedVersions++;
            output.Add(OpenVersion(key));
        }

        // Brand-new keys from the incoming snapshot.
        foreach (var key in incomingOrder)
        {
            if (!matchedKeys.Contains(key)) output.Add(OpenVersion(key));
        }

        await using var sink = await TransformOutputSink.CreateAsync(
            stmt, context, algoName, targetColumnDefs, baseline, _logger, refusesInvalidRows: true);
        foreach (var values in output)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var outRow = new Row(sink.Schema);
            foreach (var (col, value) in values)
                outRow[col] = value;
            await sink.WriteRowAsync(outRow);
        }

        await sink.CompleteAsync(closedVersions + output.Count - existingRows.Count);
    }

    /// <summary>
    /// The columns of the dimension after the load. An existing dimension keeps its own names and types: the snapshot's
    /// types may be narrower, and converting the history to them would lose data for good (#567).
    /// </summary>
    private static async Task<List<ColumnDefinition>> BuildScd2ColumnsAsync(
        TransformStatement stmt, IExecutionContext context, StagedTransformSource source, IDataSource? target, bool hasHistory, string[] scdCols)
    {
        var columns = new List<ColumnDefinition>();
        if (target != null)
        {
            var names = (await target.GetColumnsAsync(context.CancellationToken)).ToList();
            bool InTarget(string name) => names.Contains(name, StringComparer.OrdinalIgnoreCase);

            if (!stmt.Options.ContainsKey("EFFECTIVE_FROM_COL") && !stmt.Options.ContainsKey("EFFECTIVE_TO_COL") &&
                !stmt.Options.ContainsKey("IS_CURRENT_COL"))
            {
                string[] legacy = ["EffectiveFrom", "EffectiveTo", "IsCurrent"];
                if (legacy.Any(InTarget) && !legacy.Where(InTarget).All(c => source.Columns.Contains(c, StringComparer.OrdinalIgnoreCase)))
                {
                    if (scdCols.Any(InTarget) || legacy.Any(c => source.Columns.Contains(c, StringComparer.OrdinalIgnoreCase) ||
                        names.Count(n => n.Equals(c, StringComparison.OrdinalIgnoreCase)) != 1))
                        throw new ExecutionException("SCD2 history names are ambiguous. Set EFFECTIVE_FROM_COL, EFFECTIVE_TO_COL and IS_CURRENT_COL.", null, stmt.Line, stmt.Column);
                    for (int i = 0; i < legacy.Length; i++)
                        scdCols[i] = names.Single(n => n.Equals(legacy[i], StringComparison.OrdinalIgnoreCase));
                }
            }

            // Refuse a target column that this rewrite would drop, for example a surrogate key.
            var dropped = names.Where(c => !source.Columns.Concat(scdCols).Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
            var missing = scdCols.Where(c => !InTarget(c)).ToList();
            if (missing.Count > 0 && hasHistory)
                throw new ExecutionException(
                    $"SCD2 target '{stmt.TargetTable.TableName}' has rows, but no column {string.Join(", ", missing.Select(c => $"'{c}'"))}. " +
                    "If its columns have other names, set EFFECTIVE_FROM_COL, EFFECTIVE_TO_COL and IS_CURRENT_COL.", null, stmt.Line, stmt.Column);
            if (dropped.Count > 0)
                throw new ExecutionException(
                    $"SCD2 target '{stmt.TargetTable.TableName}' has column(s) {string.Join(", ", dropped.Select(c => $"'{c}'"))} " +
                    $"that are not in source '{source.SourceName}'; rewriting the dimension would drop them. " +
                    "Add them to the source, or write the history to a new target.", null, stmt.Line, stmt.Column);
            if (target is IDatabaseSource && source.Columns.Concat(scdCols).FirstOrDefault(c => !InTarget(c)) is { } unknown)
                throw new ExecutionException(
                    $"SCD2 target '{stmt.TargetTable.TableName}' has no column '{unknown}'. Add it to the table, or leave it out of source '{source.SourceName}'.",
                    null, stmt.Line, stmt.Column);

            columns.AddRange(CopySourceSchemaDefinitions(names, await ResolveSourceSchemaAsync(target, stmt.TargetTable, context)));
        }

        bool IsNew(string name) => !columns.Exists(c => c.ColumnName.Equals(name, StringComparison.OrdinalIgnoreCase));
        // The history has no value for a column that the snapshot adds.
        columns.AddRange(CopySourceSchemaDefinitions(source.Columns.Where(IsNew).ToList(), source.SourceSchema, forceNullable: hasHistory));
        foreach (var (name, type, isNullable) in new[] { (scdCols[0], "DATE", false), (scdCols[1], "DATE", true), (scdCols[2], "INT", false) })
        {
            if (target == null || IsNew(name)) AddOrUpdateColumnDef(columns, name, type, isNullable);
        }
        return columns;
    }

    private static bool IsScd2DateColumn(ColumnDefinition column, string name) =>
        column.ColumnName.Equals(name, StringComparison.OrdinalIgnoreCase) && column.DataType.Trim().Equals("DATE", StringComparison.OrdinalIgnoreCase);

    /// <summary>Gives the values of a snapshot row the types of the dimension, as INSERT does.</summary>
    private static void ConvertScd2Row(Row row, List<ColumnDefinition> columns, TransformStatement stmt)
    {
        foreach (var column in columns)
        {
            if (!row.TryGetValue(column.ColumnName, out var raw) || GetValue(raw) is not { } value) continue;
            try
            {
                row[column.ColumnName] = TypeConverter.Cast(value, column.DataType);
            }
            catch (Exception ex) when (ex is ExecutionException or FormatException or OverflowException or InvalidCastException or ArgumentException)
            {
                // Without the inner error, which quotes the value.
                throw new ExecutionException(
                    $"SCD2 cannot store a value of the snapshot in column '{column.ColumnName}' of '{stmt.TargetTable.TableName}', which has the type {column.DataType}. " +
                    "Nothing was changed.");
            }
        }
    }

    private static string DescribeScd2Date(DateTime date) =>
        TypeConverter.ToInvariantText(date.TimeOfDay == TimeSpan.Zero ? DateOnly.FromDateTime(date) : date)!;

    private static bool IsScd2CurrentRow(Row row, string curCol)
    {
        if (!row.TryGetValue(curCol, out var raw)) return true;
        var val = GetValue(raw);
        if (val == null) return false;
        if (val is bool b) return b;
        if (val is decimal d) return d != 0m;
        if (val is int i) return i != 0;
        if (val is long l) return l != 0;
        return string.Equals(val.ToString(), "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(val.ToString(), "TRUE", StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, object?> CopyScd2Row(
        Row source,
        IReadOnlyList<string> businessCols,
        string fromCol,
        string toCol,
        string curCol)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in businessCols)
            values[col] = source.TryGetValue(col, out var v) ? GetValue(v) : null;
        values[fromCol] = source.TryGetValue(fromCol, out var ef) ? GetValue(ef) : null;
        values[toCol] = source.TryGetValue(toCol, out var et) ? GetValue(et) : null;
        values[curCol] = source.TryGetValue(curCol, out var ic) ? GetValue(ic) : 1m;
        return values;
    }

    private static Dictionary<string, object?> BuildNewScd2Row(
        Row incoming,
        IReadOnlyList<string> businessCols,
        string fromCol,
        string toCol,
        string curCol,
        DateTime effectiveDate)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in businessCols)
            values[col] = GetValue(incoming[col]);
        values[fromCol] = effectiveDate;
        values[toCol] = null;
        values[curCol] = 1m;
        return values;
    }

    private sealed class TransformOutputSink : IAsyncDisposable
    {
        private readonly TableReference _targetTable;
        private readonly IExecutionContext _context;
        private readonly string _algorithm;
        private readonly List<string> _targetColumns;
        private readonly ILogger _logger;
        private readonly IDataSource? _target;
        private readonly IDataSource? _originalTempTarget;
        private readonly bool _createdTempTarget;
        private bool _swapped;
        private DataTable _batch;
        private bool _replaceOnNextWrite;
        private readonly RewriteBaseline? _baseline;

        // #234 C-1: a staged file target is replaced by one streamed write, fed through this channel, so it keeps
        // its old contents until CompleteAsync. Disposing before completion aborts the write.
        private readonly bool _streamSingleWrite;
        private System.Threading.Channels.Channel<DataTable>? _stream;
        private Task? _streamWrite;
        private bool _completed;

        public TableSchema Schema => _batch.Schema;
        public int ProducedRows { get; private set; }

        private TransformOutputSink(
            TableReference targetTable,
            IExecutionContext context,
            string algorithm,
            List<string> targetColumns,
            ILogger logger,
            IDataSource? target,
            DataTable batch,
            bool replaceOnNextWrite = false,
            IDataSource? originalTempTarget = null,
            bool createdTempTarget = false,
            RewriteBaseline? baseline = null)
        {
            _targetTable = targetTable;
            _context = context;
            _algorithm = algorithm;
            _targetColumns = targetColumns;
            _logger = logger;
            _target = target;
            _originalTempTarget = originalTempTarget;
            _createdTempTarget = createdTempTarget;
            _batch = batch;
            _replaceOnNextWrite = replaceOnNextWrite;
            _baseline = baseline;
            _streamSingleWrite = replaceOnNextWrite && target != null
                && (baseline != null || ETL_SQL.Engine.Services.DestinationReplacement.RequiresSingleWrite(target));
        }

        // COMPAT_BREAK: 0.25 — only generated columns receive temporary pre-0.25 lookup names.
        private static void AddLegacyAliases(InMemoryDataSource target, TransformStatement stmt, string algorithm, List<string> columns)
        {
            var schema = new TableSchema(columns);
            if (algorithm == "SCD2")
            {
                if (schema.GetIndex("effective_from") < 0 && !stmt.Options.ContainsKey("EFFECTIVE_FROM_COL")) return;
                if (!stmt.Options.ContainsKey("EFFECTIVE_FROM_COL")) schema.AddAlias("EffectiveFrom", schema.GetIndex("effective_from"));
                if (!stmt.Options.ContainsKey("EFFECTIVE_TO_COL")) schema.AddAlias("EffectiveTo", schema.GetIndex("effective_to"));
                if (!stmt.Options.ContainsKey("IS_CURRENT_COL")) schema.AddAlias("IsCurrent", schema.GetIndex("is_current"));
            }
            else if (algorithm == "OUTLIERS" && !stmt.Options.ContainsKey("FLAG_COL") &&
                stmt.Options.ContainsKey("ACTION") && GetStringOption(stmt.Options, "ACTION", algorithm).Trim().Equals("FLAG", StringComparison.OrdinalIgnoreCase))
            {
                var value = GetStringOption(stmt.Options, "VALUE_COL", algorithm);
                schema.AddAlias($"{value}_IsOutlier", schema.GetIndex($"{value}_is_outlier"));
            }
            else return;
            target.SourceAliases = schema;
        }

        public static Task<TransformOutputSink> CreateAsync(
            TransformStatement stmt,
            IExecutionContext context,
            string algorithm,
            List<ColumnDefinition> targetColumnDefs,
            RewriteBaseline? baseline,
            ILogger logger,
            bool refusesInvalidRows = false) =>
            CreateForTableAsync(stmt.TargetTable, stmt, context, algorithm, targetColumnDefs, logger, baseline, refusesInvalidRows);

        public static async Task<TransformOutputSink> CreateForTableAsync(
            TableReference targetTable,
            TransformStatement stmt,
            IExecutionContext context,
            string algorithm,
            List<ColumnDefinition> targetColumnDefs,
            ILogger logger,
            RewriteBaseline? baseline = null,
            bool refusesInvalidRows = false)
        {
            var targetColumns = targetColumnDefs.Select(c => c.ColumnName).ToList();
            var initialBatch = new DataTable();

            if (context.IsWhatIf)
            {
                if (!targetTable.TableName.StartsWith("#", StringComparison.Ordinal))
                {
                    var previewTarget = await ETL_SQL.Engine.Services.DestinationReplacement.ResolveTargetAsync(context, targetTable)
                        ?? throw new ExecutionException($"Could not resolve target dataset: {targetTable.TableName}");
                    await MatchStoredNamesAsync(previewTarget, targetColumns, context);
                }
                return new TransformOutputSink(targetTable, context, algorithm, targetColumns, logger, target: null, initialBatch);
            }

            var createdTempTarget = false;
            if (targetTable.TableName.StartsWith("#", StringComparison.Ordinal) &&
                !context.Connections.ContainsKey(targetTable.TableName))
            {
                var created = new InMemoryDataSource
                {
                    Validator = context as IDataValidator,
                    ExecutionContext = context,
                    MaxInMemoryBatches = context.MaxInMemoryBatches
                };
                created.SetSchema(targetColumnDefs);
                context.Connections[targetTable.TableName] = created;
                createdTempTarget = true;
            }

            var target = await context.ResolveDataSourceAsync(targetTable)
                ?? throw new ExecutionException($"Could not resolve target dataset: {targetTable.TableName}");

            await ETL_SQL.Engine.Services.DestinationReplacement.CheckAsync(context, target, WriteAction.Replace, targetTable);

            await MatchStoredNamesAsync(target, targetColumns, context);
            initialBatch.SetColumns(targetColumns);
            var isTempTarget = targetTable.TableName.StartsWith("#", StringComparison.Ordinal)
                && ETL_SQL.Engine.Services.DestinationReplacement.IsTempTable(target);

            IDataSource? originalTempTarget = null;
            var truncateTarget = !isTempTarget && baseline == null && !ETL_SQL.Engine.Services.DestinationReplacement.RequiresSingleWrite(target) && target is IDatabaseSource { SupportsSqlPushdown: true };
            if (truncateTarget)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                await MutationGuard.TruncateAsync(target);
            }

            if (isTempTarget)
            {
                // #259: write into an unregistered empty copy and swap only on CompleteAsync.
                originalTempTarget = target;
                if (target is AppendOnlyColumnDataSource colStore)
                {
                    if (SchemaDiffers(colStore.LogicalSchema, targetColumnDefs))
                    {
                        var replacement = new InMemoryDataSource
                        {
                            Validator = context as IDataValidator,
                            ExecutionContext = context,
                            MaxInMemoryBatches = context.MaxInMemoryBatches
                        };
                        replacement.SetSchema(targetColumnDefs);
                        target = replacement;
                    }
                    else
                    {
                        target = colStore.CreateEmptyCopy();
                    }
                }
                else if (target is InMemoryDataSource inMemoryTarget)
                {
                    var replacement = inMemoryTarget.CreateEmptyCopy();
                    replacement.SetSchema(targetColumnDefs);
                    target = replacement;
                }

                if (target is InMemoryDataSource temp && algorithm is "SCD2" or "OUTLIERS")
                    AddLegacyAliases(temp, stmt, algorithm, targetColumns);

                // SKIP_ERROR would drop a row of the history, and nothing else holds it.
                if (refusesInvalidRows && target is InMemoryDataSource rows) rows.RefusesInvalidRows = true;
            }

            return new TransformOutputSink(targetTable, context, algorithm, targetColumns, logger, target, initialBatch,
                replaceOnNextWrite: !truncateTarget && !isTempTarget,
                originalTempTarget: originalTempTarget,
                createdTempTarget: createdTempTarget,
                baseline: baseline);
        }

        private static bool SchemaDiffers(
            IReadOnlyDictionary<string, ColumnDefinition> existingSchema,
            IReadOnlyList<ColumnDefinition> targetColumnDefs)
        {
            if (existingSchema.Count != targetColumnDefs.Count) return true;
            foreach (var col in targetColumnDefs)
            {
                if (!existingSchema.TryGetValue(col.ColumnName, out var existing) ||
                    !string.Equals(existing.DataType, col.DataType, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        // COMPAT_BREAK: 0.25 — a generated name could differ from its stored spelling (#588).
        private static async Task MatchStoredNamesAsync(IDataSource target, List<string> columns, IExecutionContext context)
        {
            if (!target.Writes.ExactColumnNames) return;
            var matches = (await target.GetColumnsAsync(context.CancellationToken))
                .ToLookup(name => name, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < columns.Count; i++)
            {
                var name = columns[i];
                var candidates = matches[name];
                if (candidates.Contains(name, StringComparer.Ordinal)) continue;
                if (!candidates.Any())
                    throw new ExecutionException($"The target table has no column '{name}'.");
                if (candidates.Skip(1).Any())
                    throw new ExecutionException($"The target table has multiple matches for '{name}'. Specify the exact column name.");
                columns[i] = candidates.Single();
            }
        }

        public async Task WriteRowAsync(Row row)
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            ProducedRows++;

            if (_context.IsWhatIf) return;

            await _batch.AddRowAsync(row);
            if (_batch.Rows.Count >= _context.EffectiveBatchSize)
                await FlushAsync();
        }

        public async Task CompleteAsync(long? affected = null, bool primary = true)
        {
            if (_context.IsWhatIf)
            {
                WriteOutcomeTracker.RecordDryRun(_context, _targetTable, affected ?? ProducedRows, statement: _targetTable);
                _logger.WriteLine(
                    $"WHAT IF: Would affect {affected ?? ProducedRows} rows to {_targetTable.TableName} via TRANSFORM {_algorithm}.",
                    ConsoleColor.Yellow);
                return;
            }

            using var writeScope = WriteOutcomeTracker.BeginTargetWrite(_context, _targetTable, _originalTempTarget ?? _target!, _targetTable);
            try
            {
                if (_batch.Rows.Count > 0 || _replaceOnNextWrite)
                    await FlushAsync();

                if (_stream != null)
                {
                    _stream.Writer.TryComplete();
                    await _streamWrite!;
                }
                if (_originalTempTarget != null && _target != null)
                {
                    _context.CancellationToken.ThrowIfCancellationRequested();
                    if (_target is InMemoryDataSource written) written.RefusesInvalidRows = false;
                    await ETL_SQL.Engine.Services.DestinationReplacement.SwapTempTableAsync(
                        _context, _targetTable.TableName, _originalTempTarget, _target);
                    _swapped = true;
                }
                WriteOutcomeTracker.Complete(writeScope, affected ?? ProducedRows, _originalTempTarget ?? _target!, _context);
                _completed = true;
            }
            catch (Exception ex)
            {
                writeScope.Fail(ProducedRows, ex.Message);
                throw;
            }

            if (primary) _context.Telemetry.RowsProcessed += affected ?? ProducedRows;
            _logger.Info("TRANSFORM {Algorithm} complete: {RowCount} rows staged into {Target}",
                _algorithm, ProducedRows, _targetTable.TableName);
        }

        private async Task FlushAsync()
        {
            if (_streamSingleWrite)
            {
                if (_stream == null)
                {
                    var stream = System.Threading.Channels.Channel.CreateBounded<DataTable>(1);
                    _stream = stream;
                    _streamWrite = ETL_SQL.Engine.Services.DestinationReplacement.WriteWholeAsync(_context, _target!, stream.Reader.ReadAllAsync(_context.CancellationToken), _context.CancellationToken,
                        _baseline?.CheckFor(_targetTable.FullyQualifiedName));
                    // A write that stops early closes the channel, so the producer fails instead of waiting forever.
                    _ = _streamWrite.ContinueWith(
                        t => stream.Writer.TryComplete(t.Exception?.GetBaseException() ?? new OperationCanceledException()),
                        TaskScheduler.Default);
                }
                try
                {
                    await _stream.Writer.WriteAsync(_batch, _context.CancellationToken);
                }
                catch (System.Threading.Channels.ChannelClosedException)
                {
                    // The write already stopped: report its own failure.
                    await _streamWrite!;
                    throw;
                }
            }
            else
            {
                await MutationGuard.WriteBatches(_target!, new[] { _batch }.ToAsyncEnumerable(), append: !_replaceOnNextWrite, _context.CancellationToken);
            }
            _replaceOnNextWrite = false;
            _batch = new DataTable();
            _batch.SetColumns(_targetColumns);
        }

        public async ValueTask DisposeAsync()
        {
            if (_completed) return;

            if (_stream != null)
            {
                // The transform failed or was cancelled before CompleteAsync: abort the staged write, which discards the
                // staging file and leaves the target as it was.
                _stream.Writer.TryComplete(new OperationCanceledException($"TRANSFORM {_algorithm} did not complete."));
                try
                {
                    await _streamWrite!;
                }
                catch (Exception ex)
                {
                    _logger.Debug("TRANSFORM {Algorithm} staged write to {Target} aborted: {Message}",
                        _algorithm, _targetTable.TableName, ex.Message);
                }
            }

            if (_originalTempTarget != null && !_swapped && _target != null)
            {
                try { await _target.DisposeAsync(); }
                catch (Exception ex)
                {
                    _logger.Debug("TRANSFORM {Algorithm} temp copy for {Target} dispose failed: {Message}",
                        _algorithm, _targetTable.TableName, ex.Message);
                }
                await ETL_SQL.Engine.Services.DestinationReplacement.RemoveCreatedTempTableAsync(
                    _context, _targetTable.TableName, _createdTempTarget);
            }
        }
    }
}
