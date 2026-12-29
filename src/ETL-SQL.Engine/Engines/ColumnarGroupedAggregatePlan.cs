using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Engines;

internal interface IColumnarGroupedAggregatePlan : IDisposable
{
    /// <summary>
    /// True when the batches come from a spill, whose values must come out as they went in. A table instead declares its
    /// types, and reading it applies them.
    /// </summary>
    bool ReadsSpill { get; set; }

    bool CanApply(ColumnBatch batch);
    void Accumulate(ColumnBatch batch, SelectionVector? selection);
    Task<DataTable> FinalizeResultAsync(IReadOnlyList<string> outputNames);
}

internal static class ValueRestorer
{
    /// <summary>Turns the values of a native column into the values of a row.</summary>
    public static Func<object?, object?> For(ColumnBatch batch, string column, bool readsSpill)
    {
        var ordinal = batch.Schema.GetOrdinal(column);
        var logicalType = batch.Schema.Fields[ordinal].LogicalType;
        // CAST gives a DECIMAL without a length one decimal place: 5 becomes 5.0.
        if (readsSpill && batch.Schema.TypeOf(ordinal)?.ValueType == typeof(decimal)) return value => value;
        return value => ColumnBatchAdapter.RestoreEngineValue(value, logicalType);
    }
}

internal sealed class ColumnarGroupedAggregatePlan : IColumnarGroupedAggregatePlan
{
    private readonly IExecutionContext _context;
    private readonly string _keyColumn;
    private readonly string[] _valueColumns;
    private readonly Slot[] _slots;
    // HAVING as written. It is rewritten onto the output columns in FinalizeResultAsync, once the
    // caller's output names are known: an unaliased aggregate is named by the caller ("column2"),
    // not by its SQL text, so a rewrite made here pointed HAVING COUNT(*) at a missing column.
    private readonly Expression? _havingClause;
    private readonly string?[] _slotAggregateSql;
    private readonly string[] _keyReferenceNames;
    private readonly long _memoryCeilingBytes;
    private readonly List<IState> _states = new();
    // The types of the first batch. The states are built for them.
    private CatalogType?[]? _types;

    public bool ReadsSpill { get; set; }

    private ColumnarGroupedAggregatePlan(
        IExecutionContext context, string keyColumn, string[] valueColumns, Slot[] slots, Expression? havingClause,
        string?[] slotAggregateSql, string[] keyReferenceNames)
    {
        _context = context;
        _keyColumn = keyColumn;
        _valueColumns = valueColumns;
        _slots = slots;
        _havingClause = havingClause;
        _slotAggregateSql = slotAggregateSql;
        _keyReferenceNames = keyReferenceNames;
        _memoryCeilingBytes = MemoryGovernor.Ceiling(context);
    }

    /// <summary>In HAVING, a key is the column, and not a select item with the same alias (#396). These plans read the alias.</summary>
    internal static bool NamesAnotherItem(IEnumerable<SelectColumn> columns, IReadOnlyCollection<string> keys) =>
        columns.Any(column => column.Alias is { } alias && keys.Contains(alias, StringComparer.OrdinalIgnoreCase)
            && !(column.Expression is IdentifierExpression id && id.Name.Split('.').Last().Equals(alias, StringComparison.OrdinalIgnoreCase)));

    public static bool TryCreate(
        IExecutionContext context,
        SelectStatement statement,
        out ColumnarGroupedAggregatePlan? plan)
    {
        plan = null;
        if (statement.FromTable.TableOperators.Count != 0
            || statement.Joins.Count != 0
            || statement.GroupBy?.Count != 1 || statement.GroupBy[0] is not IdentifierExpression key
            || statement.GroupingSet != null
            || statement.OrderBy != null || statement.Offset != null || statement.LimitCount != null
            || statement.TopCount != null || statement.IsDistinct || statement.QualifyClause != null
            || statement.Sample != null || statement.IsTopPercent || statement.GroupByAll || statement.OrderByAll)
            return false;
        var keyColumn = key.Name.Split('.').Last();
        var valueColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var slots = new List<Slot>(statement.Columns.Count);
        var projectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aggregateAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var slotAggregateSql = new List<string?>(statement.Columns.Count);
        var keyReferenceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in statement.Columns)
        {
            if (column.Expression is IdentifierExpression identifier
                && identifier.Name.Split('.').Last().Equals(keyColumn, StringComparison.OrdinalIgnoreCase))
            {
                slots.Add(new Slot(SlotKind.Key, null, false));
                slotAggregateSql.Add(null);
                projectedNames.Add(column.Alias ?? identifier.Name.Split('.').Last());
                keyReferenceNames.Add(column.Alias ?? identifier.Name.Split('.').Last());
                continue;
            }
            if (column.Expression is not FunctionCallExpression function
                || function.IsDistinct || function.Filter != null || function.Window != null)
                return false;
            var kind = function.FunctionName.ToUpperInvariant() switch
            {
                "COUNT" => SlotKind.Count,
                "SUM" => SlotKind.Sum,
                "AVG" => SlotKind.Average,
                "MIN" => SlotKind.Min,
                "MAX" => SlotKind.Max,
                _ => SlotKind.Unsupported
            };
            if (kind == SlotKind.Unsupported) return false;
            var countStar = kind == SlotKind.Count && (function.Arguments.Count == 0
                || function.Arguments[0] is StarExpression
                || function.Arguments[0] is IdentifierExpression { Name: "*" });
            string? argument = null;
            if (!countStar)
            {
                if (function.Arguments.Count != 1 || function.Arguments[0] is not IdentifierExpression value)
                    return false;
                argument = value.Name.Split('.').Last();
                valueColumns.Add(argument);
            }
            slots.Add(new Slot(kind, argument, countStar));
            slotAggregateSql.Add(column.Expression.ToSql());
            var outputName = column.Alias ?? column.Expression.ToSql();
            projectedNames.Add(outputName);
            aggregateAliases[column.Expression.ToSql()] = outputName;
        }
        if (valueColumns.Count > 1 && !slots.Any(slot => slot.Kind == SlotKind.Key)) return false;
        if (statement.HavingClause != null && NamesAnotherItem(statement.Columns, [keyColumn])) return false;
        // Eligibility only: the rewrite that runs is made in FinalizeResultAsync over the real names.
        if (!TryRewriteHaving(statement.HavingClause, aggregateAliases, projectedNames, out _))
            return false;
        plan = new ColumnarGroupedAggregatePlan(
            context, keyColumn, valueColumns.ToArray(), slots.ToArray(), statement.HavingClause,
            slotAggregateSql.ToArray(), keyReferenceNames.ToArray());
        return true;
    }

    public bool CanApply(ColumnBatch batch)
    {
        IColumnBuffer key;
        try
        {
            key = batch.GetColumn(_keyColumn);
        }
        catch (KeyNotFoundException)
        {
            return false;
        }
        if (!IsSupportedKey(key.ElementType)) return false;
        // The values of a mixed column can't be compared as they are stored.
        var keyType = batch.Schema.TypeOf(batch.Schema.GetOrdinal(_keyColumn));
        if (keyType == ColumnBatchValues.MixedType) return false;
        var types = _valueColumns.Select(name => batch.Schema.TypeOf(batch.Schema.GetOrdinal(name))).Prepend(keyType);
        if (_types != null && !_types.SequenceEqual(types)) return false;
        foreach (var valueColumn in _valueColumns)
        {
            try { if (!IsNumeric(batch.GetColumn(valueColumn).ElementType)) return false; }
            catch (KeyNotFoundException) { return false; }
        }
        return true;
    }

    public void Accumulate(ColumnBatch batch, SelectionVector? selection)
    {
        if (_states.Count == 0)
        {
            _types = _valueColumns.Prepend(_keyColumn)
                .Select(name => batch.Schema.TypeOf(batch.Schema.GetOrdinal(name))).ToArray();
            if (_valueColumns.Length == 0) _states.Add(CreateState(batch, null));
            else foreach (var valueColumn in _valueColumns) _states.Add(CreateState(batch, valueColumn));
        }
        foreach (var state in _states) state.Accumulate(batch, selection);
        if (_memoryCeilingBytes > 0 && _states.Count > 1)
        {
            long totalStateBytes = _states.Sum(s => s.EstimatedBytes);
            if (totalStateBytes > _memoryCeilingBytes)
                throw new ExecutionException(
                    $"Native GROUP BY requires more than {totalStateBytes:N0} bytes of aggregate state. " +
                    "Increase Engine:TotalMemoryGrantMB or use spill-capable grouped execution.");
        }
    }

    public async Task<DataTable> FinalizeResultAsync(IReadOnlyList<string> outputNames)
    {
        var table = new DataTable();
        table.SetColumns(outputNames);
        using var resultLease = _context.MemoryArbiter.AcquireLease();
        long liveStateBytes = _states.Sum(s => s.EstimatedBytes);
        long resultBytes = 0;

        void TrackMaterializedRow(Row row)
        {
            resultBytes = checked(resultBytes + row.EstimateHeapBytes() + 24L);
            var totalBytes = checked(liveStateBytes + resultBytes);
            if ((_memoryCeilingBytes > 0 && totalBytes > _memoryCeilingBytes)
                || resultLease.RegisterAndCheckSpill(resultBytes))
            {
                throw new ExecutionException(
                    $"Native GROUP BY requires more than {totalBytes:N0} bytes of aggregate state. " +
                    "Increase Engine:TotalMemoryGrantMB or use spill-capable grouped execution.");
            }
        }

        for (var index = 0; index < _states.Count; index++)
        {
            var state = _states[index];
            var stateBytes = state.EstimatedBytes;
            state.WriteRows(table, _slots, createRows: index == 0, index == 0 ? TrackMaterializedRow : null);
            state.Dispose();
            liveStateBytes = Math.Max(0, liveStateBytes - stateBytes);
        }
        _states.Clear();
        if (_havingClause != null)
        {
            var having = RewriteHavingOntoOutput(outputNames);
            for (var index = table.Rows.Count - 1; index >= 0; index--)
                if (!await _context.EvaluateCondition(having, table.Rows[index]))
                    table.Rows.RemoveAt(index);
        }
        return table;
    }

    public void Dispose()
    {
        foreach (var state in _states) state.Dispose();
        _states.Clear();
    }

    private IState CreateState(ColumnBatch batch, string? valueColumn)
    {
        var keyType = batch.GetColumn(_keyColumn).ElementType;
        if (valueColumn == null)
        {
            if (keyType == typeof(string))
                return new StringCountState(_context, _keyColumn, _memoryCeilingBytes);
            var countType = typeof(CountState<>).MakeGenericType(keyType);
            return (IState)Activator.CreateInstance(
                countType, _context, _keyColumn,
                ValueRestorer.For(batch, _keyColumn, ReadsSpill),
                _memoryCeilingBytes)!;
        }
        var valueType = batch.GetColumn(valueColumn).ElementType;
        if (keyType == typeof(string))
        {
            var stringStateType = typeof(StringState<>).MakeGenericType(valueType);
            return (IState)Activator.CreateInstance(
                stringStateType, _context, _keyColumn, valueColumn,
                ValueRestorer.For(batch, valueColumn, ReadsSpill),
                _memoryCeilingBytes)!;
        }
        var stateType = typeof(State<,>).MakeGenericType(keyType, valueType);
        return (IState)Activator.CreateInstance(
            stateType, _context, _keyColumn, valueColumn,
            ValueRestorer.For(batch, _keyColumn, ReadsSpill),
            ValueRestorer.For(batch, valueColumn, ReadsSpill),
            _memoryCeilingBytes)!;
    }

    private static bool IsNumeric(Type type)
        => type == typeof(byte) || type == typeof(short) || type == typeof(int) || type == typeof(long)
            || type == typeof(float) || type == typeof(double) || type == typeof(decimal);

    private static bool IsSupportedKey(Type type)
        => IsNumeric(type) || type == typeof(DateOnly) || type == typeof(DateTime)
            || type == typeof(DateTimeOffset) || type == typeof(TimeSpan)
            || type == typeof(Guid) || type == typeof(string);

    private Expression RewriteHavingOntoOutput(IReadOnlyList<string> outputNames)
    {
        var aggregateAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var projectedNames = new HashSet<string>(outputNames, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _slotAggregateSql.Length && i < outputNames.Count; i++)
        {
            if (_slotAggregateSql[i] is { } sql) aggregateAliases.TryAdd(sql, outputNames[i]);
        }
        foreach (var keyName in _keyReferenceNames) projectedNames.Add(keyName);
        if (!TryRewriteHaving(_havingClause, aggregateAliases, projectedNames, out var rewritten) || rewritten == null)
            throw new ExecutionException("HAVING could not be mapped onto the grouped output columns.");
        return rewritten;
    }

    private static bool TryRewriteHaving(
        Expression? expression,
        IReadOnlyDictionary<string, string> aggregateAliases,
        IReadOnlySet<string> projectedNames,
        out Expression? rewritten)
    {
        if (expression == null) { rewritten = null; return true; }
        switch (expression)
        {
            case LiteralExpression:
                rewritten = expression;
                return true;
            case IdentifierExpression identifier when projectedNames.Contains(identifier.Name.Split('.').Last()):
                rewritten = new IdentifierExpression(identifier.Name.Split('.').Last());
                return true;
            case FunctionCallExpression function when aggregateAliases.TryGetValue(function.ToSql(), out var alias):
                rewritten = new IdentifierExpression(alias);
                return true;
            case BinaryExpression binary
                when TryRewriteHaving(binary.Left, aggregateAliases, projectedNames, out var left)
                    && TryRewriteHaving(binary.Right, aggregateAliases, projectedNames, out var right):
                rewritten = new BinaryExpression(left!, binary.Operator, right!);
                return true;
            case UnaryExpression unary
                when TryRewriteHaving(unary.Expression, aggregateAliases, projectedNames, out var inner):
                rewritten = new UnaryExpression(unary.Operator, inner!);
                return true;
            case IsNullExpression isNull
                when TryRewriteHaving(isNull.Expression, aggregateAliases, projectedNames, out var nullInner):
                rewritten = new IsNullExpression(nullInner!, isNull.Not);
                return true;
            default:
                rewritten = null;
                return false;
        }
    }

    private interface IState : IDisposable
    {
        long EstimatedBytes { get; }
        void Accumulate(ColumnBatch batch, SelectionVector? selection);
        void WriteRows(DataTable table, IReadOnlyList<Slot> slots, bool createRows, Action<Row>? onRowAdded = null);
    }

    private sealed class State<TKey, TValue> : IState
        where TKey : unmanaged
        where TValue : unmanaged, INumber<TValue>
    {
        private readonly IExecutionContext _context;
        private readonly string _keyColumn;
        private readonly string _valueColumn;
        private readonly Func<object?, object?> _restoreKey;
        private readonly Func<object?, object?> _restoreValue;
        private readonly long _memoryCeilingBytes;
        private NativeGroupAggregateResult<TKey, TValue>? _result;

        public State(
            IExecutionContext context,
            string keyColumn,
            string valueColumn,
            Func<object?, object?> restoreKey,
            Func<object?, object?> restoreValue,
            long memoryCeilingBytes)
        {
            _context = context;
            _keyColumn = keyColumn;
            _valueColumn = valueColumn;
            _restoreKey = restoreKey;
            _restoreValue = restoreValue;
            _memoryCeilingBytes = memoryCeilingBytes;
        }

        public long EstimatedBytes => _result?.EstimatedBytes ?? 0;

        public void Accumulate(ColumnBatch batch, SelectionVector? selection)
        {
            if (_result == null)
                _result = ColumnBatchGroupKernels.GroupAggregate<TKey, TValue>(
                    batch, _keyColumn, _valueColumn, _context.MemoryArbiter,
                    selection, _context.CancellationToken, _memoryCeilingBytes);
            else
                _result.Accumulate(batch, _keyColumn, _valueColumn, selection, _context.CancellationToken);
        }

        public void WriteRows(DataTable table, IReadOnlyList<Slot> slots, bool createRows, Action<Row>? onRowAdded = null)
        {
            if (_result == null) return;
            var nullKey = new object();
            Dictionary<object, Row>? existing = null;
            if (!createRows)
                existing = table.Rows.ToDictionary(row => row[GetKeyOrdinal(slots)] ?? nullKey);
            foreach (var (key, state) in _result.Groups)
            {
                var restoredKey = key.IsNull ? null : _restoreKey(key.Value);
                var row = createRows
                    ? table.NewRow()
                    : existing![restoredKey ?? nullKey];
                for (var index = 0; index < slots.Count; index++)
                {
                    var slot = slots[index];
                    if (slot.Kind == SlotKind.Key)
                    {
                        if (createRows) row[index] = restoredKey;
                        continue;
                    }
                    if (slot.Kind == SlotKind.Count && slot.CountStar)
                    {
                        if (createRows) row[index] = (decimal)state.RowCount;
                        continue;
                    }
                    if (!string.Equals(slot.ValueColumn, _valueColumn, StringComparison.OrdinalIgnoreCase))
                        continue;
                    row[index] = slot.Kind switch
                    {
                        SlotKind.Count => (decimal)state.NonNullCount,
                        SlotKind.Sum => state.NonNullCount == 0 ? null : NumericResult.Of(state.Sum, typeof(TValue) == typeof(float) || typeof(TValue) == typeof(double)),
                        SlotKind.Average => state.NonNullCount == 0 ? null : NumericResult.Average(state.Sum, state.NonNullCount, typeof(TValue) == typeof(float) || typeof(TValue) == typeof(double)),
                        SlotKind.Min => state.NonNullCount == 0 ? null : _restoreValue(state.Min),
                        SlotKind.Max => state.NonNullCount == 0 ? null : _restoreValue(state.Max),
                        _ => null
                    };
                }
                if (createRows)
                {
                    onRowAdded?.Invoke(row);
                    table.Rows.Add(row);
                }
            }
        }

        private static int GetKeyOrdinal(IReadOnlyList<Slot> slots)
        {
            for (var index = 0; index < slots.Count; index++)
                if (slots[index].Kind == SlotKind.Key) return index;
            throw new InvalidOperationException("Grouped native output requires its key column.");
        }

        public void Dispose() => _result?.Dispose();
    }

    private sealed class CountState<TKey> : IState where TKey : unmanaged
    {
        private readonly IExecutionContext _context;
        private readonly string _keyColumn;
        private readonly Func<object?, object?> _restoreKey;
        private readonly NativeGroupCountResult<TKey> _result;

        public CountState(IExecutionContext context, string keyColumn, Func<object?, object?> restoreKey, long memoryCeilingBytes)
        {
            _context = context;
            _keyColumn = keyColumn;
            _restoreKey = restoreKey;
            _result = new NativeGroupCountResult<TKey>(context.MemoryArbiter, memoryCeilingBytes);
        }

        public long EstimatedBytes => _result.EstimatedBytes;

        public void Accumulate(ColumnBatch batch, SelectionVector? selection)
            => _result.Accumulate(batch, _keyColumn, selection, _context.CancellationToken);

        public void WriteRows(DataTable table, IReadOnlyList<Slot> slots, bool createRows, Action<Row>? onRowAdded = null)
        {
            if (!createRows) throw new InvalidOperationException("Key-only count state must create grouped output rows.");
            foreach (var (key, count) in _result.Groups)
            {
                var row = table.NewRow();
                for (var index = 0; index < slots.Count; index++)
                {
                    row[index] = slots[index].Kind switch
                    {
                        SlotKind.Key => key.IsNull ? null : _restoreKey(key.Value),
                        SlotKind.Count when slots[index].CountStar => (decimal)count,
                        _ => null
                    };
                }
                onRowAdded?.Invoke(row);
                table.Rows.Add(row);
            }
        }

        public void Dispose() => _result.Dispose();
    }

    private sealed class StringState<TValue> : IState where TValue : unmanaged, INumber<TValue>
    {
        private readonly IExecutionContext _context;
        private readonly string _keyColumn;
        private readonly string _valueColumn;
        private readonly Func<object?, object?> _restoreValue;
        private readonly NativeStringGroupAggregateResult<TValue> _result;

        public StringState(
            IExecutionContext context,
            string keyColumn,
            string valueColumn,
            Func<object?, object?> restoreValue,
            long memoryCeilingBytes)
        {
            _context = context;
            _keyColumn = keyColumn;
            _valueColumn = valueColumn;
            _restoreValue = restoreValue;
            _result = new NativeStringGroupAggregateResult<TValue>(context.MemoryArbiter, memoryCeilingBytes);
        }

        public long EstimatedBytes => _result.EstimatedBytes;

        public void Accumulate(ColumnBatch batch, SelectionVector? selection)
            => _result.Accumulate(
                batch, _keyColumn, _valueColumn, selection, _context.CancellationToken);

        public void WriteRows(DataTable table, IReadOnlyList<Slot> slots, bool createRows, Action<Row>? onRowAdded = null)
        {
            var nullKey = new object();
            Dictionary<object, Row>? existing = null;
            if (!createRows)
                existing = table.Rows.ToDictionary(row => row[GetKeyOrdinal(slots)] ?? nullKey);
            foreach (var (key, state) in _result.Groups)
            {
                var restoredKey = key.IsNull ? null : key.Original;
                var row = createRows ? table.NewRow() : existing![restoredKey ?? nullKey];
                for (var index = 0; index < slots.Count; index++)
                {
                    var slot = slots[index];
                    if (slot.Kind == SlotKind.Key)
                    {
                        if (createRows) row[index] = restoredKey;
                        continue;
                    }
                    if (slot.Kind == SlotKind.Count && slot.CountStar)
                    {
                        if (createRows) row[index] = (decimal)state.RowCount;
                        continue;
                    }
                    if (!string.Equals(slot.ValueColumn, _valueColumn, StringComparison.OrdinalIgnoreCase))
                        continue;
                    row[index] = slot.Kind switch
                    {
                        SlotKind.Count => (decimal)state.NonNullCount,
                        SlotKind.Sum => state.NonNullCount == 0 ? null : NumericResult.Of(state.Sum, typeof(TValue) == typeof(float) || typeof(TValue) == typeof(double)),
                        SlotKind.Average => state.NonNullCount == 0 ? null : NumericResult.Average(state.Sum, state.NonNullCount, typeof(TValue) == typeof(float) || typeof(TValue) == typeof(double)),
                        SlotKind.Min => state.NonNullCount == 0 ? null : _restoreValue(state.Min),
                        SlotKind.Max => state.NonNullCount == 0 ? null : _restoreValue(state.Max),
                        _ => null
                    };
                }
                if (createRows)
                {
                    onRowAdded?.Invoke(row);
                    table.Rows.Add(row);
                }
            }
        }

        private static int GetKeyOrdinal(IReadOnlyList<Slot> slots)
        {
            for (var index = 0; index < slots.Count; index++)
                if (slots[index].Kind == SlotKind.Key) return index;
            throw new InvalidOperationException("Grouped native output requires its key column.");
        }

        public void Dispose() => _result.Dispose();
    }

    private sealed class StringCountState : IState
    {
        private readonly IExecutionContext _context;
        private readonly string _keyColumn;
        private readonly NativeStringGroupCountResult _result;

        public StringCountState(IExecutionContext context, string keyColumn, long memoryCeilingBytes)
        {
            _context = context;
            _keyColumn = keyColumn;
            _result = new NativeStringGroupCountResult(context.MemoryArbiter, memoryCeilingBytes);
        }

        public long EstimatedBytes => _result.EstimatedBytes;

        public void Accumulate(ColumnBatch batch, SelectionVector? selection)
            => _result.Accumulate(batch, _keyColumn, selection, _context.CancellationToken);

        public void WriteRows(DataTable table, IReadOnlyList<Slot> slots, bool createRows, Action<Row>? onRowAdded = null)
        {
            if (!createRows) throw new InvalidOperationException("String count state must create grouped output rows.");
            foreach (var (key, count) in _result.Groups)
            {
                var row = table.NewRow();
                for (var index = 0; index < slots.Count; index++)
                {
                    row[index] = slots[index].Kind switch
                    {
                        SlotKind.Key => key.IsNull ? null : key.Original,
                        SlotKind.Count when slots[index].CountStar => (decimal)count,
                        _ => null
                    };
                }
                onRowAdded?.Invoke(row);
                table.Rows.Add(row);
            }
        }

        public void Dispose() => _result.Dispose();
    }

    private sealed record Slot(SlotKind Kind, string? ValueColumn, bool CountStar);
    private enum SlotKind { Unsupported, Key, Count, Sum, Average, Min, Max }
}
