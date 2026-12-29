using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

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
        var result = Map(resultSets, 1, target, warn)[0];
        QueryMetadataHelper.RequireUnique(result.ColumnNames, target);
        return result;
    }

    /// <summary>
    /// Replaces the result sets that the hosts show with ones whose column names are unique. Call it after INTO, which
    /// refuses repeated names.
    /// </summary>
    internal static void GiveUniqueNames(IExecutionContext context)
    {
        for (int i = 0; i < context.LastResultSets.Count; i++)
        {
            var named = context.LastResultSets[i].WithUniqueColumnNames();
            if (ReferenceEquals(context.LastResult, context.LastResultSets[i])) context.LastResult = named;
            context.LastResultSets[i] = named;
        }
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

    // Convert every value before NativeCapture publishes any table or variable.
    internal static List<(string Name, object? Value)> PrepareAssignments(IReadOnlyList<NativeCaptureSlot> slots,
        IReadOnlyList<DataTable> rows, IExecutionContext context)
    {
        var values = new List<(string, object?)>();
        for (int i = 0; i < slots.Count; i++)
        {
            var variables = slots[i].Variables;
            if (variables.Count == 0) continue;
            var table = rows[i];
            if (!table.IsRowset || table.Rows.Count != 1)
                throw new ExecutionException($"INTO slot {i + 1} requires exactly one row for variable capture.");
            if (table.Schema.ColumnNames.Count != variables.Count)
                throw new ExecutionException($"INTO slot {i + 1} returned {table.Schema.ColumnNames.Count} columns for {variables.Count} variables.");

            for (int j = 0; j < variables.Count; j++)
            {
                var name = variables[j];
                context.VarContext.TryGetVariableMetadata(name, out var metadata);
                var raw = table.Rows[0][j];
                var value = ConvertCapture(raw, metadata?.DataType, name, context);
                values.Add((name, metadata?.IsProtected == true ? ProtectedValue.Protect(value) : value));
            }
        }
        return values;
    }

    private static object? ConvertCapture(object? raw, string? type, string name, IExecutionContext context)
    {
        if (raw is null or DBNull) return null;
        if (string.IsNullOrEmpty(type)) return raw;
        object? value;
        object? original = raw;
        try
        {
            value = context.EvaluationContext.CastToType(raw, type);
            if (raw is string text && value is DateTime or DateTimeOffset or DateOnly)
            {
                // SQLite can supply timestamps as text. Check the source before a parser
                // rounds fractional digits beyond the seven supported by DateTime.
                var dot = text.IndexOf('.');
                if (dot >= 0 && text.AsSpan(0, dot).Contains(':') &&
                    text.Skip(dot + 1).TakeWhile(char.IsAsciiDigit).Skip(7).Any(c => c != '0'))
                    throw new ExecutionException("Timestamp precision loss.");
                original = context.EvaluationContext.CastToType(text, value is DateTimeOffset ? "DATETIMEOFFSET" : "DATETIME");
            }
        }
        catch (ExecutionException)
        {
            // The generic converter embeds the input in its message.
            throw new ExecutionException($"Cannot capture a value into {name} as {type} without loss.");
        }

        if (original is DateTime or DateTimeOffset)
        {
            var ticks = original is DateTimeOffset source ? source.Ticks : ((DateTime)original).Ticks;
            var lost = value switch
            {
                DateTime dt => dt.Ticks != ticks || original is DateTimeOffset,
                DateTimeOffset dto => dto.Ticks != ticks || original is DateTimeOffset previous && previous.Offset != dto.Offset,
                DateOnly date => date.ToDateTime(TimeOnly.MinValue).Ticks != ticks || original is DateTimeOffset,
                _ => false
            };
            if (lost) throw new ExecutionException($"Timestamp precision loss capturing into {name} as {type}.");
        }
        return value;
    }

    /// <summary>
    /// What <c>@@ROWCOUNT</c> reads after native SQL without <c>INTO</c>: the rows the database says
    /// it changed. Providers report a running total for the whole batch on every result, so the
    /// count is the largest one reported, not their sum; 0 when none is known (a SELECT reports -1).
    /// </summary>
    public static long AffectedRows(IEnumerable<DataTable> batches) =>
        Math.Max(0, batches.Select(batch => (long)batch.RowsAffected).DefaultIfEmpty(-1).Max());
}
