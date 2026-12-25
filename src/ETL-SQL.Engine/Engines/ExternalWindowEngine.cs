using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Planning;
using ETL_SQL.Core.Spill;
using ETL_SQL.Data;
using ETL_SQL.Engine.Planning;
using ETL_SQL.Engine.Services;
using ETL_SQL.Engine.Spill;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Engine.Engines;
/// <summary>
/// High-scale window function processor that spills partitions to disk when data exceeds memory thresholds.
/// Supports multi-pass grouping for incompatible window signatures (different PARTITION BY).
/// </summary>
public class ExternalWindowEngine
{
    private const int MaxFanOutSampleRows = 4096;
    private const long MaxFanOutSampleBytes = 16L * 1024 * 1024;

    private readonly IExecutionContext _context;
    private readonly WindowEngine _inMemoryEngine;
    private readonly ExternalSortEngine _sortEngine;
    private readonly ILogger _logger;
    private readonly IBufferManager? _bufferManager;
    private int _partitionCount;
    public int PartitionCount => _partitionCount;
    internal long ColumnarWindowScanRows { get; private set; }

    public ExternalWindowEngine(IExecutionContext context, WindowEngine inMemoryEngine, ILogger logger)
    {
        _context = context;
        _partitionCount = Math.Max(1, context.ExternalHashPartitions);
        _inMemoryEngine = inMemoryEngine;
        _sortEngine = new ExternalSortEngine(context, logger);
        _logger = logger;
        _bufferManager = _context.ServiceProvider?.GetService<IBufferManager>();
    }

    private record WindowSignature
    {
        public List<Expression>? PartitionBy { get; }
        public List<OrderByClause>? OrderBy { get; }
        public string PartitionKey { get; }
        public string OrderKey { get; }
        private readonly int _cachedHash;

        public WindowSignature(List<Expression>? partitionBy, List<OrderByClause>? orderBy)
        {
            PartitionBy = partitionBy;
            OrderBy = orderBy;
            PartitionKey = partitionBy == null ? "" : string.Join(",", partitionBy.Select(e => e.ToSql()));
            OrderKey = orderBy == null ? "" : string.Join(",", orderBy.Select(o => o.ToSql()));
            _cachedHash = HashCode.Combine(PartitionKey, OrderKey);
        }

        public virtual bool Equals(WindowSignature? other)
        {
            if (other == null) return false;
            return PartitionKey == other.PartitionKey && OrderKey == other.OrderKey;
        }

        public override int GetHashCode() => _cachedHash;
    }

    private class WindowGroup
    {
        public WindowSignature Signature { get; }
        public List<SelectColumn> Columns { get; } = new();
        public WindowGroup(WindowSignature sig) => Signature = sig;
    }

    public async IAsyncEnumerable<Row> ApplyWindowFunctionsExternal(
        IAsyncEnumerable<Row> inputStream,
        SelectStatement stmt,
        long? knownRowCount = null,
        long? knownInputBytes = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var linkedCts = PipelineCursorScope.LinkCancellationTokens(_context.CancellationToken, cancellationToken, out var effectiveCancellationToken);
        using var cursor = await PipelineCursorScope.AcquireCursorAsync(
            _bufferManager,
            _context.SessionId ?? "DEFAULT",
            effectiveCancellationToken,
            owner: this);
        var allWindowCalls = stmt.Columns
            .Where(c => WindowEngine.ContainsWindowFunction(c.Expression))
            .SelectMany(c => WindowEngine.CollectWindowCalls(c.Expression))
            .Concat(WindowEngine.CollectWindowCalls(stmt.QualifyClause))
            .Concat((stmt.OrderBy ?? []).SelectMany(item => WindowEngine.CollectWindowCalls(item.Expression)))
            .GroupBy(f => f.ToSql().ToUpperInvariant())
            .Select(g => g.First())
            .ToList();
        if (allWindowCalls.Count == 0)
        {
            await foreach (var row in inputStream.WithCancellation(effectiveCancellationToken)) yield return row;
            yield break;
        }

        var groups = BuildWindowGroups(allWindowCalls);

        _logger.WriteLine($"HYPER-SCALE: Processing {allWindowCalls.Count} window functions across {groups.Count} signature groups.", ConsoleColor.Yellow);
        _context.Telemetry.PartitionsCount = groups.Count;
        PlanDecisionRecorder.Record(_context, "external-window", "ExternalWindow",
            PlanDecisionOutcome.Accepted, PlanDecisionReasonCodes.SemanticGuard,
            "External window path accepted.",
            ("windowFunctionCount", allWindowCalls.Count.ToString()),
            ("signatureGroupCount", groups.Count.ToString()),
            ("knownRowCount", knownRowCount?.ToString()),
            ("knownInputBytes", knownInputBytes?.ToString()),
            ("memoryCeilingBytes", MemoryGovernor.Ceiling(_context).ToString()));

        IAsyncEnumerable<Row> currentStream = inputStream;
        var intermediates = new List<string>();

        try
        {
            for (int i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                bool isLastGroup = (i == groups.Count - 1);

                currentStream = ProcessWindowGroup(
                    currentStream, group, stmt,
                    knownRowCount: i == 0 ? knownRowCount : null,
                    knownInputBytes: i == 0 ? knownInputBytes : null);

                if (!isLastGroup)
                {
                    var prefix = Guid.NewGuid().ToString("N");
                    var intermediateName = $"inter_pass_{prefix}_{i}.tmp";
                    intermediates.Add(intermediateName);
                    await SpillStreamToDisk(currentStream, intermediateName);
                    currentStream = ReadPartitionStream(intermediateName);
                }
            }

            await foreach (var row in currentStream)
            {
                yield return row;
            }
        }
        finally
        {
            foreach (var intermediateName in intermediates)
            {
                try
                {
                    _context.SpillStore.DeleteChunk(intermediateName);
                }
                catch (Exception ex)
                {
                    _logger.Warning($"Error cleaning up intermediate window pass {intermediateName}: {ex.Message}");
                }
            }
        }
    }

    private async IAsyncEnumerable<Row> ProcessWindowGroup(
        IAsyncEnumerable<Row> stream,
        WindowGroup group,
        SelectStatement stmt,
        long? knownRowCount,
        long? knownInputBytes)
    {
        _logger.WriteLine($"   - Group: {group.Columns.Count} cols, PARTITION BY ({(group.Signature.PartitionBy?.Count ?? 0)} expressions)", ConsoleColor.Blue);

        // Unpartitioned deep-spill windows (e.g. ROW_NUMBER() OVER (ORDER BY val)) stream
        // directly into the single-pass sort/window pipeline without first spilling the whole
        // input to a single partition file only to read it straight back into ExternalSortEngine.
        if ((group.Signature.PartitionBy == null || group.Signature.PartitionBy.Count == 0)
            && !IsOrderedPartitionValueReplayCompatible(group)
            && !IsDistributionReplayCompatible(group)
            && !IsLeadSpillCompatible(group)
            && IsDeepSpillCompatible(group))
        {
            await foreach (var row in ProcessBucketDeepSpillStream(stream, group, stmt))
                yield return row;
            yield break;
        }

        var partitionInfos = await PartitionStream(
            stream, group.Signature.PartitionBy, knownRowCount, knownInputBytes);
        try
        {
            var arbiter = _context.MemoryArbiter ?? MemoryGrantArbiter.Shared;
            long ceiling = MemoryGovernor.Ceiling(_context);
            foreach (var info in partitionInfos)
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                bool useDeepSpill = info.RowCount > _context.WindowSpillThreshold
                    || (ceiling > 0 && info.EstimatedBytes > ceiling)
                    || (arbiter.TotalBudgetBytes > 0 && arbiter.ReservedBytes + info.EstimatedBytes > arbiter.TotalBudgetBytes);

                if (useDeepSpill && IsOrderedPartitionValueReplayCompatible(group))
                {
                    _logger.WriteLine($"     * ORDERED-VALUE-SPILL: Partition has {info.RowCount:N0} rows (threshold: {_context.WindowSpillThreshold:N0}). Processing via sorted value replay.", ConsoleColor.Magenta);
                    await foreach (var row in ProcessBucketOrderedValueReplay(info.Name, group))
                    {
                        yield return row;
                    }
                }
                else if (useDeepSpill && IsDistributionReplayCompatible(group))
                {
                    _logger.WriteLine($"     * DISTRIBUTION-SPILL: Partition has {info.RowCount:N0} rows (threshold: {_context.WindowSpillThreshold:N0}). Processing via sorted cardinality replay.", ConsoleColor.Magenta);
                    await foreach (var row in ProcessBucketDistributionReplay(info.Name, group))
                    {
                        yield return row;
                    }
                }
                else if (useDeepSpill && IsLeadSpillCompatible(group))
                {
                    _logger.WriteLine($"     * LEAD-SPILL: Partition has {info.RowCount:N0} rows (threshold: {_context.WindowSpillThreshold:N0}). Processing via bounded lookahead.", ConsoleColor.Magenta);
                    await foreach (var row in ProcessBucketLeadSpill(info.Name, group))
                    {
                        yield return row;
                    }
                }
                else if (useDeepSpill && IsDeepSpillCompatible(group))
                {
                    _logger.WriteLine($"     * DEEP-SPILL: Partition has {info.RowCount:N0} rows (threshold: {_context.WindowSpillThreshold:N0}). Processing via streaming.", ConsoleColor.Magenta);
                    await foreach (var row in ProcessBucketDeepSpill(info.Name, group, stmt))
                    {
                        yield return row;
                    }
                }
                else if (useDeepSpill && IsPartitionReplayCompatible(group))
                {
                    _logger.WriteLine($"     * PARTITION-REPLAY-SPILL: Partition has {info.RowCount:N0} rows (threshold: {_context.WindowSpillThreshold:N0}). Processing via two-pass streaming state.", ConsoleColor.Magenta);
                    await foreach (var row in ProcessBucketPartitionReplaySpill(info.Name, group))
                    {
                        yield return row;
                    }
                }
                else
                {
                    var (bucketRows, bucketLease) = await LoadBucketWithAdmissionAsync(info.Name, ceiling);
                    using (bucketLease)
                    {
                        if (bucketRows.Count > 0)
                        {
                            var groupStmt = new SelectStatement(group.Columns, null, stmt.FromTable, new List<JoinClause>(), null, null, null, group.Signature.OrderBy);
                            var processedRows = await _inMemoryEngine.ApplyWindowFunctions(bucketRows, groupStmt);
                            foreach (var row in processedRows) yield return row;
                        }
                    }
                }
            }
        }
        finally
        {
            foreach (var info in partitionInfos)
            {
                try
                {
                    _context.SpillStore.DeleteChunk(info.Name);
                }
                catch (Exception ex)
                {
                    _logger.Warning($"Error cleaning up external window partition {info.Name}: {ex.Message}");
                }
            }
        }
    }

    private record PartitionInfo(string Name, long RowCount, long EstimatedBytes);

    private enum WindowFamily
    {
        DeepSpill,
        Lead,
        Distribution,
        PartitionReplay,
        Fallback
    }

    private List<WindowGroup> BuildWindowGroups(List<FunctionCallExpression> allWindowCalls)
    {
        var bySignature = new List<WindowGroup>();
        foreach (var f in allWindowCalls)
        {
            var sig = new WindowSignature(f.Window!.PartitionBy, f.Window.OrderBy);
            var group = bySignature.FirstOrDefault(g => g.Signature.Equals(sig));
            if (group == null)
            {
                group = new WindowGroup(sig);
                bySignature.Add(group);
            }
            group.Columns.Add(new SelectColumn(f));
        }

        var result = new List<WindowGroup>(bySignature.Count);
        foreach (var group in bySignature)
        {
            if (IsOrderedPartitionValueReplayCompatible(group)
                || IsDistributionReplayCompatible(group)
                || IsLeadSpillCompatible(group)
                || IsDeepSpillCompatible(group)
                || IsPartitionReplayCompatible(group))
            {
                result.Add(group);
                continue;
            }

            // Mixed window families on the same PARTITION/ORDER signature: split into compatible
            // streaming passes so supported functions stay bounded instead of forcing bucket ToList.
            var byFamily = new Dictionary<WindowFamily, WindowGroup>();
            foreach (var col in group.Columns)
            {
                var family = ClassifyFunction((FunctionCallExpression)col.Expression);
                if (!byFamily.TryGetValue(family, out var subGroup))
                {
                    subGroup = new WindowGroup(group.Signature);
                    byFamily[family] = subGroup;
                    result.Add(subGroup);
                }
                subGroup.Columns.Add(col);
            }
        }
        return result;
    }

    private WindowFamily ClassifyFunction(FunctionCallExpression f)
    {
        var single = new WindowGroup(new WindowSignature(f.Window?.PartitionBy, f.Window?.OrderBy));
        single.Columns.Add(new SelectColumn(f));

        if (IsDeepSpillCompatible(single)) return WindowFamily.DeepSpill;
        if (IsLeadSpillCompatible(single)) return WindowFamily.Lead;
        if (IsDistributionReplayCompatible(single)) return WindowFamily.Distribution;
        if (IsPartitionReplayCompatible(single)) return WindowFamily.PartitionReplay;
        return WindowFamily.Fallback;
    }

    private async Task<(List<Row> Rows, IMemoryGrantLease Lease)> LoadBucketWithAdmissionAsync(string name, long ceiling)
    {
        var arbiter = _context.MemoryArbiter ?? MemoryGrantArbiter.Shared;
        var lease = arbiter.AcquireLease();
        var rows = new List<Row>();
        long bufferedBytes = 0;
        try
        {
            await foreach (var row in ReadPartitionStream(name))
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                bufferedBytes = checked(bufferedBytes + row.EstimateHeapBytes());
                bool overCeiling = ceiling > 0 && bufferedBytes > ceiling;
                bool overArbiter = lease.RegisterAndCheckSpill(bufferedBytes);
                if (overCeiling || overArbiter)
                {
                    var effectiveLimit = ceiling > 0 ? ceiling : arbiter.TotalBudgetBytes;
                    MemoryGovernor.EnforcePolicy(
                        _context,
                        $"Window fallback bucket '{name}' exceeded memory grant ({bufferedBytes:N0} bytes > {effectiveLimit:N0} bytes) " +
                        "and has no bounded streaming spill path. Increase Engine:TotalMemoryGrantMB / OperatorMemoryGrantMB, " +
                        "add PARTITION BY keys, or set Engine:MemoryGovernorPolicy = SpillOnly.");
                }
                rows.Add(row);
            }
            return (rows, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private bool IsDeepSpillCompatible(WindowGroup group)
    {
        return group.Columns.All(c =>
            c.Expression is FunctionCallExpression f &&
            (new[] { "ROW_NUMBER", "RANK", "DENSE_RANK" }.Contains(f.FunctionName.ToUpperInvariant())
                || IsRunningAggregateCompatible(f)
                || IsSlidingAggregateCompatible(f)
                || IsBoundedValueCompatible(f)));
    }

    private static bool IsLeadSpillCompatible(WindowGroup group)
    {
        return group.Signature.OrderBy is { Count: > 0 }
            && group.Columns.All(c =>
                c.Expression is FunctionCallExpression f
                && f.FunctionName.Equals("LEAD", StringComparison.OrdinalIgnoreCase)
                && !f.IgnoreNulls
                && f.Arguments.Count is >= 1 and <= 3
                && TryGetOffset(f, out _));
    }

    private static bool IsDistributionReplayCompatible(WindowGroup group)
    {
        return group.Signature.OrderBy is { Count: > 0 }
            && group.Columns.All(c =>
            {
                if (c.Expression is not FunctionCallExpression f) return false;
                return f.FunctionName.ToUpperInvariant() switch
                {
                    "PERCENT_RANK" => f.Arguments.Count == 0,
                    "CUME_DIST" => f.Arguments.Count == 0,
                    "NTILE" => f.Arguments.Count == 1 && TryGetPositiveLiteral(f.Arguments[0], out _),
                    _ => false
                };
            });
    }

    private static bool IsOrderedPartitionValueReplayCompatible(WindowGroup group)
    {
        return group.Signature.OrderBy is { Count: > 0 }
            && group.Columns.All(c =>
                c.Expression is FunctionCallExpression f
                && f.FunctionName.ToUpperInvariant() is "FIRST_VALUE" or "LAST_VALUE"
                && !f.IgnoreNulls
                && f.Arguments.Count == 1
                && f.Filter == null
                && IsDefaultRunningFrame(f.Window?.Frame));
    }

    // No frame clause, or the frame the parser adds for a bare ORDER BY.
    private static bool IsDefaultRunningFrame(WindowFrame? frame)
    {
        return frame == null
            || (frame.Type == WindowFrameType.RANGE
                && frame.StartBound == WindowFrameBoundType.UNBOUNDED_PRECEDING
                && frame.EndBound is null or WindowFrameBoundType.CURRENT_ROW
                && frame.Exclusion == WindowFrameExclusion.NoOthers);
    }

    private static bool IsBoundedValueCompatible(FunctionCallExpression f)
    {
        return f.FunctionName.ToUpperInvariant() switch
        {
            "FIRST_VALUE" => f.Arguments.Count == 1
                && f.Filter == null
                && (!f.IgnoreNulls || f.Window?.OrderBy is { Count: > 0 })
                && (IsDefaultRunningFrame(f.Window?.Frame) || IsCumulativeRowsFrame(f.Window?.Frame)),
            "LAST_VALUE" => f.Arguments.Count == 1
                && f.Filter == null
                && f.Window?.OrderBy is { Count: > 0 }
                && (IsDefaultRunningFrame(f.Window?.Frame) || IsCumulativeRowsFrame(f.Window?.Frame)),
            "LAG" => f.Arguments.Count is >= 1 and <= 3 && TryGetLagOffset(f, out _),
            "NTH_VALUE" => IsCumulativeRowsFrame(f.Window?.Frame)
                && !f.IgnoreNulls
                && f.Arguments.Count == 2
                && TryGetPositiveLiteral(f.Arguments[1], out _),
            _ => false
        };
    }

    private static bool IsCumulativeRowsFrame(WindowFrame? frame)
    {
        return frame != null
            && frame.Type == WindowFrameType.ROWS
            && frame.StartBound == WindowFrameBoundType.UNBOUNDED_PRECEDING
            && frame.EndBound is null or WindowFrameBoundType.CURRENT_ROW
            && frame.Exclusion == WindowFrameExclusion.NoOthers;
    }

    private static bool TryGetPositiveLiteral(Expression expression, out int value)
    {
        value = 0;
        if (expression is not LiteralExpression literal) return false;
        try
        {
            value = Convert.ToInt32(literal.Value);
            return value > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetNonNegativeLiteral(Expression? expression, out int value)
    {
        value = 0;
        if (expression is not LiteralExpression literal) return false;
        try
        {
            value = Convert.ToInt32(literal.Value);
            return value >= 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetLagOffset(FunctionCallExpression f, out int offset)
        => TryGetOffset(f, out offset);

    private static bool TryGetOffset(FunctionCallExpression f, out int offset)
    {
        offset = 1;
        if (f.Arguments.Count < 2) return true;
        if (f.Arguments[1] is not LiteralExpression literal) return false;
        try
        {
            offset = Convert.ToInt32(literal.Value);
            return offset >= 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRunningAggregateCompatible(FunctionCallExpression f)
    {
        // COMPAT_BREAK: 0.23.0 — RANGE now uses bounded peer replay instead of materializing the bucket.
        if (f.Window == null || f.IsDistinct
            || (!IsCumulativeRowsFrame(f.Window.Frame)
                && !(f.Window.OrderBy is { Count: > 0 } && IsDefaultRunningFrame(f.Window.Frame))))
            return false;

        return f.FunctionName.ToUpperInvariant() switch
        {
            "COUNT" => f.Arguments.Count <= 1,
            "SUM" or "AVG" or "MIN" or "MAX" => f.Arguments.Count == 1,
            _ => false
        };
    }

    private static bool IsSlidingAggregateCompatible(FunctionCallExpression f)
    {
        if (f.Window?.Frame is not WindowFrame frame) return false;
        if (f.IsDistinct
            || frame.Type != WindowFrameType.ROWS
            || frame.StartBound != WindowFrameBoundType.PRECEDING
            || !TryGetNonNegativeLiteral(frame.StartValue, out _)
            || frame.EndBound is not null and not WindowFrameBoundType.CURRENT_ROW
            || frame.Exclusion != WindowFrameExclusion.NoOthers)
            return false;

        return f.FunctionName.ToUpperInvariant() switch
        {
            "COUNT" => f.Arguments.Count <= 1,
            "SUM" or "AVG" or "MIN" or "MAX" => f.Arguments.Count == 1,
            _ => false
        };
    }

    private static bool IsPartitionReplayCompatible(WindowGroup group)
    {
        return group.Columns.All(c =>
        {
            if (c.Expression is not FunctionCallExpression f || f.Window == null) return false;
            if (f.IsDistinct || f.Window.Frame != null || f.Window.OrderBy.Count > 0) return false;

            var name = f.FunctionName.ToUpperInvariant();
            return name switch
            {
                "COUNT" => f.Arguments.Count <= 1,
                "SUM" or "AVG" or "MIN" or "MAX" => f.Arguments.Count == 1,
                "FIRST_VALUE" or "LAST_VALUE" => f.Arguments.Count == 1 && f.Filter == null && !f.IgnoreNulls,
                _ => false
            };
        });
    }

    /// <summary>
    /// Two passes over one spill bucket: scan it to fold each partition's aggregate, then replay it
    /// writing each row the aggregate belonging to <b>its own</b> partition.
    ///
    /// <para>Buckets are hash partitions, so a bucket holds every row whose partition key hashed
    /// there — which for a PARTITION BY of higher cardinality than the bucket count is many
    /// partitions, not one. Folding the bucket into a single aggregate and stamping it on every row
    /// made <c>COUNT(*) OVER (PARTITION BY k)</c> report the bucket's row count, silently.</para>
    /// </summary>
    private async IAsyncEnumerable<Row> ProcessBucketPartitionReplaySpill(string name, WindowGroup group)
    {
        var results = await TryScanPartitionReplayBatches(name, group);
        results ??= await ScanPartitionReplayRows(name, group);

        await foreach (var row in ReadPartitionStream(name))
        {
            var key = await PartitionReplayKeyAsync(row, group);
            if (!results.TryGetValue(key, out var values))
            {
                // The replay pass saw a partition the scan pass did not. That can only mean the two
                // derived keys differently, which would silently hand this row another partition's
                // aggregate -- the defect this method was rewritten to remove.
                throw new ETL_SQL.Core.Common.Exceptions.ExecutionException(
                    $"Window partition replay found no aggregate for a row's partition in bucket '{name}'. " +
                    "The scan and replay passes disagree on the partition key.");
            }
            foreach (var (resultKey, value) in values)
                row[resultKey] = value;
            yield return row;
        }
    }

    private static readonly CompoundKey EmptyPartitionReplayKey = new(Array.Empty<object?>());

    private async Task<CompoundKey> PartitionReplayKeyAsync(Row row, WindowGroup group)
    {
        if (group.Signature.PartitionBy is not { Count: > 0 } partitionBy) return EmptyPartitionReplayKey;

        var values = new object?[partitionBy.Count];
        for (var i = 0; i < partitionBy.Count; i++)
            values[i] = NormalizePartitionReplayKeyPart(await _context.EvaluateValue(partitionBy[i], row));
        return CompoundKey.CreateJoinKey(_context.CaseSensitiveComparison, values);
    }

    private static object? NormalizePartitionReplayKeyPart(object? value) => value switch
    {
        null or DBNull => null,
        byte[] bytes => new BinaryPartitionKey(bytes),
        _ => value
    };

    private sealed class BinaryPartitionKey(byte[] bytes) : IEquatable<BinaryPartitionKey>
    {
        private readonly byte[] _bytes = bytes;

        public bool Equals(BinaryPartitionKey? other) =>
            other is not null && _bytes.AsSpan().SequenceEqual(other._bytes);

        public override bool Equals(object? obj) => obj is BinaryPartitionKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.AddBytes(_bytes);
            return hash.ToHashCode();
        }
    }

    /// <summary>
    /// Columnar fast path for the scan pass, folding one accumulator set per partition key.
    /// Returns null — falling back to the row scan — when the bucket is not columnar, when a
    /// function's argument cannot be read from a batch, or when a partition expression is not a
    /// plain column this batch carries, since the key cannot be built by ordinal then.
    /// </summary>
    private async Task<Dictionary<CompoundKey, Dictionary<string, object?>>?> TryScanPartitionReplayBatches(
        string name,
        WindowGroup group)
    {
        var functions = group.Columns.Select(column => (FunctionCallExpression)column.Expression).ToList();
        if (functions.Any(function => function.Filter != null || !TryGetBatchArgument(function, out _)))
            return null;

        var partitionBy = group.Signature.PartitionBy ?? new List<Expression>();
        var partitionColumns = new List<string>(partitionBy.Count);
        foreach (var expression in partitionBy)
        {
            if (expression is not IdentifierExpression identifier) return null;
            partitionColumns.Add(identifier.Name.Split('.').Last());
        }

        var aggregateFunctions = functions.Where(IsPartitionAggregate).ToList();
        var valueFunctions = functions
            .Where(function => function.FunctionName.Equals("FIRST_VALUE", StringComparison.OrdinalIgnoreCase)
                || function.FunctionName.Equals("LAST_VALUE", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var states = new Dictionary<CompoundKey, PartitionReplayState>();
        long scannedRows = 0;

        await using var reader = await _context.SpillStore.CreateReaderAsync(name);
        if (reader is not IColumnarSpillReader columnarReader) return null;

        await foreach (var batch in columnarReader.AsColumnBatchesAsync())
        {
            using (batch)
            {
                var plan = RowPacker.BatchColumnPlan.For(batch);

                int? Ordinal(FunctionCallExpression function)
                {
                    if (!TryGetBatchArgument(function, out var argument) || argument == null) return null;
                    return batch.Schema.GetOrdinal(argument);
                }

                var aggregateOrdinals = aggregateFunctions.Select(Ordinal).ToArray();
                var valueOrdinals = valueFunctions.Select(function => Ordinal(function)!.Value).ToArray();

                var partitionOrdinals = new int[partitionColumns.Count];
                for (var i = 0; i < partitionColumns.Count; i++)
                {
                    var ordinal = batch.Schema.GetOrdinal(partitionColumns[i]);
                    if (ordinal < 0) return null;
                    partitionOrdinals[i] = ordinal;
                }

                for (var rowIndex = 0; rowIndex < batch.RowCount; rowIndex++)
                {
                    var key = BatchPartitionReplayKey(batch, plan, partitionOrdinals, rowIndex, _context.CaseSensitiveComparison);
                    if (!states.TryGetValue(key, out var state))
                        states[key] = state = new PartitionReplayState(aggregateFunctions.Count);

                    for (var i = 0; i < aggregateFunctions.Count; i++)
                    {
                        var function = aggregateFunctions[i];
                        var value = aggregateOrdinals[i] is { } ordinal
                            ? RowPacker.ReadBatchScalar(plan, ordinal, rowIndex)
                            : null;
                        state.Accumulators[i].Add(function.FunctionName, value, _context, IsCountStar(function));
                    }

                    for (var i = 0; i < valueFunctions.Count; i++)
                    {
                        var function = valueFunctions[i];
                        var resultKey = WindowResultKey(function);
                        var value = RowPacker.ReadBatchScalar(plan, valueOrdinals[i], rowIndex);
                        if (function.FunctionName.Equals("LAST_VALUE", StringComparison.OrdinalIgnoreCase)
                            || !state.Values.ContainsKey(resultKey))
                            state.Values[resultKey] = value;
                    }
                }
                scannedRows += batch.RowCount;
            }
        }

        ColumnarWindowScanRows += scannedRows;
        return Materialize(states, aggregateFunctions);
    }

    private static CompoundKey BatchPartitionReplayKey(
        ColumnBatch batch,
        RowPacker.BatchColumnPlan plan,
        int[] ordinals,
        int rowIndex,
        bool caseSensitive)
    {
        if (ordinals.Length == 0) return EmptyPartitionReplayKey;
        var values = new object?[ordinals.Length];
        for (var i = 0; i < ordinals.Length; i++)
            values[i] = NormalizePartitionReplayKeyPart(RowPacker.ReadBatchScalar(plan, ordinals[i], rowIndex));
        return CompoundKey.CreateJoinKey(caseSensitive, values);
    }

    private static bool TryGetBatchArgument(FunctionCallExpression function, out string? argument)
    {
        argument = null;
        if (IsCountStar(function)) return true;
        if (function.Arguments.Count != 1 || function.Arguments[0] is not IdentifierExpression identifier)
            return false;
        argument = identifier.Name.Split('.').Last();
        return argument != "*";
    }

    /// <summary>Row-based scan pass; the fallback whenever the columnar one cannot apply.</summary>
    private async Task<Dictionary<CompoundKey, Dictionary<string, object?>>> ScanPartitionReplayRows(
        string name,
        WindowGroup group)
    {
        var functions = group.Columns.Select(column => (FunctionCallExpression)column.Expression).ToList();
        var aggregateFunctions = functions.Where(IsPartitionAggregate).ToList();
        var states = new Dictionary<CompoundKey, PartitionReplayState>();

        await foreach (var row in ReadPartitionStream(name))
        {
            var key = await PartitionReplayKeyAsync(row, group);
            if (!states.TryGetValue(key, out var state))
                states[key] = state = new PartitionReplayState(aggregateFunctions.Count);

            state.FirstRow ??= row;
            state.LastRow = row;

            for (var i = 0; i < aggregateFunctions.Count; i++)
            {
                var function = aggregateFunctions[i];
                if (function.Filter != null && !await _context.EvaluateCondition(function.Filter, row))
                    continue;

                object? value = null;
                if (function.Arguments.Count > 0)
                    value = await _context.EvaluateValue(function.Arguments[0], row);

                state.Accumulators[i].Add(function.FunctionName, value, _context, IsCountStar(function));
            }
        }

        foreach (var state in states.Values)
        {
            foreach (var function in functions)
            {
                var sourceRow = function.FunctionName.Equals("FIRST_VALUE", StringComparison.OrdinalIgnoreCase)
                    ? state.FirstRow
                    : function.FunctionName.Equals("LAST_VALUE", StringComparison.OrdinalIgnoreCase)
                        ? state.LastRow
                        : null;
                if (sourceRow != null)
                    state.Values[WindowResultKey(function)] =
                        await _context.EvaluateValue(function.Arguments[0], sourceRow);
            }
        }

        return Materialize(states, aggregateFunctions);
    }

    private static Dictionary<CompoundKey, Dictionary<string, object?>> Materialize(
        Dictionary<CompoundKey, PartitionReplayState> states,
        List<FunctionCallExpression> aggregateFunctions)
    {
        var results = new Dictionary<CompoundKey, Dictionary<string, object?>>();
        foreach (var (key, state) in states)
        {
            for (var i = 0; i < aggregateFunctions.Count; i++)
            {
                var function = aggregateFunctions[i];
                state.Values[WindowResultKey(function)] =
                    state.Accumulators[i].GetValue(function.FunctionName);
            }
            results[key] = state.Values;
        }
        return results;
    }

    private static string WindowResultKey(FunctionCallExpression function) =>
        $"WINDOW_{function.ToSql().ToUpperInvariant()}";

    /// <summary>One partition's folded state within a bucket.</summary>
    private sealed class PartitionReplayState
    {
        public PartitionReplayState(int aggregateCount)
        {
            Accumulators = new StreamingWindowAggregate[aggregateCount];
            for (var i = 0; i < aggregateCount; i++) Accumulators[i] = new StreamingWindowAggregate();
        }

        public StreamingWindowAggregate[] Accumulators { get; }
        public Dictionary<string, object?> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Row? FirstRow { get; set; }
        public Row? LastRow { get; set; }
    }


    private static bool IsPartitionAggregate(FunctionCallExpression f)
    {
        return f.FunctionName.ToUpperInvariant() is "COUNT" or "SUM" or "AVG" or "MIN" or "MAX";
    }

    private static bool IsCountStar(FunctionCallExpression f)
        => f.FunctionName.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
            && (f.Arguments.Count == 0
                || f.Arguments[0] is IdentifierExpression id && id.Name == "*");

    private sealed class StreamingWindowAggregate
    {
        private long _count;
        private long _nonNullCount;
        private decimal _sum;
        private bool _isFloat;
        private object? _min;
        private object? _max;

        public void Add(string functionName, object? value, IExecutionContext context, bool countStar)
        {
            var name = functionName.ToUpperInvariant();
            if (name == "COUNT")
            {
                if (countStar || value is not null and not DBNull)
                    _count++;
                return;
            }

            if (value is null or DBNull) return;

            _nonNullCount++;
            switch (name)
            {
                case "SUM":
                case "AVG":
                    _sum += NumericResult.Operand(value);
                    _isFloat |= NumericResult.IsFloat(value);
                    break;
                case "MIN":
                    if (_min == null || context.CompareConstants(value, _min) < 0)
                        _min = value;
                    break;
                case "MAX":
                    if (_max == null || context.CompareConstants(value, _max) > 0)
                        _max = value;
                    break;
            }
        }

        public object? GetValue(string functionName)
        {
            return functionName.ToUpperInvariant() switch
            {
                "COUNT" => (decimal)_count,
                "SUM" => _nonNullCount == 0 ? null : NumericResult.Of(_sum, _isFloat),
                "AVG" => GetAverage(),
                "MIN" => _min,
                "MAX" => _max,
                _ => null
            };
        }

        private object? GetAverage()
        {
            if (_nonNullCount == 0) return null;
            return NumericResult.Average(_sum, _nonNullCount, _isFloat);
        }
    }

    private sealed class SlidingWindowAggregate
    {
        private readonly Queue<(long Sequence, bool Included, object? Value)> _values = new();
        private readonly LinkedList<(long Sequence, object Value)> _minimums = new();
        private readonly LinkedList<(long Sequence, object Value)> _maximums = new();
        private long _sequence;
        private long _count;
        private long _nonNullCount;
        private decimal _sum;
        private bool _isFloat;

        public void Add(string functionName, object? value, bool included, bool countStar, int windowSize, IExecutionContext context)
        {
            var sequence = _sequence++;
            _values.Enqueue((sequence, included, value));
            Apply(functionName, value, included, countStar, 1);
            if (included && value is not null and not DBNull)
            {
                if (functionName.Equals("MIN", StringComparison.OrdinalIgnoreCase))
                {
                    while (_minimums.Last != null && context.CompareConstants(_minimums.Last.Value.Value, value) >= 0)
                        _minimums.RemoveLast();
                    _minimums.AddLast((sequence, value));
                }
                else if (functionName.Equals("MAX", StringComparison.OrdinalIgnoreCase))
                {
                    while (_maximums.Last != null && context.CompareConstants(_maximums.Last.Value.Value, value) <= 0)
                        _maximums.RemoveLast();
                    _maximums.AddLast((sequence, value));
                }
            }
            if (_values.Count > windowSize)
            {
                var removed = _values.Dequeue();
                Apply(functionName, removed.Value, removed.Included, countStar, -1);
                if (_minimums.First?.Value.Sequence == removed.Sequence)
                    _minimums.RemoveFirst();
                if (_maximums.First?.Value.Sequence == removed.Sequence)
                    _maximums.RemoveFirst();
            }
        }

        public object? GetValue(string functionName)
        {
            return functionName.ToUpperInvariant() switch
            {
                "COUNT" => (decimal)_count,
                "SUM" => _nonNullCount == 0 ? null : NumericResult.Of(_sum, _isFloat),
                "AVG" => GetAverage(),
                "MIN" => _minimums.First?.Value.Value,
                "MAX" => _maximums.First?.Value.Value,
                _ => null
            };
        }

        private void Apply(string functionName, object? value, bool included, bool countStar, int direction)
        {
            if (!included) return;
            if (functionName.Equals("COUNT", StringComparison.OrdinalIgnoreCase))
            {
                if (countStar || value is not null and not DBNull)
                    _count += direction;
                return;
            }
            if (value is null or DBNull) return;
            _nonNullCount += direction;
            _sum += direction * NumericResult.Operand(value);
            _isFloat |= NumericResult.IsFloat(value);
        }

        private object? GetAverage()
        {
            if (_nonNullCount == 0) return null;
            return NumericResult.Average(_sum, _nonNullCount, _isFloat);
        }
    }

    private IAsyncEnumerable<Row> ProcessBucketDeepSpill(string name, WindowGroup group, SelectStatement stmt)
    {
        var sortCriteria = BuildSortCriteria(group);
        var sorted = sortCriteria.Count > 0
            ? _sortEngine.SortSpillChunkAsync(name, sortCriteria)
            : ReadPartitionStream(name);
        return ProcessBucketDeepSpillStream(sorted, group, stmt, alreadySorted: sortCriteria.Count > 0);
    }

    private static List<OrderByClause> BuildSortCriteria(WindowGroup group)
    {
        var sortCriteria = new List<OrderByClause>();
        if (group.Signature.PartitionBy != null)
        {
            foreach (var p in group.Signature.PartitionBy)
                sortCriteria.Add(new OrderByClause(p, false));
        }
        if (group.Signature.OrderBy != null)
        {
            sortCriteria.AddRange(group.Signature.OrderBy);
        }
        return sortCriteria;
    }

    private async IAsyncEnumerable<Row> ProcessBucketDeepSpillStream(
        IAsyncEnumerable<Row> bucketRows,
        WindowGroup group,
        SelectStatement stmt,
        bool alreadySorted = false)
    {
        if (!alreadySorted)
        {
            var sortCriteria = BuildSortCriteria(group);
            if (sortCriteria.Count > 0)
            {
                bucketRows = _sortEngine.SortStreamAsync(bucketRows, sortCriteria);
            }
        }

        int rowNumber = 0;
        int currentRank = 1;
        int currentDenseRank = 1;
        Row? prevRow = null;
        var runningAggregates = new Dictionary<string, StreamingWindowAggregate>(StringComparer.OrdinalIgnoreCase);
        var slidingAggregates = new Dictionary<string, SlidingWindowAggregate>(StringComparer.OrdinalIgnoreCase);
        var rangeRunningFuncs = group.Columns
            .Select(c => (FunctionCallExpression)c.Expression)
            .Where(f => IsRunningAggregateCompatible(f)
                && (f.Window?.Frame == null || f.Window.Frame.Type == WindowFrameType.RANGE))
            .ToList();
        // The value for all rows with the same key: LAST_VALUE, and FIRST_VALUE when it ignores nulls,
        // because the first known value can be in a later row of the same key.
        var rangeLastValueFuncs = group.Columns
            .Select(c => (FunctionCallExpression)c.Expression)
            .Where(f => (f.FunctionName.Equals("LAST_VALUE", StringComparison.OrdinalIgnoreCase)
                    || (f.IgnoreNulls && f.FunctionName.Equals("FIRST_VALUE", StringComparison.OrdinalIgnoreCase)))
                && f.Filter == null
                && f.Window?.OrderBy is { Count: > 0 }
                && IsDefaultRunningFrame(f.Window?.Frame))
            .ToList();
        await using var peerBuffer = (rangeRunningFuncs.Count > 0 || rangeLastValueFuncs.Count > 0)
            ? new WindowPeerBuffer(this)
            : null;
        Row? lastPeerRow = null;
        var maxLagOffset = group.Columns
            .Select(c => (FunctionCallExpression)c.Expression)
            .Where(f => f.FunctionName.Equals("LAG", StringComparison.OrdinalIgnoreCase) && !f.IgnoreNulls)
            .Select(f => TryGetLagOffset(f, out var offset) ? offset : 0)
            .DefaultIfEmpty(0)
            .Max();
        var lagHistory = new Queue<Row>(Math.Max(1, maxLagOffset));
        Row? firstPartitionRow = null;
        var nthRows = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
        // IGNORE NULLS: the known values that a later row can still need, for each call.
        var knownValues = new Dictionary<FunctionCallExpression, Queue<object>>(ReferenceEqualityComparer.Instance);
        // Per-column names computed once, not per row (ToSql + upper-casing per row per column was
        // the largest string allocation of a spilled window).
        var columnFuncs = group.Columns.Select(c => (FunctionCallExpression)c.Expression).ToArray();
        var upperNames = columnFuncs.Select(c => c.FunctionName.ToUpperInvariant()).ToArray();
        var sqlKeys = columnFuncs.Select(c => c.ToSql().ToUpperInvariant()).ToArray();
        var resultKeys = sqlKeys.Select(k => $"WINDOW_{k}").ToArray();
        var results = new object?[columnFuncs.Length];
        TableSchema? resultSource = null;
        TableSchema? resultSchema = null;

        int partKeyCount = group.Signature.PartitionBy?.Count ?? 0;
        bool needsPeerTracking = peerBuffer != null
            || Array.Exists(upperNames, static n => n is "RANK" or "DENSE_RANK");
        int orderKeyCount = needsPeerTracking ? (group.Signature.OrderBy?.Count ?? 0) : 0;

        var partCompiled = partKeyCount > 0 ? new RowExpressionCompiler.RowValue?[partKeyCount] : null;
        for (int k = 0; k < partKeyCount; k++)
            partCompiled![k] = RowExpressionCompiler.TryCompileValue(_context, group.Signature.PartitionBy![k], out var fn) ? fn : null;

        var orderCompiled = orderKeyCount > 0 ? new RowExpressionCompiler.RowValue?[orderKeyCount] : null;
        for (int k = 0; k < orderKeyCount; k++)
            orderCompiled![k] = RowExpressionCompiler.TryCompileValue(_context, group.Signature.OrderBy![k].Expression, out var fn) ? fn : null;

        // Reuse two small key buffers by swapping each row instead of allocating per-row object?[] arrays.
        var currentPartitionKeys = partKeyCount > 0 ? new object?[partKeyCount] : Array.Empty<object?>();
        var prevPartitionKeys = partKeyCount > 0 ? new object?[partKeyCount] : Array.Empty<object?>();
        var currentSortKeys = orderKeyCount > 0 ? new object?[orderKeyCount] : Array.Empty<object?>();
        var prevSortKeys = orderKeyCount > 0 ? new object?[orderKeyCount] : Array.Empty<object?>();

        await foreach (var row in bucketRows)
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            for (int k = 0; k < partKeyCount; k++)
            {
                currentPartitionKeys[k] = partCompiled![k] != null
                    ? partCompiled[k]!(row)
                    : await _context.EvaluateValue(group.Signature.PartitionBy![k], row);
            }

            for (int k = 0; k < orderKeyCount; k++)
            {
                currentSortKeys[k] = orderCompiled![k] != null
                    ? orderCompiled[k]!(row)
                    : await _context.EvaluateValue(group.Signature.OrderBy![k].Expression, row);
            }

            bool partitionChanged = false;
            if (prevRow != null && partKeyCount > 0)
            {
                for (int k = 0; k < partKeyCount; k++)
                {
                    if (_context.CompareConstants(currentPartitionKeys[k], prevPartitionKeys[k]) != 0)
                    {
                        partitionChanged = true;
                        break;
                    }
                }
            }

            bool samePeer = true;
            if (prevRow != null && !partitionChanged && orderKeyCount > 0)
            {
                for (int k = 0; k < orderKeyCount; k++)
                {
                    if (_context.CompareConstants(currentSortKeys[k], prevSortKeys[k]) != 0)
                    {
                        samePeer = false;
                        break;
                    }
                }
            }

            if (peerBuffer is { Count: > 0 } && (partitionChanged || !samePeer))
            {
                await foreach (var buffered in FlushDeepSpillPeerBufferAsync(
                    peerBuffer, rangeRunningFuncs, rangeLastValueFuncs, runningAggregates, knownValues, lastPeerRow!))
                    yield return buffered;
                await peerBuffer.ClearAsync();
                lastPeerRow = null;
            }

            if (partitionChanged || prevRow == null)
            {
                rowNumber = 1;
                currentRank = 1;
                currentDenseRank = 1;
                runningAggregates.Clear();
                slidingAggregates.Clear();
                lagHistory.Clear();
                firstPartitionRow = row;
                nthRows.Clear();
                knownValues.Clear();
            }
            else
            {
                rowNumber++;
                if (!samePeer)
                {
                    currentDenseRank++;
                    currentRank = rowNumber;
                }
            }

            for (int ci = 0; ci < columnFuncs.Length; ci++)
            {
                var f = columnFuncs[ci];
                var name_func = upperNames[ci];
                object? winVal;
                if (f.IgnoreNulls)
                {
                    winVal = await NextIgnoringNulls(f, name_func, row, knownValues);
                }
                else if (IsRunningAggregateCompatible(f))
                {
                    var key = sqlKeys[ci];
                    if (!runningAggregates.TryGetValue(key, out var accumulator))
                    {
                        accumulator = new StreamingWindowAggregate();
                        runningAggregates[key] = accumulator;
                    }

                    if (f.Filter == null || await _context.EvaluateCondition(f.Filter, row))
                    {
                        object? value = null;
                        if (f.Arguments.Count > 0)
                            value = await _context.EvaluateValue(f.Arguments[0], row);
                        accumulator.Add(f.FunctionName, value, _context, IsCountStar(f));
                    }

                    winVal = accumulator.GetValue(f.FunctionName);
                }
                else if (IsSlidingAggregateCompatible(f))
                {
                    var key = sqlKeys[ci];
                    if (!slidingAggregates.TryGetValue(key, out var accumulator))
                    {
                        accumulator = new SlidingWindowAggregate();
                        slidingAggregates[key] = accumulator;
                    }
                    TryGetNonNegativeLiteral(f.Window!.Frame!.StartValue, out var preceding);
                    var included = f.Filter == null || await _context.EvaluateCondition(f.Filter, row);
                    object? value = null;
                    if (f.Arguments.Count > 0)
                        value = await _context.EvaluateValue(f.Arguments[0], row);
                    accumulator.Add(f.FunctionName, value, included, IsCountStar(f), preceding + 1, _context);
                    winVal = accumulator.GetValue(f.FunctionName);
                }
                else if (name_func == "FIRST_VALUE")
                {
                    winVal = firstPartitionRow != null
                        ? await _context.EvaluateValue(f.Arguments[0], firstPartitionRow)
                        : null;
                }
                else if (name_func == "LAST_VALUE")
                {
                    // RANGE default frame resolves at peer-group close; ROWS cumulative frame is the current row.
                    winVal = IsCumulativeRowsFrame(f.Window?.Frame)
                        ? await _context.EvaluateValue(f.Arguments[0], row)
                        : null;
                }
                else if (name_func == "LAG")
                {
                    TryGetLagOffset(f, out var offset);
                    if (offset == 0)
                    {
                        winVal = await _context.EvaluateValue(f.Arguments[0], row);
                    }
                    else if (lagHistory.Count >= offset)
                    {
                        var lagRow = lagHistory.ElementAt(lagHistory.Count - offset);
                        winVal = await _context.EvaluateValue(f.Arguments[0], lagRow);
                    }
                    else
                    {
                        winVal = f.Arguments.Count >= 3
                            ? await _context.EvaluateValue(f.Arguments[2], row)
                            : null;
                    }
                }
                else if (name_func == "NTH_VALUE")
                {
                    TryGetPositiveLiteral(f.Arguments[1], out var nth);
                    var key = sqlKeys[ci];
                    if (rowNumber == nth)
                        nthRows[key] = row;
                    winVal = nthRows.TryGetValue(key, out var nthRow)
                        ? await _context.EvaluateValue(f.Arguments[0], nthRow)
                        : null;
                }
                else
                {
                    winVal = name_func switch
                    {
                        "ROW_NUMBER" => (decimal)rowNumber,
                        "RANK" => (decimal)currentRank,
                        "DENSE_RANK" => (decimal)currentDenseRank,
                        _ => null
                    };
                }
                results[ci] = winVal;
            }

            var outRow = WithWindowResults(row, resultKeys, results, ref resultSource, ref resultSchema);

            if (peerBuffer != null)
            {
                await peerBuffer.AddAsync(outRow);
                lastPeerRow = outRow;
            }
            else
            {
                yield return outRow;
            }
            if (maxLagOffset > 0)
            {
                lagHistory.Enqueue(outRow);
                while (lagHistory.Count > maxLagOffset)
                    lagHistory.Dequeue();
            }
            prevRow = outRow;
            if (partKeyCount > 0)
                (prevPartitionKeys, currentPartitionKeys) = (currentPartitionKeys, prevPartitionKeys);
            if (orderKeyCount > 0)
                (prevSortKeys, currentSortKeys) = (currentSortKeys, prevSortKeys);
        }

        if (peerBuffer is { Count: > 0 })
        {
            await foreach (var buffered in FlushDeepSpillPeerBufferAsync(
                peerBuffer, rangeRunningFuncs, rangeLastValueFuncs, runningAggregates, knownValues, lastPeerRow!))
                yield return buffered;
        }
    }

    /// <summary>
    /// The result of FIRST_VALUE, LAST_VALUE or LAG with <c>IGNORE NULLS</c> for the next row in order. Keeps one known
    /// value, or as many as the offset of LAG.
    /// </summary>
    private async Task<object?> NextIgnoringNulls(
        FunctionCallExpression f, string name, Row row, Dictionary<FunctionCallExpression, Queue<object>> knownValues)
    {
        if (!knownValues.TryGetValue(f, out var known)) knownValues[f] = known = new Queue<object>();
        var value = await _context.EvaluateValue(f.Arguments[0], row);
        bool isKnown = value is not (null or DBNull);

        if (name == "LAG")
        {
            TryGetLagOffset(f, out var offset);
            if (offset == 0) return value;
            var result = known.Count == offset ? known.Peek()
                : f.Arguments.Count >= 3 ? await _context.EvaluateValue(f.Arguments[2], row) : null;
            if (isKnown)
            {
                if (known.Count == offset) known.Dequeue();
                known.Enqueue(value!);
            }
            return result;
        }

        if (isKnown && (name == "LAST_VALUE" || known.Count == 0))
        {
            known.Clear();
            known.Enqueue(value!);
        }
        return known.TryPeek(out var kept) ? kept : null;
    }

    /// <summary>
    /// Returns the row with the window results appended. A row held by its schema gets a copy over
    /// that schema plus the result columns, built once per input schema; any other row has the
    /// results set by name, as before.
    /// </summary>
    private static Row WithWindowResults(
        Row row,
        string[] resultKeys,
        object?[] results,
        ref TableSchema? source,
        ref TableSchema? extended)
    {
        var schema = row.Schema;
        if (schema != null && !row.HasDynamicColumns)
        {
            if (!ReferenceEquals(schema, source))
            {
                extended = null;
                var names = new List<string>(schema.ColumnCount + resultKeys.Length);
                for (int i = 0; i < schema.ColumnCount; i++) names.Add(schema.GetName(i));
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var clash = false;
                foreach (var key in resultKeys)
                {
                    if (schema.GetIndex(key) >= 0 || !seen.Add(key)) { clash = true; break; }
                    names.Add(key);
                }
                if (!clash)
                {
                    extended = new TableSchema(names);
                    schema.CopyAliasesTo(extended);
                }
                source = schema;
            }

            if (extended != null)
            {
                int canonical = schema.ColumnCount;
                var values = new object?[canonical + results.Length];
                for (int i = 0; i < canonical; i++) values[i] = row[i];
                Array.Copy(results, 0, values, canonical, results.Length);
                return new Row(extended, values)
                {
                    MayLackColumns = row.MayLackColumns,
                    DataQualityReplayProvenance = row.DataQualityReplayProvenance,
                };
            }
        }

        for (int i = 0; i < resultKeys.Length; i++) row[resultKeys[i]] = results[i];
        return row;
    }

    private async IAsyncEnumerable<Row> FlushDeepSpillPeerBufferAsync(
        WindowPeerBuffer peerBuffer,
        List<FunctionCallExpression> rangeRunningFuncs,
        List<FunctionCallExpression> rangeLastValueFuncs,
        Dictionary<string, StreamingWindowAggregate> runningAggregates,
        Dictionary<FunctionCallExpression, Queue<object>> knownValues,
        Row lastPeerRow)
    {
        var lastValues = new (string Key, object? Value)[rangeLastValueFuncs.Count];
        for (int i = 0; i < rangeLastValueFuncs.Count; i++)
        {
            var lf = rangeLastValueFuncs[i];
            var value = !lf.IgnoreNulls ? await _context.EvaluateValue(lf.Arguments[0], lastPeerRow)
                : knownValues.TryGetValue(lf, out var known) && known.TryPeek(out var kept) ? kept : null;
            lastValues[i] = ($"WINDOW_{lf.ToSql().ToUpperInvariant()}", value);
        }

        var runningKeys = rangeRunningFuncs.Select(rf => rf.ToSql().ToUpperInvariant()).ToArray();
        var runningResultKeys = runningKeys.Select(k => $"WINDOW_{k}").ToArray();
        await foreach (var buffered in peerBuffer.ReadAsync())
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < rangeRunningFuncs.Count; i++)
                buffered[runningResultKeys[i]] = runningAggregates[runningKeys[i]].GetValue(rangeRunningFuncs[i].FunctionName);
            foreach (var (key, value) in lastValues)
                buffered[key] = value;
            yield return buffered;
        }
    }

    // RANGE and LAST_VALUE peer groups can span the entire partition (e.g. all-equal ordering
    // keys), so they must be bounded by both row threshold and byte grants.
    private sealed class WindowPeerBuffer(ExternalWindowEngine owner) : IAsyncDisposable
    {
        private readonly List<Row> _rows = [];
        private readonly int _limit = Math.Max(1, owner._context.WindowSpillThreshold);
        private readonly long _byteCeiling = MemoryGovernor.Ceiling(owner._context);
        private readonly IMemoryGrantArbiter _arbiter = owner._context.MemoryArbiter ?? MemoryGrantArbiter.Shared;
        private IMemoryGrantLease? _lease;
        private long _bufferedBytes;
        private string? _chunk;
        private ISpillWriter? _writer;
        public long Count { get; private set; }

        public async Task AddAsync(Row row)
        {
            if (_writer == null)
            {
                long rowBytes = row.EstimateHeapBytes();
                long prospective = checked(_bufferedBytes + rowBytes);
                _lease ??= _arbiter.AcquireLease();
                bool overRowCap = _rows.Count >= _limit;
                bool overByteCeiling = _byteCeiling > 0 && prospective > _byteCeiling;
                bool overSharedArbiter = _lease.RegisterAndCheckSpill(prospective);
                if (overRowCap || overByteCeiling || overSharedArbiter)
                {
                    _chunk = $"window_peers_{Guid.NewGuid():N}.tmp";
                    _writer = await owner._context.SpillStore.CreateWriterAsync(_chunk, _limit);
                    if (_rows.Count > 0)
                    {
                        await _writer.WriteRowsAsync(_rows);
                        _rows.Clear();
                    }
                    _bufferedBytes = 0;
                    _lease.Dispose();
                    _lease = null;
                }
                else
                {
                    _rows.Add(row);
                    _bufferedBytes = prospective;
                    Count++;
                    return;
                }
            }

            await _writer.WriteRowAsync(row);
            Count++;
        }

        public async IAsyncEnumerable<Row> ReadAsync()
        {
            if (_writer != null)
            {
                await _writer.DisposeAsync();
                _writer = null;
            }
            if (_chunk != null)
            {
                await foreach (var row in owner.ReadPartitionStream(_chunk))
                    yield return row;
            }
            else
            {
                foreach (var row in _rows) yield return row;
            }
        }

        public async ValueTask ClearAsync()
        {
            try
            {
                if (_writer != null) await _writer.DisposeAsync();
            }
            finally
            {
                _writer = null;
                _lease?.Dispose();
                _lease = null;
                _bufferedBytes = 0;
                _rows.Clear();
                Count = 0;
                if (_chunk != null)
                {
                    owner._context.SpillStore.DeleteChunk(_chunk);
                    _chunk = null;
                }
            }
        }

        public ValueTask DisposeAsync() => ClearAsync();
    }

    private async IAsyncEnumerable<Row> ProcessBucketLeadSpill(string name, WindowGroup group)
    {
        var sortCriteria = new List<OrderByClause>();
        if (group.Signature.PartitionBy != null)
        {
            foreach (var expression in group.Signature.PartitionBy)
                sortCriteria.Add(new OrderByClause(expression, false));
        }
        sortCriteria.AddRange(group.Signature.OrderBy!);

        var rows = _sortEngine.SortSpillChunkAsync(name, sortCriteria);
        var maxOffset = group.Columns
            .Select(c => (FunctionCallExpression)c.Expression)
            .Select(f => TryGetOffset(f, out var offset) ? offset : 0)
            .Max();
        var pending = new Queue<Row>(maxOffset + 1);
        object?[]? partitionKeys = null;

        await foreach (var row in rows)
        {
            var currentKeys = await EvaluatePartitionKeys(group.Signature.PartitionBy, row);
            if (partitionKeys != null && !PartitionKeysEqual(partitionKeys, currentKeys))
            {
                while (pending.Count > 0)
                    yield return await CompleteLeadRow(pending, group, useDefaults: true);
            }

            partitionKeys = currentKeys;
            pending.Enqueue(row);
            if (pending.Count > maxOffset)
                yield return await CompleteLeadRow(pending, group, useDefaults: false);
        }

        while (pending.Count > 0)
            yield return await CompleteLeadRow(pending, group, useDefaults: true);
    }

    private async IAsyncEnumerable<Row> ProcessBucketDistributionReplay(string name, WindowGroup group)
    {
        var sortedName = $"win_dist_{Guid.NewGuid():N}.tmp";
        var annotatedName = $"win_cume_{Guid.NewGuid():N}.tmp";
        var sortCriteria = new List<OrderByClause>();
        if (group.Signature.PartitionBy != null)
        {
            foreach (var expression in group.Signature.PartitionBy)
                sortCriteria.Add(new OrderByClause(expression, false));
        }
        sortCriteria.AddRange(group.Signature.OrderBy!);

        var partitionCounts = new List<long>();
        var hasCumeDist = group.Columns.Any(c =>
            ((FunctionCallExpression)c.Expression).FunctionName.Equals("CUME_DIST", StringComparison.OrdinalIgnoreCase));
        object?[]? previousPartitionKeys = null;
        try
        {
            await using (var writer = await _context.SpillStore.CreateWriterAsync(sortedName))
            {
                await foreach (var row in _sortEngine.SortSpillChunkAsync(name, sortCriteria))
                {
                    var keys = await EvaluatePartitionKeys(group.Signature.PartitionBy, row);
                    if (previousPartitionKeys == null || !PartitionKeysEqual(previousPartitionKeys, keys))
                        partitionCounts.Add(0);
                    partitionCounts[^1]++;
                    previousPartitionKeys = keys;
                    await writer.WriteRowAsync(row);
                }
            }

            IAsyncEnumerable<Row> replayRows = ReadPartitionStream(sortedName);
            if (hasCumeDist)
            {
                var reverseCriteria = new List<OrderByClause>();
                if (group.Signature.PartitionBy != null)
                {
                    foreach (var expression in group.Signature.PartitionBy)
                        reverseCriteria.Add(new OrderByClause(expression, false));
                }
                reverseCriteria.AddRange(group.Signature.OrderBy!.Select(c => c.Reversed()));

                var reversePartitionIndex = -1;
                long rowsSeen = 0;
                decimal currentCumeDist = 0m;
                previousPartitionKeys = null;
                object?[]? previousReverseSortKeys = null;
                await using (var writer = await _context.SpillStore.CreateWriterAsync(annotatedName))
                {
                    await foreach (var row in _sortEngine.SortSpillChunkAsync(sortedName, reverseCriteria))
                    {
                        var partitionKeys = await EvaluatePartitionKeys(group.Signature.PartitionBy, row);
                        var sortKeys = await EvaluateOrderKeys(group.Signature.OrderBy!, row);
                        if (previousPartitionKeys == null || !PartitionKeysEqual(previousPartitionKeys, partitionKeys))
                        {
                            reversePartitionIndex++;
                            rowsSeen = 0;
                            currentCumeDist = 0m;
                            previousReverseSortKeys = null;
                        }

                        var newPeer = previousReverseSortKeys == null
                            || !PartitionKeysEqual(previousReverseSortKeys, sortKeys);
                        var partitionCount = partitionCounts[reversePartitionIndex];
                        if (newPeer)
                            currentCumeDist = (decimal)(partitionCount - rowsSeen) / partitionCount;
                        foreach (var column in group.Columns)
                        {
                            var f = (FunctionCallExpression)column.Expression;
                            if (f.FunctionName.Equals("CUME_DIST", StringComparison.OrdinalIgnoreCase))
                                row[$"WINDOW_{f.ToSql().ToUpperInvariant()}"] = currentCumeDist;
                        }

                        await writer.WriteRowAsync(row);
                        rowsSeen++;
                        previousPartitionKeys = partitionKeys;
                        previousReverseSortKeys = sortKeys;
                    }
                }
                replayRows = _sortEngine.SortSpillChunkAsync(annotatedName, sortCriteria);
            }

            var partitionIndex = -1;
            long rowIndex = 0;
            long rank = 1;
            previousPartitionKeys = null;
            object?[]? previousSortKeys = null;
            await foreach (var row in replayRows)
            {
                var partitionKeys = await EvaluatePartitionKeys(group.Signature.PartitionBy, row);
                var sortKeys = await EvaluateOrderKeys(group.Signature.OrderBy!, row);
                if (previousPartitionKeys == null || !PartitionKeysEqual(previousPartitionKeys, partitionKeys))
                {
                    partitionIndex++;
                    rowIndex = 0;
                    rank = 1;
                    previousSortKeys = null;
                }
                else if (previousSortKeys != null && !PartitionKeysEqual(previousSortKeys, sortKeys))
                {
                    rank = rowIndex + 1;
                }

                var partitionCount = partitionCounts[partitionIndex];
                foreach (var column in group.Columns)
                {
                    var f = (FunctionCallExpression)column.Expression;
                    object? value;
                    if (f.FunctionName.Equals("PERCENT_RANK", StringComparison.OrdinalIgnoreCase))
                    {
                        value = partitionCount <= 1 ? 0m : (decimal)(rank - 1) / (partitionCount - 1);
                    }
                    else if (f.FunctionName.Equals("CUME_DIST", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    else
                    {
                        TryGetPositiveLiteral(f.Arguments[0], out var bucketCount);
                        var baseSize = partitionCount / bucketCount;
                        var extraRows = partitionCount % bucketCount;
                        value = baseSize == 0
                            ? (decimal)(rowIndex + 1)
                            : rowIndex < extraRows * (baseSize + 1)
                                ? (decimal)(rowIndex / (baseSize + 1) + 1)
                                : (decimal)((rowIndex - extraRows * (baseSize + 1)) / baseSize + extraRows + 1);
                    }
                    row[$"WINDOW_{f.ToSql().ToUpperInvariant()}"] = value;
                }

                yield return row;
                rowIndex++;
                previousPartitionKeys = partitionKeys;
                previousSortKeys = sortKeys;
            }
        }
        finally
        {
            try
            {
                _context.SpillStore.DeleteChunk(sortedName);
            }
            catch (Exception ex)
            {
                _logger.Warning($"Error cleaning up distribution window replay {sortedName}: {ex.Message}");
            }
            if (hasCumeDist)
            {
                try
                {
                    _context.SpillStore.DeleteChunk(annotatedName);
                }
                catch (Exception ex)
                {
                    _logger.Warning($"Error cleaning up cumulative distribution replay {annotatedName}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// FIRST_VALUE and LAST_VALUE over the default running frame. FIRST_VALUE streams in O(1)
    /// without peer buffering; when LAST_VALUE is present, peers use the byte-bounded WindowPeerBuffer.
    /// </summary>
    private async IAsyncEnumerable<Row> ProcessBucketOrderedValueReplay(string name, WindowGroup group)
    {
        var sortCriteria = new List<OrderByClause>();
        if (group.Signature.PartitionBy != null)
        {
            foreach (var expression in group.Signature.PartitionBy)
                sortCriteria.Add(new OrderByClause(expression, false));
        }
        sortCriteria.AddRange(group.Signature.OrderBy!);

        var functions = group.Columns
            .Select(column => (FunctionCallExpression)column.Expression)
            .Select(f => (
                Function: f,
                Key: $"WINDOW_{f.ToSql().ToUpperInvariant()}",
                IsLast: f.FunctionName.Equals("LAST_VALUE", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        var hasLastValue = functions.Any(f => f.IsLast);
        var firstValues = new object?[functions.Length];
        await using var peerBuffer = hasLastValue ? new WindowPeerBuffer(this) : null;
        Row? lastPeerRow = null;
        object?[]? previousPartitionKeys = null;
        object?[]? previousOrderKeys = null;

        async IAsyncEnumerable<Row> EmitPeerGroupAsync()
        {
            var lastValues = new object?[functions.Length];
            for (var i = 0; i < functions.Length; i++)
            {
                if (functions[i].IsLast)
                    lastValues[i] = await _context.EvaluateValue(functions[i].Function.Arguments[0], lastPeerRow!);
            }

            await foreach (var peer in peerBuffer!.ReadAsync())
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                for (var i = 0; i < functions.Length; i++)
                {
                    if (functions[i].IsLast)
                        peer[functions[i].Key] = lastValues[i];
                }
                yield return peer;
            }
        }

        await foreach (var row in _sortEngine.SortSpillChunkAsync(name, sortCriteria))
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            var keys = await EvaluatePartitionKeys(group.Signature.PartitionBy, row);
            var orderKeys = await EvaluateOrderKeys(group.Signature.OrderBy!, row);
            var newPartition = previousPartitionKeys == null || !PartitionKeysEqual(previousPartitionKeys, keys);
            var newPeer = newPartition || !PartitionKeysEqual(previousOrderKeys!, orderKeys);
            if (peerBuffer != null && newPeer && peerBuffer.Count > 0)
            {
                await foreach (var peer in EmitPeerGroupAsync())
                    yield return peer;
                await peerBuffer.ClearAsync();
                lastPeerRow = null;
            }

            for (var i = 0; i < functions.Length; i++)
            {
                if (functions[i].IsLast) continue;
                if (newPartition)
                    firstValues[i] = await _context.EvaluateValue(functions[i].Function.Arguments[0], row);
                row[functions[i].Key] = firstValues[i];
            }

            previousPartitionKeys = keys;
            previousOrderKeys = orderKeys;

            if (peerBuffer != null)
            {
                await peerBuffer.AddAsync(row);
                lastPeerRow = row;
            }
            else
            {
                yield return row;
            }
        }

        if (peerBuffer is { Count: > 0 })
        {
            await foreach (var peer in EmitPeerGroupAsync())
                yield return peer;
        }
    }

    private async Task<Row> CompleteLeadRow(Queue<Row> pending, WindowGroup group, bool useDefaults)
    {
        var row = pending.Peek();
        foreach (var column in group.Columns)
        {
            var f = (FunctionCallExpression)column.Expression;
            TryGetOffset(f, out var offset);
            object? value;
            if (!useDefaults || offset < pending.Count)
            {
                var source = offset == 0 ? row : pending.ElementAt(offset);
                value = await _context.EvaluateValue(f.Arguments[0], source);
            }
            else
            {
                value = f.Arguments.Count >= 3
                    ? await _context.EvaluateValue(f.Arguments[2], row)
                    : null;
            }
            row[$"WINDOW_{f.ToSql().ToUpperInvariant()}"] = value;
        }
        pending.Dequeue();
        return row;
    }

    private async Task<object?[]> EvaluatePartitionKeys(List<Expression>? expressions, Row row)
    {
        var keys = new object?[expressions?.Count ?? 0];
        if (expressions == null) return keys;
        for (var i = 0; i < expressions.Count; i++)
            keys[i] = await _context.EvaluateValue(expressions[i], row);
        return keys;
    }

    private async Task<object?[]> EvaluateOrderKeys(List<OrderByClause> clauses, Row row)
    {
        var keys = new object?[clauses.Count];
        for (var i = 0; i < clauses.Count; i++)
            keys[i] = await _context.EvaluateValue(clauses[i].Expression, row);
        return keys;
    }

    private bool PartitionKeysEqual(object?[] left, object?[] right)
    {
        for (var i = 0; i < left.Length; i++)
        {
            if (_context.CompareConstants(left[i], right[i]) != 0)
                return false;
        }
        return true;
    }

    private async Task<PartitionInfo[]> PartitionStream(
        IAsyncEnumerable<Row> stream,
        List<Expression>? partitionBy,
        long? knownRowCount,
        long? knownInputBytes)
    {
        await using var enumerator = stream.GetAsyncEnumerator(_context.CancellationToken);
        var sample = new List<Row>(MaxFanOutSampleRows);
        long sampledBytes = 0;
        while (sample.Count < MaxFanOutSampleRows
            && sampledBytes < MaxFanOutSampleBytes
            && await enumerator.MoveNextAsync())
        {
            var row = enumerator.Current;
            sample.Add(row);
            sampledBytes = checked(sampledBytes + row.EstimateHeapBytes());
        }
        await ConfigurePartitionCount(sample, partitionBy, knownRowCount, knownInputBytes);

        var names = new string[PartitionCount];
        var counts = new long[PartitionCount];
        var byteCounts = new long[PartitionCount];
        var writers = new ETL_SQL.Core.Spill.ISpillWriter[PartitionCount];

        for (int i = 0; i < PartitionCount; i++)
        {
            names[i] = $"win_part_{Guid.NewGuid():N}.tmp";
            writers[i] = await _context.SpillStore.CreateWriterAsync(
                names[i],
                SpillFanOut.FlushRows(_context.EffectiveBatchSize, PartitionCount),
                SpillFanOut.FlushBytes(_context.EffectiveBatchTargetBytes, PartitionCount));
        }

        try
        {
            await foreach (var row in ReplaySample(sample, enumerator))
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                int pIdx = 0;
                if (partitionBy != null && partitionBy.Count > 0)
                {
                    var keyValues = new object?[partitionBy.Count];
                    for (var i = 0; i < partitionBy.Count; i++)
                        keyValues[i] = NormalizePartitionReplayKeyPart(await _context.EvaluateValue(partitionBy[i], row));
                    var partitionKey = CompoundKey.CreateJoinKey(_context.CaseSensitiveComparison, keyValues);
                    pIdx = (partitionKey.GetHashCode() & 0x7FFFFFFF) % PartitionCount;
                }

                await writers[pIdx].WriteRowAsync(row);
                counts[pIdx]++;
                byteCounts[pIdx] = checked(byteCounts[pIdx] + row.EstimateHeapBytes());
            }
        }
        finally
        {
            int usedCount = 0;
            foreach (var w in writers)
            {
                if (w != null)
                {
                    usedCount++;
                    await w.DisposeAsync();
                }
            }
            _context.Telemetry.PartitionsCount += usedCount;
            _context.Telemetry.PartitionPassCount++;
        }

        return names.Select((p, i) => new PartitionInfo(p, counts[i], byteCounts[i])).ToArray();
    }

    private async Task ConfigurePartitionCount(
        IReadOnlyList<Row> sample,
        List<Expression>? partitionBy,
        long? knownRowCount,
        long? knownInputBytes)
    {
        if (sample.Count == 0 || partitionBy == null || partitionBy.Count == 0) return;
        long inputBytes = 0;
        long keyBytes = 0;
        var frequencies = new Dictionary<CompoundKey, int>();
        foreach (var row in sample)
        {
            inputBytes = checked(inputBytes + row.EstimateHeapBytes());
            var values = new object?[partitionBy.Count];
            for (var i = 0; i < partitionBy.Count; i++)
                values[i] = NormalizePartitionReplayKeyPart(await _context.EvaluateValue(partitionBy[i], row));
            var key = CompoundKey.CreateJoinKey(_context.CaseSensitiveComparison, values);
            keyBytes = checked(keyBytes + RowMemory.EstimateKeyBytes(key));
            frequencies[key] = frequencies.TryGetValue(key, out var count) ? count + 1 : 1;
        }

        var budget = MemoryGovernor.Ceiling(_context);
        if (budget <= 0) budget = Math.Max(1L, (long)_context.EffectiveOperatorMemoryGrantMB * 1024 * 1024);
        var hotFraction = frequencies.Values.Max() / (double)sample.Count;
        var hasExactTotal = knownRowCount >= 0 && knownInputBytes >= 0;
        var plannedRows = hasExactTotal ? knownRowCount!.Value : sample.Count;
        var plannedBytes = hasExactTotal ? knownInputBytes!.Value : inputBytes;
        var estimatedDistinct = hasExactTotal
            ? Math.Min(plannedRows, (long)Math.Ceiling(frequencies.Count * (plannedRows / (double)sample.Count)))
            : frequencies.Count;
        var plan = HashPartitionSizing.Calculate(
            plannedBytes,
            plannedRows,
            (int)Math.Min(int.MaxValue, keyBytes / sample.Count),
            budget,
            estimatedDistinctKeys: (int)Math.Min(int.MaxValue, estimatedDistinct),
            largestKeyFraction: hotFraction,
            minimumPartitions: hasExactTotal ? 1 : _partitionCount,
            maximumPartitions: Math.Max(1024, _partitionCount));
        _partitionCount = hasExactTotal ? plan.PartitionCount : Math.Max(_partitionCount, plan.PartitionCount);
        _logger.Debug(
            "External window sampled {SampleRows} rows ({SampleBytes} bytes) and selected fan-out {FanOut}; estimated passes={Passes}, hotKey={HotKey}.",
            sample.Count, inputBytes, _partitionCount, plan.EstimatedPartitionPasses, plan.HasUnsplittableHotKey);
    }

    private static async IAsyncEnumerable<Row> ReplaySample(
        IReadOnlyList<Row> sample,
        IAsyncEnumerator<Row> remainder)
    {
        foreach (var row in sample) yield return row;
        while (await remainder.MoveNextAsync()) yield return remainder.Current;
    }

    private async Task SpillStreamToDisk(IAsyncEnumerable<Row> stream, string name)
    {
        await using var writer = await _context.SpillStore.CreateWriterAsync(name);
        await foreach (var row in stream)
        {
            await writer.WriteRowAsync(row);
        }
    }

    private async IAsyncEnumerable<Row> ReadPartitionStream(string name)
    {
        await using var reader = await _context.SpillStore.CreateReaderAsync(name);
        await foreach (var row in reader.AsEnumerableAsync())
        {
            // Most Arrow-spilled rows have no JsonElement cells; return them directly without
            // allocating a fresh Row + object?[] copy per row.
            var schema = row.Schema;
            if (schema != null && !row.HasDynamicColumns)
            {
                bool hasJson = false;
                for (var i = 0; i < schema.ColumnCount; i++)
                {
                    if (row[i] is JsonElement) { hasJson = true; break; }
                }
                if (!hasJson)
                {
                    yield return row;
                    continue;
                }

                var values = new object?[schema.ColumnCount];
                for (var i = 0; i < values.Length; i++)
                    values[i] = row[i] is JsonElement element ? SpillSerializationHelper.UnwrapJsonElement(element) : row[i];
                yield return new Row(schema, values);
                continue;
            }

            var unwrapped = new Row();
            row.ForEachColumn((k, v) => unwrapped[k] = v is JsonElement je ? SpillSerializationHelper.UnwrapJsonElement(je) : v);
            yield return unwrapped;
        }
    }

}

