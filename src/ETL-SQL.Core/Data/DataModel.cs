using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Data;
/// <summary>
/// Type of table constraint.
/// </summary>
public enum ConstraintType { PrimaryKey, Unique, Check, ForeignKey }

/// <summary>
/// Represents a constraint on a table.
/// </summary>
public class TableConstraintInfo
{
    public string? Name { get; set; }
    public ConstraintType Type { get; set; }
    public List<string> Columns { get; set; } = new();
    public ETL_SQL.Core.Expression? Expression { get; set; }
    public ETL_SQL.Core.ForeignKeyReference? ForeignKey { get; set; }
}

/// <summary>
/// Represents the schema of a <see cref="DataTable"/>.
/// Maps column names to indices for fast array-based access in <see cref="Row"/>.
/// </summary>
public class TableSchema
{
    private readonly Dictionary<string, int> _columnToIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _columnNames = new();
    // Null until a column has a declared type, because most schemas of small steps have none.
    private List<DeclaredType?>? _types;
    public List<TableConstraintInfo> Constraints { get; } = new();

    public TableSchema(IEnumerable<string> columns, IEnumerable<TableConstraintInfo>? constraints = null)
    {
        foreach (var col in columns) AddColumn(col);
        if (constraints != null) Constraints.AddRange(constraints);
    }

    public TableSchema() { }

    public IReadOnlyList<string> ColumnNames => _columnNames;

    /// <summary>
    /// Returns all canonical column names plus any registered aliases (such as <c>alias.col</c>),
    /// avoiding allocation when no aliases are registered.
    /// </summary>
    public IReadOnlyList<string> GetNamesWithAliases() =>
        _columnToIndex.Count == _columnNames.Count
            ? _columnNames
            : _columnToIndex.Keys.ToList();

    /// <summary>
    /// Gives each repeated name a number: v, v_1, v_2. Values are often read by name, and a repeated name always finds
    /// the first column (#351). A name in <paramref name="reserved"/> is not used for a new name.
    /// </summary>
    public static IReadOnlyList<string> MakeUnique(IReadOnlyList<string> names, IEnumerable<string>? reserved = null)
    {
        var taken = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        if (taken.Count == names.Count) return names;

        if (reserved != null) taken.UnionWith(reserved);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new string[names.Count];
        for (int i = 0; i < names.Count; i++)
        {
            result[i] = names[i];
            if (seen.Add(names[i])) continue;
            int number = 1;
            while (!taken.Add($"{names[i]}_{number}")) number++;
            result[i] = $"{names[i]}_{number}";
        }
        return result;
    }

    public int AddColumn(string name)
    {
        int index = _columnNames.Count;
        _columnNames.Add(name);
        _types?.Add(null);
        _columnToIndex.TryAdd(name, index);
        return index;
    }

    /// <summary>The type that the column was declared with (#634). Null when nobody declared one.</summary>
    public DeclaredType? TypeAt(int index) => _types != null && index >= 0 && index < _types.Count ? _types[index] : null;

    /// <inheritdoc cref="TypeAt"/>
    public DeclaredType? TypeOf(string name) => TypeAt(GetIndex(name));

    public void SetType(int index, DeclaredType? type)
    {
        if (index < 0 || index >= _columnNames.Count) throw new ArgumentOutOfRangeException(nameof(index));
        if (_types == null)
        {
            if (type == null) return;
            _types = [.. new DeclaredType?[_columnNames.Count]];
        }
        _types[index] = type;
    }

    /// <summary>Sets the type of every column, by position.</summary>
    public void SetTypes(IReadOnlyList<DeclaredType?> types)
    {
        if (types.Count != _columnNames.Count)
            throw new ArgumentException($"The table has {_columnNames.Count} columns, not {types.Count}.", nameof(types));
        for (int i = 0; i < types.Count; i++) SetType(i, types[i]);
    }

    /// <summary>A copy of the names, aliases and types, without the constraints.</summary>
    public TableSchema CopyColumns()
    {
        var copy = new TableSchema(_columnNames);
        CopyAliasesTo(copy);
        for (int i = 0; i < _columnNames.Count; i++) copy.SetType(i, TypeAt(i));
        return copy;
    }

    public int GetIndex(string name) => _columnToIndex.TryGetValue(name, out var index) ? index : -1;

    public string GetName(int index) => index >= 0 && index < _columnNames.Count ? _columnNames[index] : string.Empty;

    public int ColumnCount => _columnNames.Count;

    public bool Contains(string name) => _columnToIndex.ContainsKey(name);

    public void RemoveColumn(string name)
    {
        if (!_columnToIndex.Remove(name, out var removedAt)) return;
        _columnNames.RemoveAt(removedAt);
        _types?.RemoveAt(removedAt);
        // Only update indices for columns that came after the removed one — avoids full clear+rebuild.
        foreach (var key in _columnToIndex.Keys.ToList())
        {
            if (_columnToIndex[key] > removedAt)
                _columnToIndex[key]--;
        }
    }

    /// <summary>
    /// Removes multiple columns in one pass, rebuilding the index a single time.
    /// Prefer this over repeated <see cref="RemoveColumn"/> calls when dropping many columns.
    /// </summary>
    public void RemoveColumns(IReadOnlyCollection<string> names)
    {
        if (names.Count == 0) return;
        var nameSet = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        foreach (var n in nameSet) _columnToIndex.Remove(n);
        if (_types != null) _types = _types.Where((_, i) => !nameSet.Contains(_columnNames[i])).ToList();
        _columnNames.RemoveAll(n => nameSet.Contains(n));
        for (int i = 0; i < _columnNames.Count; i++) _columnToIndex[_columnNames[i]] = i;
    }

    /// <summary>
    /// Adds a secondary name for an existing column slot without allocating a new value position.
    /// The alias is visible to <see cref="GetIndex"/> but not to <see cref="ColumnCount"/>,
    /// <see cref="GetName"/>, or row iteration. Used to expose qualified names (e.g. <c>t6.d6</c>)
    /// alongside bare canonical names so lookups succeed without duplicating values.
    /// </summary>
    public void AddAlias(string aliasName, int canonicalIndex)
    {
        if (canonicalIndex >= 0 && canonicalIndex < _columnNames.Count)
            _columnToIndex.TryAdd(aliasName, canonicalIndex);
    }

    /// <summary>
    /// Copies alias entries (names that map to a different canonical name at the same index)
    /// into <paramref name="target"/>, remapping by canonical name. Call after canonical columns
    /// are added to the target so qualified lookups continue to resolve in combined rows.
    /// </summary>
    public void CopyAliasesTo(TableSchema target)
    {
        foreach (var kvp in _columnToIndex)
        {
            string name = kvp.Key;
            int idx = kvp.Value;
            if (!string.Equals(_columnNames[idx], name, StringComparison.OrdinalIgnoreCase))
            {
                int targetIdx = target.GetIndex(_columnNames[idx]);
                if (targetIdx >= 0) target.AddAlias(name, targetIdx);
            }
        }
    }

    /// <summary>
    /// Returns all alias names registered for a canonical column, i.e., names that resolve
    /// to the same slot but are not the primary canonical name stored in ColumnNames.
    /// </summary>
    public IEnumerable<string> EnumerateAliasesOf(string canonicalName)
    {
        if (!_columnToIndex.TryGetValue(canonicalName, out var idx)) yield break;
        foreach (var kvp in _columnToIndex)
            if (kvp.Value == idx && !string.Equals(kvp.Key, canonicalName, StringComparison.OrdinalIgnoreCase))
                yield return kvp.Key;
    }

    public void RenameColumn(string oldName, string newName)
    {
        if (!_columnToIndex.Remove(oldName, out var index)) return;
        _columnNames[index] = newName;
        _columnToIndex[newName] = index;
    }
}

/// <summary>
/// Identifies the original probe-side input row for data-quality replay of join-backed rows.
/// This is internal row metadata, not a logical table column.
/// </summary>
public sealed record DataQualityReplayProvenance(
    string SourceTable,
    Row SourceRow,
    bool JoinObservedN1 = false,
    string? JoinBuildTable = null,
    string? JoinNonReplayableReason = null);

/// <summary>
/// Represents a single row of tabular data.
/// Optimized for performance by using array-based storage when a <see cref="TableSchema"/> is provided.
/// </summary>
public class Row
{
    private TableSchema? _schema;
    private object?[]? _values;
    private Dictionary<string, object?>? _dynamicColumns;
    public TableSchema? Schema => _schema;
    public DataQualityReplayProvenance? DataQualityReplayProvenance { get; set; }

    /// <summary>
    /// True when this row is allowed to be missing columns the statement can name. An outer-join
    /// row with no match normally carries the other side's columns as NULL; the mark is only for
    /// the case where the other side had no rows and nothing declares its columns. An unknown
    /// column name reads as NULL on such a row and is an error on any other.
    /// </summary>
    public bool MayLackColumns { get; set; }

    /// <summary>
    /// A shared empty row with no schema or values. Use when an expression evaluator
    /// requires a row context but no column bindings are needed (e.g., evaluating
    /// literal start/end/step values in FOR loops, WHILE conditions, etc.).
    /// </summary>
    public static readonly Row Empty = new();

    public Row() { }

    public Row(TableSchema schema)
    {
        _schema = schema;
        _values = new object?[schema.ColumnCount];
    }

    public Row(TableSchema schema, object?[] values)
    {
        _schema = schema;
        _values = values;
    }

    /// <summary>
    /// Gets or sets the value of a column by name.
    /// </summary>
    public object? this[string columnName]
    {
        get
        {
            if (_schema != null)
            {
                int index = _schema.GetIndex(columnName);
                if (index >= 0) return _values != null && index < _values.Length ? _values[index] : null;
            }
            return _dynamicColumns != null && _dynamicColumns.TryGetValue(columnName, out var value) ? value : null;
        }
        set
        {
            if (_schema != null)
            {
                int index = _schema.GetIndex(columnName);
                if (index >= 0)
                {
                    EnsureValuesCapacity(index + 1);
                    _values![index] = value;
                    return;
                }
            }

            _dynamicColumns ??= new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            _dynamicColumns[columnName] = value;
        }
    }

    public object? this[int index]
    {
        get => _values != null && index >= 0 && index < _values.Length ? _values[index] : null;
        set
        {
            EnsureValuesCapacity(index + 1);
            _values![index] = value;
        }
    }

    public Dictionary<string, object?> Columns
    {
        get
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (_schema != null && _values != null)
            {
                for (int i = 0; i < Math.Min(_schema.ColumnCount, _values.Length); i++)
                {
                    dict[_schema.GetName(i)] = _values[i];
                }
            }
            if (_dynamicColumns != null)
            {
                foreach (var kvp in _dynamicColumns) dict[kvp.Key] = kvp.Value;
            }
            return dict;
        }
    }

    /// <summary>
    /// Estimates this row's managed-heap footprint in bytes, allocation-free. Used by the external
    /// engines' memory governor to bound an in-memory build by real bytes rather than by sampling the
    /// GC heap (which is process-wide and reactive). Deliberately an approximation — its job is to
    /// track byte growth proportionally, not to be exact. Covers both schema-backed values and
    /// dynamic columns (rows re-read from spill carry their columns as dynamic entries).
    /// </summary>
    public long EstimateHeapBytes()
    {
        long bytes = 64; // Row object + values array / dictionary header overhead (approximate)
        if (_values != null)
        {
            for (int i = 0; i < _values.Length; i++)
                bytes += 8 + EstimateValueBytes(_values[i]);
        }
        if (_dynamicColumns != null)
        {
            foreach (var kvp in _dynamicColumns)
                bytes += 24 + 2L * kvp.Key.Length + 8 + EstimateValueBytes(kvp.Value);
        }
        return bytes;
    }

    /// <summary>
    /// Estimates the boxed managed-heap cost of a single cell value. Numerics box at runtime (every
    /// number is a boxed <see cref="decimal"/> on the common path), strings cost header + UTF-16 chars.
    /// Shared with the external engines so key/array footprints use the same sizing.
    /// </summary>
    public static long EstimateValueBytes(object? value) => value switch
    {
        null => 0L,
        string s => 24L + 2L * s.Length,
        decimal => 32L,
        DateTime or DateOnly => 24L,
        bool => 24L,
        double or float or long or ulong or int or uint or short or ushort or byte or sbyte => 24L,
        Core.Data.ProtectedValue p => 24L + EstimateValueBytes(Core.Data.ProtectedValue.Reveal(p, Core.Data.RevealCapability.Computation)),
        _ => 32L
    };

    private void EnsureValuesCapacity(int capacity)
    {
        if (_values == null)
        {
            _values = new object?[capacity];
        }
        else if (capacity > _values.Length)
        {
            Array.Resize(ref _values, Math.Max(capacity, _values.Length * 2));
        }
    }

    /// <summary>
    /// Number of columns this row carries (schema slots + dynamic entries), allocation-free.
    /// Prefer this over <c>Columns.Count</c> on hot paths — the <see cref="Columns"/> property
    /// materializes a fresh dictionary on every access.
    /// </summary>
    public int ColumnCount => (_schema?.ColumnCount ?? 0) + (_dynamicColumns?.Count ?? 0);

    /// <summary>True when the row carries dynamic (non-schema) column entries.</summary>
    public bool HasDynamicColumns => _dynamicColumns is { Count: > 0 };

    /// <summary>Checks dynamic column names and order without materializing the row as a dictionary.</summary>
    public bool HasDynamicColumnLayout(IReadOnlyList<string> columnNames)
    {
        if ((_dynamicColumns?.Count ?? 0) != columnNames.Count) return false;
        if (_dynamicColumns == null) return true;

        int index = 0;
        foreach (var name in _dynamicColumns.Keys)
        {
            if (!string.Equals(name, columnNames[index++], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    public bool HasColumn(string columnName)
    {
        if (_schema != null && _schema.Contains(columnName)) return true;
        return _dynamicColumns != null && _dynamicColumns.ContainsKey(columnName);
    }

    /// <summary>
    /// Gets the value of a column by name without allocating a dictionary.
    /// Returns <see langword="false"/> if the column does not exist.
    /// </summary>
    public bool TryGetValue(string columnName, out object? value)
    {
        if (_schema != null)
        {
            int index = _schema.GetIndex(columnName);
            if (index >= 0)
            {
                value = _values != null && index < _values.Length ? _values[index] : null;
                return true;
            }
        }
        if (_dynamicColumns != null && _dynamicColumns.TryGetValue(columnName, out value))
            return true;
        value = null;
        return false;
    }

    /// <summary>
    /// Removes a dynamic column entry by name.
    /// For schema-backed columns the slot is zeroed; the column name remains in the schema
    /// (use <see cref="TableSchema.RemoveColumn"/> on the shared schema only when appropriate).
    /// For dynamic columns the entry is removed from the dictionary.
    /// </summary>
    public void RemoveColumn(string columnName)
    {
        if (_schema != null)
        {
            int index = _schema.GetIndex(columnName);
            if (index >= 0 && _values != null && index < _values.Length)
            {
                _values[index] = null;
                return;
            }
        }
        _dynamicColumns?.Remove(columnName);
    }

    internal void RemoveSchemaSlotAt(int index)
    {
        if (_values == null || index < 0 || index >= _values.Length) return;

        var newValues = new object?[_values.Length - 1];
        if (index > 0)
            Array.Copy(_values, 0, newValues, 0, index);
        if (index < _values.Length - 1)
            Array.Copy(_values, index + 1, newValues, index, _values.Length - index - 1);
        _values = newValues;
    }

    internal void RemoveSchemaSlotsAt(IReadOnlyCollection<int> indices)
    {
        if (_values == null || indices.Count == 0) return;

        var removeSet = new HashSet<int>(indices.Where(index => index >= 0 && index < _values.Length));
        if (removeSet.Count == 0) return;

        var newValues = new object?[_values.Length - removeSet.Count];
        int write = 0;
        for (int read = 0; read < _values.Length; read++)
        {
            if (!removeSet.Contains(read))
                newValues[write++] = _values[read];
        }
        _values = newValues;
    }

    /// <summary>
    /// Returns an enumerable of all column names (both schema-defined and dynamic).
    /// Optimized to avoid creating a full dictionary copy.
    /// </summary>
    public IEnumerable<string> GetColumnNames()
    {
        if (_schema != null)
        {
            foreach (var name in _schema.ColumnNames) yield return name;
        }

        if (_dynamicColumns != null)
        {
            foreach (var name in _dynamicColumns.Keys) yield return name;
        }
    }

    /// <summary>
    /// Invokes <paramref name="action"/> for each column name/value pair without allocating a dictionary.
    /// Prefer this over <see cref="Columns"/> in hot-path code (joins, projections).
    /// </summary>
    public void ForEachColumn(Action<string, object?> action)
    {
        if (_schema != null && _values != null)
        {
            int count = Math.Min(_schema.ColumnCount, _values.Length);
            for (int i = 0; i < count; i++)
                action(_schema.GetName(i), _values[i]);
        }
        if (_dynamicColumns != null)
        {
            foreach (var kvp in _dynamicColumns) action(kvp.Key, kvp.Value);
        }
    }

    internal void SetSchema(TableSchema schema)
    {
        if (_schema == schema) return;

        // Fast path: re-schema-ing between layout-identical schema instances (same names, same
        // order) is the common per-row case on ingest/readback (batch schema -> table schema).
        // Positional identity mapping is exactly what the occurrence-based migration below produces
        // for identical layouts — including duplicate names — so keep the values array and skip the
        // per-row occurrence dictionary (~10% of the Gate F round-trip's total allocation; see
        // certification-results/README.md#spill-allocation).
        if (_values != null && _schema != null && _dynamicColumns == null
            && _values.Length == schema.ColumnCount && HasSameLayout(_schema, schema))
        {
            _schema = schema;
            return;
        }

        var oldSchema = _schema;
        var oldValues = _values;
        _schema = schema;
        _values = new object?[schema.ColumnCount];

        // 1. Migrate values from old schema if it existed
        if (oldSchema != null && oldValues != null)
        {
            var oldOccurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Math.Min(oldSchema.ColumnCount, oldValues.Length); i++)
            {
                var name = oldSchema.GetName(i);
                if (!oldOccurrences.TryGetValue(name, out int occurrence))
                {
                    occurrence = 0;
                }
                oldOccurrences[name] = occurrence + 1;

                int newIdx = FindOccurrenceIndex(_schema, name, occurrence);
                if (newIdx >= 0)
                {
                    _values[newIdx] = oldValues[i];
                }
                else
                {
                    // Move to dynamic columns if no longer in schema
                    _dynamicColumns ??= new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    _dynamicColumns[name] = oldValues[i];
                }
            }
        }

        // 2. Migrate values from dynamic columns that are now included in the schema
        if (_dynamicColumns != null)
        {
            var keysToRemove = new List<string>();
            foreach (var kvp in _dynamicColumns)
            {
                int idx = _schema.GetIndex(kvp.Key);
                if (idx >= 0)
                {
                    _values[idx] = kvp.Value;
                    keysToRemove.Add(kvp.Key);
                }
            }
            foreach (var k in keysToRemove) _dynamicColumns.Remove(k);
            if (_dynamicColumns.Count == 0) _dynamicColumns = null;
        }
    }

    /// <summary>Same column names in the same order (duplicates included), compared case-insensitively.</summary>
    private static bool HasSameLayout(TableSchema a, TableSchema b)
    {
        if (a.ColumnCount != b.ColumnCount) return false;
        for (int i = 0; i < a.ColumnCount; i++)
        {
            if (!string.Equals(a.GetName(i), b.GetName(i), StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static int FindOccurrenceIndex(TableSchema schema, string columnName, int occurrenceIndex)
    {
        int currentOccurrence = 0;
        for (int i = 0; i < schema.ColumnCount; i++)
        {
            if (string.Equals(schema.GetName(i), columnName, StringComparison.OrdinalIgnoreCase))
            {
                if (currentOccurrence == occurrenceIndex)
                {
                    return i;
                }
                currentOccurrence++;
            }
        }
        return -1;
    }

    /// <summary>
    /// Clone whose lookups resolve through <paramref name="schema"/>. When the layouts match (same
    /// names, same order — e.g. an alias-bearing copy of this row's schema) this is a values-array
    /// copy plus a schema swap, with no per-column migration: the allocation-free way for query
    /// engines to attach qualified-name evaluation schemas to streamed rows.
    /// </summary>
    public Row CloneWithSchema(TableSchema schema)
    {
        var copy = Clone();
        copy.SetSchema(schema);
        return copy;
    }

    public Row CloneWithoutReplayProvenance()
    {
        return CloneCore(includeReplayProvenance: false);
    }

    public Row Clone() => CloneCore(includeReplayProvenance: true);

    private Row CloneCore(bool includeReplayProvenance)
    {
        Row row;
        if (_schema != null)
        {
            var newValues = _values != null ? (object?[])_values.Clone() : null;
            row = new Row(_schema, newValues!);
        }
        else
        {
            row = new Row();
        }

        if (_dynamicColumns != null)
        {
            foreach (var kvp in _dynamicColumns) row[kvp.Key] = kvp.Value;
        }
        row.MayLackColumns = MayLackColumns;
        row.DataQualityReplayProvenance = includeReplayProvenance && DataQualityReplayProvenance is not null
            ? DataQualityReplayProvenance with { SourceRow = DataQualityReplayProvenance.SourceRow.CloneWithoutReplayProvenance() }
            : null;
        return row;
    }

    public override string ToString()
    {
        return string.Join(", ", Columns.Select(kv => $"{kv.Key}: {kv.Value ?? "NULL"}"));
    }
}

/// <summary>
/// Represents a set of tabular data in memory.
/// Optimized for batch processing with a shared <see cref="TableSchema"/>.
/// </summary>
public class DataTable
{
    public TableSchema Schema { get; set; } = new(Enumerable.Empty<string>());
    public List<Row> Rows { get; } = new();

    public List<string> ColumnNames => Schema.ColumnNames.ToList();

    public long ExecutionTimeMs { get; set; }
    public int RowsAffected { get; set; } = -1; // -1 means not applicable/unknown
    public int TotalRowsMatched { get; set; }
    public int ResultSetIndex { get; set; }
    public bool IsRowCount { get; init; }
    public bool IsRowset => !IsRowCount && Schema.ColumnNames.Count > 0;
    public bool IsCapped { get; set; }

    public IDataValidator? Validator { get; set; }

    private readonly Dictionary<TableConstraintInfo, HashSet<object>> _constraintCaches = new();

    /// <summary>
    /// Returns this table with other column names, in the same order. Values keep their position. The rows are not copied
    /// when the names stay the same.
    /// </summary>
    public DataTable WithColumnNames(IReadOnlyList<string> names)
    {
        if (names.Count != Schema.ColumnCount)
            throw new ArgumentException($"The table has {Schema.ColumnCount} columns, not {names.Count}.", nameof(names));
        if (names.SequenceEqual(Schema.ColumnNames, StringComparer.Ordinal)) return this;

        var renamed = new DataTable
        {
            Schema = new TableSchema(names),
            ExecutionTimeMs = ExecutionTimeMs,
            RowsAffected = RowsAffected,
            TotalRowsMatched = TotalRowsMatched,
            ResultSetIndex = ResultSetIndex,
            IsRowCount = IsRowCount,
            IsCapped = IsCapped
        };
        for (int i = 0; i < names.Count; i++) renamed.Schema.SetType(i, Schema.TypeAt(i));
        foreach (var row in Rows)
        {
            var values = new object?[names.Count];
            for (int i = 0; i < values.Length; i++) values[i] = row[i];
            renamed.Rows.Add(new Row(renamed.Schema, values)
            {
                MayLackColumns = row.MayLackColumns,
                DataQualityReplayProvenance = row.DataQualityReplayProvenance
            });
        }
        return renamed;
    }

    /// <summary>Returns this table with a number added to each repeated column name. See <see cref="TableSchema.MakeUnique"/>.</summary>
    public DataTable WithUniqueColumnNames() => WithColumnNames(TableSchema.MakeUnique(Schema.ColumnNames));

    public void SetColumns(IEnumerable<string> columns, IEnumerable<TableConstraintInfo>? constraints = null)
    {
        Schema = new TableSchema(columns, constraints);
        _constraintCaches.Clear();
    }

    /// <summary>Takes the column names and the declared types of another table.</summary>
    public void SetColumnsOf(DataTable source)
    {
        SetColumns(source.ColumnNames);
        for (int i = 0; i < Schema.ColumnCount; i++) Schema.SetType(i, source.Schema.TypeAt(i));
    }

    public void Clear()
    {
        Rows.Clear();
        _constraintCaches.Clear();
    }

    public void AddColumn(string columnName)
    {
        Schema.AddColumn(columnName);
    }

    public void RemoveColumn(string columnName)
    {
        int removedAt = Schema.GetIndex(columnName);
        if (removedAt >= 0)
        {
            foreach (var row in Rows)
                row.RemoveSchemaSlotAt(removedAt);
        }
        Schema.RemoveColumn(columnName);
    }

    public void RemoveColumns(IReadOnlyCollection<string> columnNames)
    {
        if (columnNames.Count > 0)
        {
            var removedIndices = columnNames
                .Select(Schema.GetIndex)
                .Where(index => index >= 0)
                .ToArray();
            if (removedIndices.Length > 0)
            {
                foreach (var row in Rows)
                    row.RemoveSchemaSlotsAt(removedIndices);
            }
        }
        Schema.RemoveColumns(columnNames);
    }

    public void RenameColumn(string oldName, string newName)
    {
        Schema.RenameColumn(oldName, newName);
    }

    public System.Threading.Tasks.Task AddRowAsync(Row row)
    {
        PrepareRowForAdd(row);

        if (!AnyConstraintRequiresAsyncValidation())
        {
            ValidateSynchronousConstraints(row);
            IncrementRowsAdded();
            Rows.Add(row);
            return System.Threading.Tasks.Task.CompletedTask;
        }

        return AddRowWithAsyncConstraints(row);
    }

    /// <summary>
    /// Allocation-free equivalent of <c>Schema.Constraints.Any(RequiresAsyncValidation)</c>.
    /// AddRowAsync runs once per row on the hottest ingest paths; the LINQ form allocated a fresh
    /// instance-method delegate plus a boxed list enumerator per call (~1.7 GB per 10M rows in the
    /// Gate F round-trip profile).
    /// </summary>
    private bool AnyConstraintRequiresAsyncValidation()
    {
        var constraints = Schema.Constraints;
        for (int i = 0; i < constraints.Count; i++)
            if (RequiresAsyncValidation(constraints[i])) return true;
        return false;
    }

    private async System.Threading.Tasks.Task AddRowWithAsyncConstraints(Row row)
    {
        foreach (var constraint in Schema.Constraints)
        {
            if (constraint.Type == ConstraintType.Check && Validator != null && constraint.Expression != null)
            {
                if (!await Validator.ValidateCheckConstraint(constraint.Expression, row))
                {
                    throw new Core.Common.Exceptions.ExecutionException($"Check constraint violation: {constraint.Name ?? "unnamed"}");
                }
            }
            else if (constraint.Type == ConstraintType.ForeignKey && Validator != null && constraint.ForeignKey != null)
            {
                if (!await Validator.ValidateForeignKey(constraint.ForeignKey, constraint.Columns, row))
                {
                    var vals = string.Join(", ", constraint.Columns.Select(c => row[c]?.ToString() ?? "NULL"));
                    throw new Core.Common.Exceptions.ExecutionException($"Foreign key violation: {constraint.Name ?? "unnamed"} (values: {vals})");
                }
            }
        }

        ValidateSynchronousConstraints(row);
        IncrementRowsAdded();
        Rows.Add(row);
    }

    private void PrepareRowForAdd(Row row)
    {
        if (row.Schema == null) row.SetSchema(Schema);
        else if (row.Schema != Schema) row.SetSchema(Schema);

    }

    private static void IncrementRowsAdded()
    {
        ETL_SQL.Core.Common.ExecutionNode.Current.Value?.IncrementRows();
    }

    private void ValidateSynchronousConstraints(Row row)
    {
        foreach (var constraint in Schema.Constraints)
        {
            if (constraint.Type != ConstraintType.PrimaryKey && constraint.Type != ConstraintType.Unique)
                continue;

            if (!_constraintCaches.TryGetValue(constraint, out var cache))
            {
                cache = new HashSet<object>(new RowEqualityComparer(constraint.Columns, Schema));
                _constraintCaches[constraint] = cache;
                foreach (var r in Rows) cache.Add(r);
            }

            if (!cache.Add(row))
                ThrowUniqueViolation(constraint, row);
        }
    }

    // Kept out of ValidateSynchronousConstraints: the error-message lambda captures `row`, and the
    // compiler allocates that closure at method entry — once per AddRowAsync call, even with zero
    // constraints (~1 GB per 10M rows in the Gate F round-trip profile). In a separate throw helper
    // the closure only exists on the violation path.
    private static void ThrowUniqueViolation(TableConstraintInfo constraint, Row row)
    {
        var vals = string.Join(", ", constraint.Columns.Select(c => row[c]?.ToString() ?? "NULL"));
        throw new Core.Common.Exceptions.ExecutionException(
            $"Unique constraint violation: {constraint.Name ?? "unnamed"} (values: {vals})");
    }

    private bool RequiresAsyncValidation(TableConstraintInfo constraint) =>
        Validator != null
        && ((constraint.Type == ConstraintType.Check && constraint.Expression != null)
            || (constraint.Type == ConstraintType.ForeignKey && constraint.ForeignKey != null));

    private class RowEqualityComparer : IEqualityComparer<object>
    {
        private readonly List<int> _colIndices;
        public RowEqualityComparer(List<string> columns, TableSchema schema)
        {
            _colIndices = columns.Select(c => schema.GetIndex(c)).ToList();
        }

        public new bool Equals(object? x, object? y)
        {
            if (x is not Row rx || y is not Row ry) return object.Equals(x, y);
            foreach (var idx in _colIndices)
            {
                if (!object.Equals(ValueComparison.ComparableKey(rx[idx]), ValueComparison.ComparableKey(ry[idx]))) return false;
            }
            return true;
        }

        public int GetHashCode(object obj)
        {
            if (obj is not Row r) return obj.GetHashCode();
            var hash = new HashCode();
            foreach (var idx in _colIndices) hash.Add(ValueComparison.ComparableKey(r[idx]));
            return hash.ToHashCode();
        }
    }


    public Row NewRow() => new(Schema);

    public DataTable Clone()
    {
        var dt = new DataTable { Schema = Schema };
        foreach (var row in Rows) dt.Rows.Add(row.Clone());
        return dt;
    }
}
