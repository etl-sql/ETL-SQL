using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Quality;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// Writes captured rows to a quarantine or warn target. The captured row is the
/// <b>pre-projection input row</b> — every input column the statement saw — not the projected
/// output row: that is what makes v2 replay possible (re-feed the row through the statement) and
/// it points stewards at the cause (the source value) rather than the symptom. Rows are augmented
/// with the <see cref="DataQualityColumns"/> set and written in batches with
/// <c>WriteBatches(append: true)</c>.
/// </summary>
internal sealed class QuarantineWriter(
    IExecutionContext context,
    FailureActionClause clause,
    string status,
    bool includeTargetWritten,
    TableReference? intendedTarget = null)
{
    private readonly string target = clause.Target!;
    private const int BatchSize = 500;

    private readonly List<Row> _pending = [];
    private readonly string _runId = context.SessionId ?? Guid.NewGuid().ToString("N");
    private readonly string _captureScope = BuildCaptureScope(context);
    private List<string>? _columns;
    // SQLite can't write while the statement still reads the same file (#726), so these rows wait for the end of the query.
    private readonly bool _isSqlite = SqliteExecutionProfile.Applies(clause.TargetTable?.ConnectionName ?? clause.Target, context);
    private InMemoryDataSource? _held;
    private readonly TargetIdentity? _intendedIdentity = intendedTarget != null
        ? TargetIdentityResolver.Resolve(intendedTarget, context, out _)
        : null;

    /// <summary>Total rows handed to the target so far.</summary>
    public long RowsWritten { get; private set; }

    public async Task WriteAsync(Row input, ColumnQualityValidator.RowFailure failure, CancellationToken cancellationToken)
    {
        _columns ??= BuildColumnList(input.Columns.Keys);

        var captured = new DataTable();
        captured.SetColumns(_columns);
        var row = captured.NewRow();

        foreach (var (name, value) in input.Columns)
        {
            if (DataQualityColumns.IsDataQualityColumn(name)) continue; // never re-capture engine columns
            row[name] = value;
        }

        row[DataQualityColumns.Rule] = failure.Rule.Text;
        row[DataQualityColumns.Column] = failure.ColumnName;
        row[DataQualityColumns.Value] = failure.IsPii ? DataQualityReport.PiiMask : failure.Value;
        row[DataQualityColumns.Reason] = failure.Reason;
        row[DataQualityColumns.Timestamp] = DateTime.UtcNow;
        row[DataQualityColumns.RunId] = _runId;
        row[DataQualityColumns.CaptureScope] = _captureScope;
        row[DataQualityColumns.Status] = status;
        row[DataQualityColumns.RowId] = ComputeRowId(input);
        row[DataQualityColumns.OriginRowId] = null; // reserved for v2 replay linkage
        if (includeTargetWritten) row[DataQualityColumns.TargetWritten] = 1m;

        _pending.Add(row);
        if (_intendedIdentity != null)
            context.TargetWriteOutcomes.AddQuarantineBufferedPending(_intendedIdentity, 1);
        if (_pending.Count < BatchSize) return;
        if (_isSqlite) await HoldAsync(cancellationToken);
        else await DrainAsync(cancellationToken);
    }

    /// <summary>
    /// Creates the target with no rows, through the same resolve-and-append route a captured row
    /// takes, so a declared destination exists even when nothing failed (#163). The columns are
    /// the ones a captured row with <paramref name="inputColumns"/> would have produced.
    /// </summary>
    public async Task CreateEmptyAsync(IEnumerable<string> inputColumns, CancellationToken cancellationToken)
    {
        _columns ??= BuildColumnList(inputColumns);
        var empty = new DataTable();
        empty.SetColumns(_columns);
        var destination = await ResolveTargetAsync();
        if (_intendedIdentity != null)
        {
            var tx = WriteOutcomeTracker.TransactionTokenFor(context, destination);
            var pos = clause.Line > 0 ? new StatementPosition(clause.Line, clause.Column) : (StatementPosition?)null;
            using var scope = context.TargetWriteOutcomes.BeginWrite(
                _intendedIdentity, WriteMetricKind.Quarantined, tx, pos, TargetIdentityResolver.IsStreamingSink(destination));
            try
            {
                await MutationGuard.WriteBatches(destination, ToAsyncEnumerable(empty), append: true, cancellationToken);
                WriteOutcomeTracker.Complete(scope, 0, destination, context);
            }
            catch (Exception ex)
            {
                scope.Fail(0, ex.Message);
                throw;
            }
            return;
        }
        await MutationGuard.WriteBatches(destination, ToAsyncEnumerable(empty), append: true, cancellationToken);
    }

    /// <summary>Writes any buffered rows and applies retention pruning when configured.</summary>
    public async Task FlushAsync(RetentionInterval? retention, CancellationToken cancellationToken)
    {
        if (_held != null)
        {
            await using var held = _held;
            _held = null;
            await HoldAsync(held, cancellationToken);
            await foreach (var batch in held.ReadBatches(BatchSize, cancellationToken))
            {
                _pending.AddRange(batch.Rows);
                await DrainAsync(cancellationToken);
            }
        }
        await DrainAsync(cancellationToken);
        if (retention != null) await PruneAsync(retention, cancellationToken);
    }

    private Task HoldAsync(CancellationToken cancellationToken) =>
        HoldAsync(_held ??= new InMemoryDataSource { ExecutionContext = context, MaxInMemoryBatches = context.MaxInMemoryBatches }, cancellationToken);

    private async Task HoldAsync(InMemoryDataSource held, CancellationToken cancellationToken)
    {
        await MutationGuard.WriteWorkTable(held, ToAsyncEnumerable(await PendingRowsAsync()), append: true, cancellationToken);
        _pending.Clear();
    }

    private async Task<DataTable> PendingRowsAsync()
    {
        var batch = new DataTable();
        batch.SetColumns(_columns!);
        foreach (var row in _pending) await batch.AddRowAsync(row);
        return batch;
    }

    private async Task DrainAsync(CancellationToken cancellationToken)
    {
        if (_pending.Count == 0) return;

        var batch = await PendingRowsAsync();
        var drainCount = _pending.Count;
        _pending.Clear();

        if (_intendedIdentity != null)
        {
            context.TargetWriteOutcomes.ClearQuarantineBufferedPending(_intendedIdentity, drainCount);
            var pos = clause.Line > 0 ? new StatementPosition(clause.Line, clause.Column) : (StatementPosition?)null;
            WriteOutcomeScope? scope = null;
            IDataSource? destination = null;
            try
            {
                destination = await ResolveTargetAsync();
                var tx = WriteOutcomeTracker.TransactionTokenFor(context, destination);
                scope = context.TargetWriteOutcomes.BeginWrite(
                    _intendedIdentity, WriteMetricKind.Quarantined, tx, pos, TargetIdentityResolver.IsStreamingSink(destination));
                await WriteBatchAsync(destination, batch, cancellationToken);
                WriteOutcomeTracker.Complete(scope, batch.Rows.Count, destination, context);
                scope.Dispose();
                RowsWritten += batch.Rows.Count;
            }
            catch (Exception ex)
            {
                if (scope != null)
                {
                    scope.Fail(batch.Rows.Count, ex.Message);
                    scope.Dispose();
                }
                else
                {
                    context.TargetWriteOutcomes.RecordUnknown(
                        _intendedIdentity, WriteMetricKind.Quarantined, batch.Rows.Count, ex.Message, pos);
                }
                throw;
            }
            return;
        }

        var defaultDest = await ResolveTargetAsync();
        await WriteBatchAsync(defaultDest, batch, cancellationToken);
        RowsWritten += batch.Rows.Count;
    }

    private async Task WriteBatchAsync(IDataSource destination, DataTable batch, CancellationToken cancellationToken)
    {
        try
        {
            await MutationGuard.WriteBatches(destination, ToAsyncEnumerable(batch), append: true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && destination is IDatabaseSource && !target.StartsWith('#'))
        {
            var missing = await MissingColumnsAsync(destination, cancellationToken);
            if (missing.Count == 0) throw;
            // The database says "no such table", or names one column. A new table there would be a change that nobody asked for.
            throw new ExecutionException(
                (missing.Count == _columns!.Count ? $"The data-quality target {target} does not exist." : $"The data-quality target {target} lacks the columns {string.Join(", ", missing)}.")
                + $" ETL-SQL does not create or change a table in a database for it. Use CREATE TABLE first, with the columns {string.Join(", ", _columns)}.",
                ex, null, clause.Line, clause.Column);
        }
    }

    private async Task<List<string>> MissingColumnsAsync(IDataSource destination, CancellationToken cancellationToken)
    {
        try
        {
            var found = await destination.GetColumnsAsync(cancellationToken);
            return _columns!.Except(found, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The error of the write says more than this one.
            context.Logger.Debug("The columns of the data-quality target {Target} could not be read: {Message}", target, ex.Message);
            return [];
        }
    }

    /// <summary>
    /// Deletes captured rows older than the retention window. Only rows this engine wrote are
    /// considered (matched on the <c>__dq_ts</c> column); targets that cannot be read back are
    /// skipped with a warning rather than failing the run.
    /// </summary>
    private async Task PruneAsync(RetentionInterval retention, CancellationToken cancellationToken)
    {
        var cutoff = DateTime.UtcNow - retention.ToTimeSpan();
        try
        {
            var destination = await ResolveTargetAsync();
            if (destination is not InMemoryDataSource memory)
            {
                if (destination is IDataQualityRetentionPruner pruner)
                {
                    int pruned = await pruner.PruneDataQualityRowsAsync(
                        DataQualityColumns.Timestamp,
                        cutoff,
                        DataQualityColumns.CaptureScope,
                        _captureScope,
                        cancellationToken);
                    if (pruned > 0)
                        context.Logger.Info(
                            "Data-quality retention pruned {Count} row(s) older than {Retention} from '{Target}'.",
                            pruned,
                            retention.ToString(),
                            target);
                    return;
                }

                context.Logger.Debug(
                    "Data-quality retention ({Retention}) on '{Target}': connector '{Connector}' does not support " +
                    "bounded data-quality retention pruning.", retention.ToString(), target, destination.ConnectorType);
                return;
            }

            // A 'released' row is a steward's pending fix awaiting replay — ageing it out would
            // discard that work silently, so only terminal dispositions prune.
            int removed = memory.RemoveRows(row =>
                row[DataQualityColumns.Timestamp] is DateTime ts
                && ts < cutoff
                && string.Equals(
                    row[DataQualityColumns.CaptureScope]?.ToString(),
                    _captureScope,
                    StringComparison.OrdinalIgnoreCase)
                && IsTerminalDisposition(row[DataQualityColumns.Status]?.ToString()));
            if (removed < 0)
                context.Logger.Debug(
                    "Data-quality retention on '{Target}' did not run: the table has spilled to disk.", target);
            else if (removed > 0)
                context.Logger.Info("Data-quality retention pruned {Count} row(s) older than {Retention} from '{Target}'.",
                    removed, retention.ToString(), target);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Logger.Warning("Data-quality retention pruning on '{Target}' did not run: {Message}", target, ex.Message);
        }
    }

    private async Task<IDataSource> ResolveTargetAsync()
    {
        // #temp targets auto-create on first write, as with SELECT ... INTO.
        var table = clause.TargetTable ?? new TableReference(target);
        if (table.ConnectionName == null && !target.StartsWith('#') && !context.Connections.ContainsKey(target))
            throw new ExecutionException($"Unknown data-quality target '{target}'. Create it first or use connection.table or #temp.", line: clause.Line, column: clause.Column);
        if (table.ConnectionName == null && target.StartsWith('#') && !context.Connections.ContainsKey(target))
            context.Connections[target] = new InMemoryDataSource();

        var destination = await context.ResolveDataSourceAsync(table);
        return destination
            ?? throw new ExecutionException($"Data-quality target '{target}' could not be resolved.");
    }

    private List<string> BuildColumnList(IEnumerable<string> inputColumns)
    {
        var columns = inputColumns
            .Where(name => !DataQualityColumns.IsDataQualityColumn(name))
            .ToList();

        columns.Add(DataQualityColumns.Rule);
        columns.Add(DataQualityColumns.Column);
        columns.Add(DataQualityColumns.Value);
        columns.Add(DataQualityColumns.Reason);
        columns.Add(DataQualityColumns.Timestamp);
        columns.Add(DataQualityColumns.RunId);
        columns.Add(DataQualityColumns.CaptureScope);
        columns.Add(DataQualityColumns.Status);
        columns.Add(DataQualityColumns.RowId);
        columns.Add(DataQualityColumns.OriginRowId);
        if (includeTargetWritten) columns.Add(DataQualityColumns.TargetWritten);
        return columns;
    }

    private static string BuildCaptureScope(IExecutionContext executionContext)
    {
        if (!string.IsNullOrWhiteSpace(executionContext.JobName))
            return $"job:{executionContext.JobName.Trim()}";
        if (!string.IsNullOrWhiteSpace(executionContext.CurrentScriptPath))
            return $"script:{executionContext.CurrentScriptPath.Trim()}";
        return $"session:{executionContext.SessionId ?? "interactive"}";
    }

    private static bool IsTerminalDisposition(string? status) =>
        string.Equals(status, DataQualityColumns.WarnedStatus, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, DataQualityColumns.ReplayedStatus, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, DataQualityColumns.DiscardedStatus, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Deterministic hash of the captured row's content plus the run id — the stable identity
    /// replay-once semantics key on. Column names are included so two rows with the same values
    /// under different schemas do not collide.
    /// </summary>
    private string ComputeRowId(Row input)
    {
        var builder = new StringBuilder(_runId).Append('\u001f');
        foreach (var (name, value) in input.Columns.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (DataQualityColumns.IsDataQualityColumn(name)) continue;
            builder.Append(name).Append('=')
                .Append(value switch
                {
                    null or DBNull => "\0",
                    IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                    _ => value.ToString()
                })
                .Append('\u001e');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static async IAsyncEnumerable<DataTable> ToAsyncEnumerable(DataTable table)
    {
        yield return table;
        await Task.CompletedTask;
    }
}
