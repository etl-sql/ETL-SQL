using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;

/// <summary>
/// Handles the COMPARE DATASETS statement, performing Change Data Capture (CDC) / reconciliation between two datasets.
/// </summary>
public class CompareDatasetsStatementHandler(ILogger logger) : IStatementHandler
{
    private readonly ILogger _logger = logger;

    public Type SupportedStatementType => typeof(CompareDatasetsStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (CompareDatasetsStatement)statement;
        _logger.Debug("Executing COMPARE DATASETS {Source} WITH {Baseline} INTO {Target}", stmt.SourceTable.TableName, stmt.BaselineTable.TableName, stmt.TargetTable.TableName);

        var sourceDs = await context.ResolveReadSourceAsync(stmt.SourceTable);
        if (sourceDs == null) throw new ExecutionException($"Could not resolve source dataset: {stmt.SourceTable.TableName}");

        var baselineDs = await context.ResolveReadSourceAsync(stmt.BaselineTable);
        if (baselineDs == null) throw new ExecutionException($"Could not resolve baseline dataset: {stmt.BaselineTable.TableName}");

        // #234 C-2: both files are acquired before anything else. A missing file reports itself here, not as a
        // missing key column, and the target is never emptied for a source that cannot be read.
        if (sourceDs is IFileBackedDataSource sourceFile) sourceFile.EnsureReadable();
        if (baselineDs is IFileBackedDataSource baselineFile) baselineFile.EnsureReadable();

        var sourceColumns = (await sourceDs.GetColumnsAsync(context.CancellationToken)).ToList();
        var baselineColumns = (await baselineDs.GetColumnsAsync(context.CancellationToken)).ToList();
        ValidateColumns(stmt, sourceColumns, baselineColumns);

        var compareColumns = sourceColumns
            .Where(c => !stmt.KeyColumns.Contains(c, StringComparer.OrdinalIgnoreCase))
            .Where(c => stmt.ExcludeColumns == null || !stmt.ExcludeColumns.Contains(c, StringComparer.OrdinalIgnoreCase))
            .Where(c => baselineColumns.Contains(c, StringComparer.OrdinalIgnoreCase))
            .ToList();

        var outputColumns = new List<string>(stmt.KeyColumns) { "_change_type", "_changed_columns" };
        foreach (var col in compareColumns)
        {
            outputColumns.Add($"{col}_old");
            outputColumns.Add($"{col}_new");
        }

        using var memoryLease = context.MemoryArbiter.AcquireLease();
        long retainedBytes = 0;
        long operatorBudget = context.OperatorMemoryGrantMB > 0
            ? (long)context.OperatorMemoryGrantMB * 1024L * 1024L
            : 0L;

        void Retain(long bytes, string dataset)
        {
            retainedBytes = checked(retainedBytes + bytes);
            if ((operatorBudget > 0 && retainedBytes > operatorBudget) || memoryLease.RegisterAndCheckSpill(retainedBytes))
            {
                throw new ExecutionException(
                    $"COMPARE DATASETS exceeded its bounded memory grant while indexing the {dataset} dataset. " +
                    "Increase Engine:OperatorMemoryGrantMB, reduce the comparison scope, or compare smaller partitions.");
            }
        }

        // Load baseline data into a bounded key map. A future external merge path can replace this,
        // but this guard prevents a large CDC request from growing until the process OOMs.
        var baselineMap = new Dictionary<CompoundKey, Row>();
        await foreach (var batch in baselineDs.ReadBatches(context.EffectiveBatchSize, context.CancellationToken))
        {
            foreach (var row in batch.Rows)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var key = KeyOf(row, stmt.KeyColumns);
                var retained = row.Clone();
                Retain(EstimateRetainedBaselineBytes(retained), "baseline");

                if (!baselineMap.TryAdd(key, retained)) throw Duplicate(stmt.BaselineTable, stmt.KeyColumns);
            }
        }

        // Prepare Target #diff dataset
        var createdHere = !context.Connections.ContainsKey(stmt.TargetTable.TableName);
        if (stmt.TargetTable.TableName.StartsWith("#") && !context.Connections.ContainsKey(stmt.TargetTable.TableName))
        {
            context.Connections[stmt.TargetTable.TableName] = new InMemoryDataSource
            {
                Validator = context as IDataValidator,
                ExecutionContext = context,
                MaxInMemoryBatches = context.MaxInMemoryBatches
            };
        }

        var targetDs = await DestinationReplacement.ResolveTargetAsync(context, stmt.TargetTable);
        if (targetDs == null) throw new ExecutionException($"Could not resolve target diff dataset: {stmt.TargetTable.TableName}");

        // PD-9 (#188): a persistent SQLite destination is refused before it is emptied.
        ETL_SQL.Engine.Services.SqliteExecutionProfile.EnsureNotReplaced("COMPARE DATASETS", stmt.TargetTable, targetDs, context);

        // #234 C-5: a preview stops here, before the destination is emptied or written.
        if (await DestinationReplacement.StopForWhatIfAsync(context, stmt.TargetTable.TableName, createdHere))
        {
            WriteOutcomeTracker.RecordDryRun(context, stmt.TargetTable, null, "dry-run row count not computed for COMPARE DATASETS", stmt);
            _logger.WriteLine($"WHAT IF: Would replace {stmt.TargetTable.TableName} with the differences found.", ConsoleColor.Yellow);
            return;
        }

        // The names of the columns depend on the statement. A temp table from another comparison would lose values.
        // A file is written again as a whole, with the new column names.
        var targetColumns = createdHere || !DestinationReplacement.IsTempTable(targetDs) ? [] : (await targetDs.GetColumnsAsync(context.CancellationToken)).ToList();
        var missing = targetColumns.Count == 0 ? null : outputColumns.FirstOrDefault(c => !targetColumns.Contains(c, StringComparer.OrdinalIgnoreCase));
        if (missing != null)
            throw new ExecutionException($"INTO {stmt.TargetTable.TableName}: the table exists and has no column '{missing}'. Drop the table first.");

        var sourceKeys = new HashSet<CompoundKey>();
        int totalDiffs = 0;

        // #234 C-1, #259: staged file targets and temp tables keep their old contents until every diff row is written.
        using var writeScope = WriteOutcomeTracker.BeginTargetWrite(context, stmt.TargetTable, targetDs, stmt);
        try
        {
            await DestinationReplacement.ReplaceAsync(context, stmt.TargetTable.TableName, targetDs, createdHere, DiffBatches(), context.CancellationToken);
            WriteOutcomeTracker.Complete(writeScope, totalDiffs, targetDs, context);
        }
        catch (Exception ex)
        {
            writeScope.Fail(totalDiffs, ex.Message);
            throw;
        }

        context.Telemetry.RowsProcessed += totalDiffs;
        _logger.Info("COMPARE DATASETS complete: {DiffCount} diff rows staged into {Target}", totalDiffs, stmt.TargetTable.TableName);

        async IAsyncEnumerable<DataTable> DiffBatches()
        {
            var diffBatch = new DataTable();
            diffBatch.SetColumns(outputColumns);
            var yielded = false;

            // Process Source stream against Baseline
            await foreach (var sourceBatch in sourceDs.ReadBatches(context.EffectiveBatchSize, context.CancellationToken))
            {
                foreach (var sRow in sourceBatch.Rows)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    var key = KeyOf(sRow, stmt.KeyColumns);
                    if (!sourceKeys.Add(key)) throw Duplicate(stmt.SourceTable, stmt.KeyColumns);
                    Retain(64L + stmt.KeyColumns.Sum(c => Row.EstimateValueBytes(sRow[c])), "source");

                    if (!baselineMap.TryGetValue(key, out var bRow))
                    {
                        // INSERT
                        await AddDiffRowAsync(diffBatch, stmt.KeyColumns, compareColumns, null, sRow, "INSERT", "");
                        totalDiffs++;
                    }
                    else
                    {
                        var changedCols = GetChangedColumns(sRow, bRow, compareColumns);

                        if (changedCols.Count > 0)
                        {
                            // UPDATE
                            await AddDiffRowAsync(diffBatch, stmt.KeyColumns, compareColumns, bRow, sRow, "UPDATE", string.Join(", ", changedCols));
                            totalDiffs++;
                        }
                        else
                        {
                            // UNCHANGED (omitted by default unless required)
                        }
                    }

                    if (diffBatch.Rows.Count >= context.EffectiveBatchSize)
                    {
                        yield return diffBatch;
                        yielded = true;
                        diffBatch = new DataTable();
                        diffBatch.SetColumns(outputColumns);
                    }
                }
            }

            // Process DELETES (Keys in baseline but missing in source)
            foreach (var kvp in baselineMap)
            {
                if (!sourceKeys.Contains(kvp.Key))
                {
                    await AddDiffRowAsync(diffBatch, stmt.KeyColumns, compareColumns, kvp.Value, null, "DELETE", "");
                    totalDiffs++;

                    if (diffBatch.Rows.Count >= context.EffectiveBatchSize)
                    {
                        yield return diffBatch;
                        yielded = true;
                        diffBatch = new DataTable();
                        diffBatch.SetColumns(outputColumns);
                    }
                }
            }

            if (diffBatch.Rows.Count > 0 || (!yielded && DestinationReplacement.IsStaged(targetDs)))
                yield return diffBatch;
        }
    }

    /// <summary>1 and 1.00 are the same key. Text is compared exactly, and NULL is a key of its own.</summary>
    private static CompoundKey KeyOf(Row row, List<string> keyCols) =>
        new(keyCols.Select(c => row[c]).ToArray());

    // COMPAT_BREAK: 0.24 — one of the rows used to be left out, or compared twice, without notice (#415).
    private static ExecutionException Duplicate(TableReference table, List<string> keyCols) =>
        // Without the values: errors are logged, and a key can be personal data.
        new($"COMPARE DATASETS: {table.TableName} has more than one row with the same key ({string.Join(", ", keyCols)}). Each key must be there only once.");

    private static void ValidateColumns(CompareDatasetsStatement stmt, IReadOnlyCollection<string> sourceColumns, IReadOnlyCollection<string> baselineColumns)
    {
        foreach (var keyColumn in stmt.KeyColumns)
        {
            if (!sourceColumns.Contains(keyColumn, StringComparer.OrdinalIgnoreCase))
                throw new ExecutionException($"COMPARE DATASETS key column '{keyColumn}' was not found in {stmt.SourceTable.TableName}.");
            if (!baselineColumns.Contains(keyColumn, StringComparer.OrdinalIgnoreCase))
                throw new ExecutionException($"COMPARE DATASETS key column '{keyColumn}' was not found in {stmt.BaselineTable.TableName}.");
        }
    }

    private static List<string> GetChangedColumns(Row sRow, Row bRow, IReadOnlyList<string> compareColumns)
    {
        var changed = new List<string>();
        foreach (var col in compareColumns)
        {
            // COMPAT_BREAK: 0.24 — a change of only upper or lower case was not reported (#415).
            // Spaces at the end don't count in a comparison, but losing them is a change of the data (#463).
            if (!EvaluationUtils.IsSoftEqual(sRow[col], bRow[col], caseSensitive: true)
                || sRow[col] is string source && bRow[col] is string baseline && EndSpaces(source) != EndSpaces(baseline))
                changed.Add(col);
        }

        return changed;
    }

    private static int EndSpaces(string text) => text.Length - ValueComparison.Comparable(text).Length;

    private static async Task AddDiffRowAsync(
        DataTable diffBatch,
        IReadOnlyList<string> keyCols,
        IReadOnlyList<string> compareColumns,
        Row? oldRow,
        Row? newRow,
        string changeType,
        string changedColsStr)
    {
        var row = diffBatch.NewRow();
        var keySource = newRow ?? oldRow ?? throw new InvalidOperationException("A diff row requires an old or new row.");
        foreach (var keyCol in keyCols)
        {
            row[keyCol] = keySource[keyCol];
        }
        row["_change_type"] = changeType;
        row["_changed_columns"] = changedColsStr;

        foreach (var col in compareColumns)
        {
            row[$"{col}_old"] = oldRow?[col];
            row[$"{col}_new"] = newRow?[col];
        }

        await diffBatch.AddRowAsync(row);
    }

    private static long EstimateRetainedBaselineBytes(Row row) =>
        checked(192L + row.EstimateHeapBytes());
}
