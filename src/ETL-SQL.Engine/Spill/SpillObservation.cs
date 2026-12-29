using System;
using System.Threading;

namespace ETL_SQL.Engine.Spill;

/// <summary>Opt-in, execution-local certification counters. Only numeric counts leave the engine.</summary>
internal sealed class SpillObservation : IDisposable
{
    private static readonly AsyncLocal<SpillObservation?> Slot = new();
    private readonly SpillObservation? _previous = Slot.Value;
    internal static SpillObservation? Current => Slot.Value;
    private long _sort, _join, _aggregate, _distinct, _window, _arrow, _json;
    private int _maxPasses;

    internal SpillObservation() => Slot.Value = this;
    public void Dispose() => Slot.Value = _previous;

    internal void RecordChunk(string name, long bytes, bool json)
    {
        if (bytes <= 0) return;
        if (json) Interlocked.Increment(ref _json);
        else Interlocked.Increment(ref _arrow);
        if (name.StartsWith("sort_", StringComparison.Ordinal)) Interlocked.Increment(ref _sort);
        else if (name.StartsWith("agg_", StringComparison.Ordinal)) Interlocked.Increment(ref _aggregate);
        else if (name.StartsWith("distinct_", StringComparison.Ordinal)) Interlocked.Increment(ref _distinct);
        else if (name.StartsWith("win_", StringComparison.Ordinal) || name.StartsWith("window_", StringComparison.Ordinal) ||
                 name.StartsWith("inter_pass_", StringComparison.Ordinal)) Interlocked.Increment(ref _window);
        else if (name.Length > 32 && (name.AsSpan(32).StartsWith("_left_") || name.AsSpan(32).StartsWith("_right_")))
            Interlocked.Increment(ref _join);
    }

    internal void RecordSort(int passes)
    {
        int previous;
        while ((previous = Volatile.Read(ref _maxPasses)) < passes)
            if (Interlocked.CompareExchange(ref _maxPasses, passes, previous) == previous) break;
    }

    internal int MaxPasses => _maxPasses;
    internal long ArrowChunks => _arrow;
    internal long JsonChunks => _json;
    internal object Snapshot() => new
    {
        sort = _sort,
        join = _join,
        aggregate = _aggregate,
        distinct = _distinct,
        window = _window,
        arrowChunks = _arrow,
        jsonChunks = _json,
        maxSortMergePasses = _maxPasses
    };
}
