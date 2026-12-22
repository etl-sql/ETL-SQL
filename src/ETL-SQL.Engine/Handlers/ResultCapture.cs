using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;

/// <summary>
/// The one rule for what <c>INTO #t</c> loads from native SQL, shared by
/// <c>EXECUTE conn INTO #t BEGIN ... END</c>, <c>EXEC (...) AT conn INTO #t</c> and a remote
/// stored-procedure call: the last result-producing rowset wins.
/// </summary>
internal static class ResultCapture
{
    /// <summary>
    /// The rowset to load: the last one with columns, an empty one included. Statements without
    /// a rowset (INSERT, DDL) never replace it; some connectors still report them as a batch with
    /// no columns. When no statement returned columns, the last result is kept, as before.
    /// </summary>
    public static DataTable Select(IReadOnlyList<DataTable> resultSets, string target, Action<string> warn)
    {
        return Map(resultSets, 1, target, warn)[0];
    }

    /// <summary>
    /// Resolve every slot before writing any destination. Discard slots participate in
    /// the mapping so that later destinations keep their original positions.
    /// </summary>
    internal static IReadOnlyList<DataTable> Map(IReadOnlyList<DataTable> resultSets,
        int slots, string target, Action<string> warn)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slots);
        var withColumns = resultSets.Where(r => r.IsRowset).ToList();
        if (slots == 1 && withColumns.Count == 0 && resultSets.Count > 0)
            return [resultSets[^1]];
        if (withColumns.Count < slots)
            throw new ExecutionException($"INTO {target} has {slots} slots but the SQL returned {withColumns.Count} rowsets.");
        if (withColumns.Count == slots) return withColumns;

        // COMPAT_BREAK: 0.24.0 — INTO used to load the first rowset on SQLite, every statement's rows
        // on Oracle, and every rowset under the first one's columns for EXEC ... AT. It now loads only
        // the last rowset, and says so whenever earlier rowsets are left out.
        if (slots == 1)
            warn($"INTO {target}: the SQL returned {withColumns.Count} rowsets; only the last is loaded. " +
                 "Run one result-producing statement per INTO to keep the others.");
        else
        {
            string skipped = string.Join(", ", Enumerable.Range(slots, withColumns.Count - slots));
            warn($"INTO {target}: the SQL returned {withColumns.Count} rowsets for {slots} slots. Skipped rowsets: {skipped}.");
        }
        withColumns.RemoveRange(slots - 1, withColumns.Count - slots);
        return withColumns;
    }

    /// <summary>
    /// What <c>@@ROWCOUNT</c> reads after native SQL without <c>INTO</c>: the rows the database says
    /// it changed. Providers report a running total for the whole batch on every result, so the
    /// count is the largest one reported, not their sum; 0 when none is known (a SELECT reports -1).
    /// </summary>
    public static long AffectedRows(IEnumerable<DataTable> batches) =>
        Math.Max(0, batches.Select(batch => (long)batch.RowsAffected).DefaultIfEmpty(-1).Max());
}
