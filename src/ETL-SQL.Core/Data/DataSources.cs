using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Spill;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Data;

public struct CompositeKey : IEquatable<CompositeKey>
{
    private readonly object?[] _values;
    private readonly int _hashCode;

    public CompositeKey(object?[] values)
    {
        _values = values;
        var hash = new HashCode();
        foreach (var v in values) hash.Add(v);
        _hashCode = hash.ToHashCode();
    }

    public bool Equals(CompositeKey other)
    {
        if (_values.Length != other._values.Length) return false;
        for (int i = 0; i < _values.Length; i++)
        {
            if (!object.Equals(_values[i], other._values[i])) return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => obj is CompositeKey other && Equals(other);
    public override int GetHashCode() => _hashCode;
    public override string ToString() => $"({string.Join(", ", _values)})";
    public long EstimateHeapBytes()
    {
        long bytes = 32L + (long)_values.Length * IntPtr.Size;
        foreach (var value in _values) bytes += Row.EstimateValueBytes(value);
        return bytes;
    }
}

/// <summary>
/// Defines methods for validating row-level constraints (CHECK, FOREIGN KEY).
/// </summary>
public interface IDataValidator
{
    /// <summary>Validates a check constraint expression against a row.</summary>
    Task<bool> ValidateCheckConstraint(Expression expression, Row row);
    /// <summary>Validates that a foreign key reference exists in the target table.</summary>
    Task<bool> ValidateForeignKey(ForeignKeyReference reference, List<string> sourceColumns, Row row);
    /// <summary>Whether the foreign key refers to <paramref name="table"/> itself.</summary>
    bool IsForeignKeyTo(ForeignKeyReference reference, InMemoryDataSource table) => false;
}

public interface ITransactionalDataSource : IDataSource
{
    /// <summary>
    /// The provider's open transaction, shared by every clone of this connection that takes part in
    /// it, or null when none is open. It identifies one transaction for the effect register: a provider that does not expose it has its sends never cleared by a rollback.
    /// </summary>
    object? ActiveTransaction => null;

    Task BeginTransactionAsync();
    Task BeginTransactionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return BeginTransactionAsync();
    }

    Task CommitAsync();
    Task CommitAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return CommitAsync();
    }

    Task RollbackAsync();
    Task RollbackAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return RollbackAsync();
    }
}

/// <summary>Compares the rows a destination holds now with the ones a statement read, and throws <see cref="ETL_SQL.Core.Common.Exceptions.DestinationChangedException"/> when they differ.</summary>
public delegate Task CurrentRowsCheck(IAsyncEnumerable<DataTable> currentRows, CancellationToken cancellationToken);

/// <summary>
/// #260: replaces a table with a result that was computed from its own rows, as MERGE does. Rows that another session
/// changed since they were read would be lost, so the destination hands its current rows to a check before it removes
/// anything. A transactional destination locks them first, so nothing can change between the check and the commit.
/// </summary>
public interface ICheckedReplacement : IDataSource
{
    Task<WriteResult> ReplaceAsync(IAsyncEnumerable<DataTable> batches, CurrentRowsCheck check, CancellationToken cancellationToken);
}

/// <summary>
/// Base interface for all data sources (Files, SQL Databases, In-Memory).
/// </summary>
public interface IDataSource : IAsyncDisposable
{
    /// <summary>Streams the data source content in batches.</summary>
    IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000);
    /// <summary>Streams the data source content in batches and observes cancellation during enumeration.</summary>
    async IAsyncEnumerable<DataTable> ReadBatches(
        int batchSize,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var batch in ReadBatches(batchSize).WithCancellation(cancellationToken))
            yield return batch;
    }
    /// <summary>Writes batches of data into the data source. If append is true, existing data is preserved.</summary>
    Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false);
    /// <summary>Writes batches of data and observes cancellation while consuming the source stream.</summary>
    Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
        WriteBatches(ApplyCancellation(batches, cancellationToken), append);
    /// <summary>
    /// The same, and says how many rows arrived (#633). The engine writes with this one. A connector that can write must
    /// answer it: <c>ConnectorContractTests</c> checks that.
    /// </summary>
    async Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
    {
        await WriteBatches(batches, append, cancellationToken);
        return WriteResult.NotStated;
    }
    /// <summary>Removes all data from the data source.</summary>
    Task TruncateAsync() => throw new NotSupportedException($"TRUNCATE is not supported for {GetType().Name}");
    /// <summary>Returns the list of column names in the data source.</summary>
    Task<IEnumerable<string>> GetColumnsAsync();
    /// <summary>Returns the list of column names and observes cancellation before schema resolution.</summary>
    Task<IEnumerable<string>> GetColumnsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return GetColumnsAsync();
    }
    /// <summary>Creates a state snapshot of the data source for transaction support.</summary>
    object? Snapshot();
    /// <summary>Restores the data source to a previous state snapshot.</summary>
    void Restore(object? snapshot);
    /// <summary>Returns a new data source instance scoped to a specific table.</summary>
    IDataSource WithTable(string tableName);
    /// <summary>The physical or logical path to the data source.</summary>
    string Path { get; }
    /// <summary>Returns a catalog metadata provider for this connection, or <c>null</c> if not supported.</summary>
    ICatalogMetadataProvider? GetCatalogProvider() => null;
    /// <summary>The options used to create this data source.</summary>
    Dictionary<string, string>? Options { get; }
    /// <summary>The type name of the connector that created this data source (e.g., MSSQL, FLATFILE).</summary>
    string ConnectorType { get; }

    /// <summary>#343: how this source replaces and changes what it holds. It must match <see cref="IConnector.DescribeWrites"/>.</summary>
    WriteContract Writes => WriteContract.Undeclared;

    /// <summary>
    /// Asked before a statement reads or changes anything (#633): what the real table allows, beyond what
    /// <see cref="Writes"/> says about every table. A refusal stops the statement. The connector must still refuse
    /// during the write, because a write can also reach it without this question.
    /// </summary>
    Task<IReadOnlyList<WriteNotice>> CheckAsync(WritePlan plan, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<WriteNotice>>([]);

    /// <summary>The columns and their declared types (#634), if the source knows them without reading. Null otherwise.</summary>
    TableSchema? DeclaredSchema => null;

    /// <summary>
    /// Credential-free server/database pair used to label this connection in lineage
    /// (<c>localhost:EDW.dbo.Patient</c>). Connectors that can parse their own connection string
    /// override this; the default reports nothing and lineage falls back to <see cref="Path"/>.
    /// Never return a user name, password, or the raw connection string.
    /// </summary>
    (string? Server, string? Database) GetLineageLocation() => (null, null);
    /// <summary>Returns the list of tables in the data source (for multi-table sources).</summary>
    Task<IEnumerable<string>> GetTablesAsync() => Task.FromResult(Enumerable.Empty<string>());
    /// <summary>Returns table names and observes cancellation before schema resolution.</summary>
    Task<IEnumerable<string>> GetTablesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return GetTablesAsync();
    }
    /// <summary>Returns the options used to create this data source, with sensitive values masked.</summary>
    IReadOnlyDictionary<string, string> GetConfig()
    {
        var config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Options != null)
        {
            foreach (var kv in Options)
            {
                config[kv.Key] = SecretRedactor.IsSensitiveKey(kv.Key)
                    || kv.Key.Contains("CONNECTIONSTRING", StringComparison.OrdinalIgnoreCase)
                    || SecretRedactor.LooksSensitiveValue(kv.Value)
                    ? SecretRedactor.Mask
                    : SecretRedactor.Redact(kv.Value) ?? string.Empty;
            }
        }
        return config;
    }

    /// <summary>Checks if a row with matching column values exists in the data source.</summary>
    async Task<bool> ExistsAsync(List<string> columns, List<object?> values)
    {
        await foreach (var batch in ReadBatches())
            if (batch.Rows.Exists(row => InMemoryDataSource.HasValues(row, columns, values))) return true;
        return false;
    }
    Task<bool> ExistsAsync(List<string> columns, List<object?> values, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExistsAsync(columns, values);
    }

    private static async IAsyncEnumerable<DataTable> ApplyCancellation(
        IAsyncEnumerable<DataTable> batches,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var batch in batches.WithCancellation(cancellationToken))
            yield return batch;
    }
}

/// <summary>
/// Optional capability for data sources that can prune engine-owned data-quality capture rows
/// with a bounded connector-side delete.
/// </summary>
public interface IDataQualityRetentionPruner
{
    /// <summary>
    /// Deletes data-quality capture rows older than <paramref name="cutoffUtc"/>.
    /// Implementations MUST NOT delete rows whose disposition is still in flight — a
    /// <c>released</c> row is a steward's pending fix waiting to be replayed, and pruning it
    /// silently discards that work. Only terminal dispositions age out.
    /// </summary>
    Task<int> PruneDataQualityRowsAsync(
        string timestampColumn,
        DateTime cutoffUtc,
        string scopeColumn,
        string scopeValue,
        CancellationToken cancellationToken);
}

/// <summary>Optional row-count estimate used to choose bounded operators before consuming a source.</summary>
public interface IEstimatedCardinalityDataSource
{
    long EstimatedRowCount { get; }
}

/// <summary>
/// Optional exact-count capability for sources that can validate their physical backing store
/// without reconstructing every row. Implementations must consume all persisted data and verify
/// that the physical count agrees with their logical row count before returning.
/// </summary>
public interface IValidatedRowCountDataSource
{
    Task<long> CountRowsValidatedAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional fast-path contract for sources that can expose native typed column buffers. Existing
/// <see cref="IDataSource.ReadBatches"/> remains the compatibility path for row-based consumers.
/// </summary>
public interface IColumnarDataSource
{
    /// <summary>
    /// Returns retained native batches. The consumer owns each returned reference and must dispose it.
    /// <paramref name="batchSize"/> is a preferred size; immutable stored segments may be larger.
    /// </summary>
    IAsyncEnumerable<ColumnBatch> ReadColumnBatches(
        int batchSize = 10000,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A native source whose column-batch enumeration can be restarted after a planner probe or
/// memory-pressure rejection without changing the logical result.
/// </summary>
public interface IReplayableColumnarDataSource : IColumnarDataSource;

/// <summary>Optional native append contract paired with <see cref="IColumnarDataSource"/>.</summary>
public interface IColumnarDataSink
{
    /// <summary>
    /// Appends native batches without a row conversion. Ownership of each successfully accepted
    /// batch transfers to the sink.
    /// </summary>
    Task WriteColumnBatches(
        IAsyncEnumerable<ColumnBatch> batches,
        bool append = false,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional: how a connector binds the values of a native block's markers (<c>EXECUTE conn WITH
/// (...) BEGIN ... END</c>, <c>EXEC (...) AT conn WITH (...)</c>, a remote procedure call). Only
/// those forms apply it; the query compiler's own pushdown parameters keep their usual binding.
/// </summary>
public interface INativeParameterBinding
{
    object? ToNativeParameter(object? value);
}

/// <summary>One argument of a remote procedure call: named (<c>@Status = 'A'</c>) or positional.</summary>
public sealed record ProcedureArgument(string? Name, object? Value, bool IsOutput);

/// <summary>
/// What a remote procedure returned: its rowsets in order, and the final value of each
/// <c>OUTPUT</c> argument, keyed by the argument's position in the call.
/// </summary>
public sealed record ProcedureCallResult(IReadOnlyList<DataTable> ResultSets, IReadOnlyDictionary<int, object?> OutputValues);

/// <summary>
/// Optional: a database connector that calls its own stored procedures, for
/// <c>EXECUTE conn.schema.proc @a = 1, @b = @v OUTPUT [INTO #t]</c>. The procedure name is the
/// part after the connection name; arguments are always bound as parameters.
/// </summary>
public interface IStoredProcedureSource
{
    Task<ProcedureCallResult> ExecuteProcedureAsync(
        string procedureName, IReadOnlyList<ProcedureArgument> arguments, CancellationToken cancellationToken);
}

/// <summary>
/// Per-call options for <see cref="IDatabaseSource.ExecuteRawSql(string, IEnumerable{object?}?, RawSqlExecutionOptions, CancellationToken)"/>.
/// </summary>
public sealed record RawSqlExecutionOptions(
    bool AllowBareQuestionMark = true,
    int? TimeoutSeconds = null);

public interface IDatabaseSource : IDataSource
{
    Task<string> GetVersionAsync();
    HashSet<string> GetSupportedFunctions();
    IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null);
    async IAsyncEnumerable<DataTable> ExecuteRawSql(
        string sql,
        IEnumerable<object?>? parameters,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var batch in ExecuteRawSql(sql, parameters).WithCancellation(cancellationToken))
            yield return batch;
    }
    IAsyncEnumerable<DataTable> ExecuteRawSql(
        string sql,
        IEnumerable<object?>? parameters,
        bool allowBareQuestionMark,
        CancellationToken cancellationToken)
        => ExecuteRawSql(sql, parameters, cancellationToken);
    IAsyncEnumerable<DataTable> ExecuteRawSql(
        string sql,
        IEnumerable<object?>? parameters,
        RawSqlExecutionOptions options,
        CancellationToken cancellationToken = default)
        => options.AllowBareQuestionMark
            ? ExecuteRawSql(sql, parameters, cancellationToken)
            : ExecuteRawSql(sql, parameters, allowBareQuestionMark: false, cancellationToken);
    string ConnectionString { get; }
    string Dialect { get; }
    Task<IEnumerable<string>> GetViewsAsync();
    Task<IEnumerable<string>> GetViewsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return GetViewsAsync();
    }

    Task<IEnumerable<string>> GetColumnsAsync(string tableName);
    Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return GetColumnsAsync(tableName);
    }
    /// <summary>
    /// True when this connector can execute arbitrary SQL natively (SQL Server, Postgres, etc.).
    /// False for file-based connectors (FlatFile, JSON, XML) that only support full-table reads.
    /// </summary>
    bool SupportsSqlPushdown { get; }
}

/// <summary>
/// Represents an in-memory data store with indexing and constraint validation support.
/// Used for temporary tables, MOCKDB, and intermediate query results.
/// </summary>
/// <summary>
/// Parsed <c>INT(n)</c> / <c>INT(n,+)</c> / <c>INT(n,-)</c> digit-and-sign constraint.
/// </summary>
/// <remarks>
/// The declared type is schema-level and identical for every row, but the original implementation
/// ran <c>Regex.Match</c> against it once per column per row. On a 1M-row scan that is millions of
/// matches computing the same answer, and it cost roughly 14% of elapsed time on the certification
/// suite's streaming scenarios. Parsing is now done once per distinct type string and cached.
/// </remarks>
internal readonly record struct IntegerConstraint(int Digits, string Sign)
{
    private static readonly System.Text.RegularExpressions.Regex Pattern = new(
        @"^(\w+)\((\d+)(?:,([+-]))?\)$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase
            | System.Text.RegularExpressions.RegexOptions.Compiled
            | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IntegerConstraint?> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns the constraint for a declared type, or null when it is not a sized integer.</summary>
    internal static IntegerConstraint? For(string? dataType)
    {
        if (string.IsNullOrEmpty(dataType)) return null;
        // A declared type has very low cardinality, so the cache stays tiny regardless of row count.
        return Cache.GetOrAdd(dataType!, static type =>
        {
            var match = Pattern.Match(type);
            if (!match.Success) return null;

            var name = match.Groups[1].Value;
            bool isInteger =
                name.Equals("INT", StringComparison.OrdinalIgnoreCase)
                || name.Equals("INTEGER", StringComparison.OrdinalIgnoreCase)
                || name.Equals("BIGINT", StringComparison.OrdinalIgnoreCase)
                || name.Equals("SMALLINT", StringComparison.OrdinalIgnoreCase)
                || name.Equals("TINYINT", StringComparison.OrdinalIgnoreCase);

            if (!isInteger || !int.TryParse(match.Groups[2].Value, out var digits)) return null;
            return new IntegerConstraint(digits, match.Groups[3].Value);
        });
    }

    /// <summary>Returns the number when CAST may give it this type.</summary>
    internal object Check(object number, string typeName)
    {
        var value = Convert.ToDecimal(number, System.Globalization.CultureInfo.InvariantCulture);
        if (Sign == "+" && value < 0 || Sign == "-" && value > 0
            || Math.Abs(value).ToString(System.Globalization.CultureInfo.InvariantCulture).Length > Digits)
            throw new ExecutionException($"Failed to cast value '{TypeConverter.MessageText(number)}' to type '{typeName}': the type does not allow it.");
        return number;
    }
}

public class InMemoryDataSource : IDataSource, ISpillable, IEstimatedCardinalityDataSource, IValidatedRowCountDataSource, IEngineLocalDataSource
{
    private readonly List<DataTable> _batches = new();
    private readonly SemaphoreSlim _lock = new(1, 1);
    public string Path => "";
    public Dictionary<string, string>? Options => null;
    public string ConnectorType => "INMEMORY";

    /// <summary>
    /// Creates an unregistered empty copy with identical column order, schema, constraints, and
    /// settings so temp-table replacements can populate it safely before swapping (#259).
    /// </summary>
    public InMemoryDataSource CreateEmptyCopy()
    {
        var copy = new InMemoryDataSource
        {
            ExecutionContext = ExecutionContext,
            Validator = Validator,
            MaxInMemoryBatches = MaxInMemoryBatches,
            ReplaceOnConflict = ReplaceOnConflict,
            SpillExtentTargetBytes = SpillExtentTargetBytes,
            _identity = _identity,
        };
        if (_columnOrder.Count > 0)
        {
            var ordered = _columnOrder
                .Where(name => Schema.ContainsKey(name))
                .Select(name => Schema[name])
                .ToArray();
            copy.SetSchema(ordered, TableConstraints);
        }
        else if (Schema.Count > 0)
        {
            copy.SetSchema(Schema.Values, TableConstraints);
        }
        foreach (var (column, type) in _carriedTypes) copy._carriedTypes[column] = type;
        copy._carriedTypesKnown = _carriedTypesKnown;
        foreach (var columns in _index.IndexedColumnSets)
            copy.CreateIndex(columns, _index.IsUnique(_index.GetIndexKey(columns)));
        return copy;
    }
    private readonly List<string> _columnOrder = new();
    // The declared types of the columns whose definition has none, such as those of SELECT INTO (#634). They come with
    // the first batch. The definition must not name them, because its type converts values.
    private readonly Dictionary<string, DeclaredType> _carriedTypes = new(StringComparer.OrdinalIgnoreCase);
    private bool _carriedTypesKnown;
    public Dictionary<string, ColumnDefinition> Schema { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly InMemoryTableIndex _index = new();
    public List<TableConstraint> TableConstraints { get; private set; } = new();
    public IDataValidator? Validator { get; set; }

    // Preserve source aliases on work tables without adding physical columns.
    public TableSchema? SourceAliases { get; set; }

    public int MaxInMemoryBatches { get; set; } = LanguageMetadata.DefaultMaxInMemoryBatches;
    public bool ReplaceOnConflict { get; set; } = false;

    /// <summary>
    /// Refuses a row that breaks a constraint even with SKIP_ERROR. A changed row that is skipped would be deleted (#373).
    /// </summary>
    public bool RefusesInvalidRows { get; set; }

    private bool SkipsInvalidRows => ExecutionContext?.SkipError == true && !RefusesInvalidRows;

    private readonly ConcurrentQueue<string> _spillChunkNames = new();
    public int SpillChunkCount => _spillChunkNames.Count;
    /// <summary>
    /// Approximate uncompressed payload target for a sequential spill extent. Logical input
    /// batches are appended to the same extent until this target is reached.
    /// </summary>
    public long SpillExtentTargetBytes { get; set; } = 128L * 1024 * 1024;
    public long SpillTotalBytes { get; private set; } = 0;
    private long _totalRowCount = 0;
    private long _residentEstimatedBytes;
    private IMemoryGrantLease? _memoryLease;
    public long EstimatedRowCount => _totalRowCount;
    private IExecutionContext? _executionContext;
    public IExecutionContext? ExecutionContext
    {
        get => _executionContext;
        set
        {
            IMemoryGrantLease? candidateLease = value == null
                ? null
                : (value.MemoryArbiter ?? MemoryGrantArbiter.Shared).AcquireLease();
            if (_residentEstimatedBytes > 0 &&
                candidateLease?.RegisterAndCheckSpill(_residentEstimatedBytes) == true)
            {
                candidateLease.Dispose();
                throw new ExecutionException(
                    $"In-memory table requires {_residentEstimatedBytes:N0} bytes, exceeding the process memory grant.");
            }

            SpillList(_executionContext)?.UnregisterSpillable(this);
            _memoryLease?.Dispose();
            _executionContext = value;
            _memoryLease = candidateLease;
            SpillList(value)?.RegisterSpillable(this);
        }

    }

    /// <summary>The host's list of tables that can spill; null once the host has shut down.</summary>
    private static IBufferManager? SpillList(IExecutionContext? context)
    {
        try
        {
            return context?.ServiceProvider?.GetService<IBufferManager>();
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    public long MemoryUsageBytes
    {
        get
        {
            long indexBytes = _index.Count * 128L; // Simplified
            // Spilled chunks are ON DISK, so they don't count towards CURRENT RAM USAGE.
            // This is critical for BufferManager to know how much RAM is actually reclaimable.
            return Interlocked.Read(ref _residentEstimatedBytes) + indexBytes;
        }
    }

    public string SpillToken => "InMemoryDataSource_" + (string.IsNullOrEmpty(Path) ? GetHashCode().ToString("X") : Path);

    public async Task<bool> SpillAsync()
    {
        await _lock.WaitAsync();
        try
        {
            if (_batches.Count == 0 && _index.Count == 0) return false;
            if (ExecutionContext == null) return false;

            // Move resident batches into bounded sequential extents. Pressure-driven spilling used
            // to create one file per logical batch, amplifying filesystem and Arrow setup costs.
            if (_batches.Count > 0)
                SpillTotalBytes += await SpillResidentBatchesToExtentsAsync("spill");

            _batches.Clear();
            _index.ClearData(preserveUniqueKeys: true);
            ResetMemoryReservation(_index.EstimatedUniqueKeyBytes);

            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    internal static string BinaryTooLong(ColumnDefinition column, int length, int limit) =>
        $"Column '{column.ColumnName}' is trying to insert {length} bytes into a {limit} byte column.";

    internal static int? GetMaxLen(string dataType)
    {
        if (string.IsNullOrEmpty(dataType)) return null;
        int idx = dataType.IndexOf('(');
        if (idx == -1) return null;
        int endIdx = dataType.IndexOf(')', idx);
        if (endIdx == -1) return null;
        string lenStr = dataType.Substring(idx + 1, endIdx - idx - 1).Trim();
        if (int.TryParse(lenStr, out int result)) return result;
        return null;
    }

    public Task ValidateRow(Row row) => ValidateRow(row, _batches);

    public Task ValidateRow(Row row, IEnumerable<DataTable> activeBatches)
    {
        if (Schema.Count == 0 && TableConstraints.Count == 0)
            return Task.CompletedTask;
        return ValidateRowCore(row, activeBatches);
    }

    private async Task ValidateRowCore(Row row, IEnumerable<DataTable> activeBatches)
    {
        // Lazy: this runs once per ingested row and almost always finds nothing — an eager list was
        // ~0.4 GB per 10M rows in the Gate F round-trip profile.
        List<string>? errors = null;

        foreach (var kv in Schema)
        {
            var col = kv.Value;
            var val = row[col.ColumnName];

            // 0. Type Coercion
            if (val != null && val != DBNull.Value)
            {
                try
                {
                    row[col.ColumnName] = val = TypeConverter.Cast(val, col.DataType);
                }
                catch (Exception ex)
                {
                    if (SkipsInvalidRows)
                    {
                        row[col.ColumnName] = val = null;
                    }
                    else
                    {
                        (errors ??= new List<string>()).Add($"Column '{col.ColumnName}' (value '{TypeConverter.MessageText(val)}') cannot be converted to target type {col.DataType}. Detail: {ex.Message}");
                    }
                }
            }

            // 0b. String Truncation Check
            if (val is string strVal)
            {
                var maxLen = GetMaxLen(col.DataType);
                if (maxLen.HasValue && strVal.Length > maxLen.Value && Characters.Count(strVal) > maxLen.Value)
                {
                    if (ExecutionContext?.TruncateString == true)
                    {
                        row[col.ColumnName] = val = Characters.First(strVal, maxLen.Value);
                    }
                    else
                    {
                        (errors ??= new List<string>()).Add($"Column '{col.ColumnName}' is trying to insert a string with length {Characters.Count(strVal)} into a {maxLen.Value} character column (Value: '{strVal}')");
                    }
                }
            }

            // COMPAT_BREAK: 0.24 — a binary column took any length (#458).
            if (val is byte[] bytes && GetMaxLen(col.DataType) is { } maxBytes && bytes.Length > maxBytes)
                (errors ??= new List<string>()).Add(BinaryTooLong(col, bytes.Length, maxBytes));

            // 0c. Integer Precision & Sign Constraint Check (e.g. INT(5,+), INT(5,-), INT(5))
            if (val != null && val != DBNull.Value)
            {
                var constraint = IntegerConstraint.For(col.DataType);
                if (constraint.HasValue)
                {
                    int declaredDigits = constraint.Value.Digits;
                    string signChar = constraint.Value.Sign;
                    if (decimal.TryParse(Convert.ToString(val, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var numVal))
                    {
                        if (signChar == "+" && numVal < 0)
                        {
                            if (SkipsInvalidRows)
                            {
                                throw new RowSkipException($"Column '{col.ColumnName}' (value '{TypeConverter.MessageText(val)}') violates positive-only constraint INT({declaredDigits},+).", $"Column '{col.ColumnName}' violates positive-only constraint INT({declaredDigits},+).");
                            }
                            else
                            {
                                (errors ??= new List<string>()).Add($"Column '{col.ColumnName}' (value '{TypeConverter.MessageText(val)}') violates positive-only constraint INT({declaredDigits},+).");
                            }
                        }
                        else if (signChar == "-" && numVal > 0)
                        {
                            if (SkipsInvalidRows)
                            {
                                throw new RowSkipException($"Column '{col.ColumnName}' (value '{TypeConverter.MessageText(val)}') violates negative-only constraint INT({declaredDigits},-).", $"Column '{col.ColumnName}' violates negative-only constraint INT({declaredDigits},-).");
                            }
                            else
                            {
                                (errors ??= new List<string>()).Add($"Column '{col.ColumnName}' (value '{TypeConverter.MessageText(val)}') violates negative-only constraint INT({declaredDigits},-).");
                            }
                        }
                        else
                        {
                            var absStr = Math.Abs(Math.Truncate(numVal)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                            if (absStr.Length > declaredDigits)
                            {
                                if (SkipsInvalidRows)
                                {
                                    throw new RowSkipException($"Column '{col.ColumnName}' value '{TypeConverter.MessageText(val)}' exceeds declared digit limit of {declaredDigits}.", $"Column '{col.ColumnName}' exceeds declared digit limit of {declaredDigits}.");
                                }
                                else
                                {
                                    long maxVal = declaredDigits <= 18 ? (long)Math.Pow(10, declaredDigits) - 1 : long.MaxValue;
                                    (errors ??= new List<string>()).Add($"Column '{col.ColumnName}' value '{TypeConverter.MessageText(val)}' exceeds declared digit limit of {declaredDigits} (max {declaredDigits} digits, range -{maxVal} to {maxVal}).");
                                }
                            }
                        }
                    }
                }
            }

            // 1. NOT NULL
            if (!col.IsNullable && (val == null || val == DBNull.Value))
            {
                if (SkipsInvalidRows)
                {
                    throw new RowSkipException($"Column '{col.ColumnName}' does not allow nulls.");
                }
                else
                {
                    (errors ??= new List<string>()).Add($"Column '{col.ColumnName}' does not allow nulls.");
                }
            }

            // 2. Column-level CHECK
            if (col.CheckConstraint != null && Validator != null)
            {
                if (!await Validator.ValidateCheckConstraint(col.CheckConstraint, row))
                {
                    if (SkipsInvalidRows)
                    {
                        throw new RowSkipException($"Check constraint violation on column {col.ColumnName}");
                    }
                    else
                    {
                        (errors ??= new List<string>()).Add($"Check constraint violation on column {col.ColumnName}");
                    }
                }
            }

            // 3. Column-level FK
            if (col.ForeignKey != null && Validator != null)
            {
                if (!await HasParentAsync(col.ForeignKey, [col.ColumnName], row, $"Foreign key violation on column {col.ColumnName} (value: {TypeConverter.MessageText(val)})"))
                {
                    if (SkipsInvalidRows)
                    {
                        throw new RowSkipException($"Foreign key violation on column {col.ColumnName} (value: {TypeConverter.MessageText(val)})", $"Foreign key violation on column {col.ColumnName}");
                    }
                    else
                    {
                        (errors ??= new List<string>()).Add($"Foreign key violation on column {col.ColumnName} (value: {TypeConverter.MessageText(val)})");
                    }
                }
            }

            // 4. Column-level Unique
            if (col.IsUnique || col.IsPrimaryKey)
            {
                if (_index.IsDuplicate(new List<string> { col.ColumnName }, row, activeBatches))
                {
                    if (SkipsInvalidRows)
                    {
                        throw new RowSkipException($"Unique constraint violation on column {col.ColumnName} (value: {TypeConverter.MessageText(val)})", $"Unique constraint violation on column {col.ColumnName}");
                    }
                    else
                    {
                        (errors ??= new List<string>()).Add($"Unique constraint violation on column {col.ColumnName} (value: {TypeConverter.MessageText(val)})");
                    }
                }
            }
        }

        // 5. Table-level Constraints
        foreach (var tc in TableConstraints)
        {
            if (tc is TableCheckConstraint c && Validator != null)
            {
                if (!await Validator.ValidateCheckConstraint(c.Expression, row))
                {
                    if (SkipsInvalidRows)
                    {
                        throw new RowSkipException($"Check constraint violation: {tc.ConstraintName ?? "unnamed"}");
                    }
                    else
                    {
                        (errors ??= new List<string>()).Add($"Check constraint violation: {tc.ConstraintName ?? "unnamed"}");
                    }
                }
            }
            else if (tc is TableForeignKeyConstraint fk && Validator != null)
            {
                var vals = string.Join(", ", fk.Columns.Select(col => row[col]?.ToString() ?? "NULL"));
                if (!await HasParentAsync(fk.Reference, fk.Columns, row, $"Foreign key violation: {tc.ConstraintName ?? "unnamed"} (values: {vals})"))
                {
                    if (SkipsInvalidRows)
                    {
                        throw new RowSkipException($"Foreign key violation: {tc.ConstraintName ?? "unnamed"} (values: {vals})", $"Foreign key violation: {tc.ConstraintName ?? "unnamed"}");
                    }
                    else
                    {
                        (errors ??= new List<string>()).Add($"Foreign key violation: {tc.ConstraintName ?? "unnamed"} (values: {vals})");
                    }
                }
            }
            else if (tc is TablePrimaryKeyConstraint pk)
            {
                bool hasNull = false;
                foreach (var colName in pk.Columns)
                {
                    var val = row[colName];
                    if (val == null || val == DBNull.Value)
                    {
                        hasNull = true;
                        if (SkipsInvalidRows)
                        {
                            throw new RowSkipException($"Primary key column {colName} cannot be null.");
                        }
                        else
                        {
                            (errors ??= new List<string>()).Add($"Primary key column {colName} cannot be null.");
                        }
                    }
                }
                if (!hasNull && _index.IsDuplicate(pk.Columns, row, activeBatches))
                {
                    if (SkipsInvalidRows)
                    {
                        throw new RowSkipException($"Primary key violation: {tc.ConstraintName ?? "unnamed"}");
                    }
                    else
                    {
                        (errors ??= new List<string>()).Add($"Primary key violation: {tc.ConstraintName ?? "unnamed"}");
                    }
                }
            }
            else if (tc is TableUniqueConstraint uk)
            {
                if (_index.IsDuplicate(uk.Columns, row, activeBatches))
                {
                    if (SkipsInvalidRows)
                    {
                        throw new RowSkipException($"Unique constraint violation: {tc.ConstraintName ?? "unnamed"}");
                    }
                    else
                    {
                        (errors ??= new List<string>()).Add($"Unique constraint violation: {tc.ConstraintName ?? "unnamed"}");
                    }
                }
            }
        }

        if (errors is { Count: > 0 })
        {
            throw new ExecutionException(string.Join(Environment.NewLine, errors));
        }
    }

    /// <summary>The highest number of the IDENTITY column. A copy that replaces the table shares it.</summary>
    private sealed class IdentityPosition { public long? Last; }

    private IdentityPosition _identity = new();

    public ColumnDefinition? IdentityColumn { get; private set; }

    /// <summary>The last number of the IDENTITY column. NULL starts again at the first number.</summary>
    public long? LastIdentity
    {
        get => _identity.Last;
        set => _identity.Last = value;
    }

    /// <summary>Takes the next number of the IDENTITY column (#357).</summary>
    public object? NextIdentity()
    {
        var column = IdentityColumn ?? throw new InvalidOperationException("The table has no IDENTITY column.");
        try
        {
            // Branches of PARALLEL add rows at the same time (#449).
            lock (_identity)
            {
                var next = _identity.Last is { } last ? checked(last + column.IdentityStep) : column.IdentitySeed;
                var value = TypeConverter.Cast(next, column.DataType);
                _identity.Last = next;
                return value;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new ExecutionException($"IDENTITY column '{column.ColumnName}' has no more numbers for its type {column.DataType}.", ex);
        }
    }

    /// <summary>The next number continues after a number that a statement gave.</summary>
    private void ObserveIdentity(Row row)
    {
        if (IdentityColumn is not { } column || row[column.ColumnName] is not { } value || value == DBNull.Value) return;
        var number = Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
        lock (_identity)
            if (_identity.Last is not { } last || (column.IdentityStep > 0 ? number > last : number < last)) _identity.Last = number;
    }

    public void SetSchema(IEnumerable<ColumnDefinition> columns, IEnumerable<TableConstraint>? tableConstraints = null)
    {
        IdentityColumn = null;
        Schema.Clear();
        _columnOrder.Clear();
        _carriedTypes.Clear();
        _carriedTypesKnown = false;
        _index.Clear();
        TableConstraints.Clear();

        foreach (var col in columns)
        {
            Schema[col.ColumnName] = col;
            _columnOrder.Add(col.ColumnName);
            if (col.IsIdentity)
            {
                col.IsNullable = false;
                IdentityColumn = col;
            }
            if (col.IsPrimaryKey)
            {
                col.IsNullable = false;
                CreateIndex(col.ColumnName, true);
            }
            else if (col.IsUnique)
            {
                CreateIndex(col.ColumnName, true);
            }
        }

        if (tableConstraints != null)
        {
            TableConstraints.AddRange(tableConstraints);
            foreach (var tc in TableConstraints)
            {
                if (tc is TablePrimaryKeyConstraint pk)
                {
                    foreach (var colName in pk.Columns)
                    {
                        if (Schema.TryGetValue(colName, out var col)) col.IsNullable = false;
                    }
                    CreateIndex(pk.Columns, true);
                }
                else if (tc is TableUniqueConstraint uk)
                {
                    CreateIndex(uk.Columns, true);
                }
            }
        }
    }

    /// <summary>The declared type of a column: the one in its definition, or the one that came with its rows.</summary>
    public DeclaredType? DeclaredTypeOf(string column) =>
        HasGuessedTypes ? null
            : Schema.TryGetValue(column, out var definition) && DeclaredType.Of(definition.DataType) is { } declared
            ? declared
            : _carriedTypes.GetValueOrDefault(column);

    /// <summary>The engine chose the types in the definition by looking at values, so they declare nothing.</summary>
    public bool HasGuessedTypes { get; init; }

    public TableSchema? DeclaredSchema => _columnOrder.Count == 0 ? null : NewBatch().Schema;

    private DataTable NewBatch()
    {
        var batch = new DataTable();
        batch.SetColumns(_columnOrder);
        for (var i = 0; i < _columnOrder.Count; i++) batch.Schema.SetType(i, DeclaredTypeOf(_columnOrder[i]));
        SourceAliases?.CopyAliasesTo(batch.Schema);
        return batch;
    }

    /// <summary>The types that came with the rows, by column, as a session saves them.</summary>
    public Dictionary<string, string> CarriedTypes => _carriedTypes.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Text);

    /// <summary>
    /// Restores <see cref="CarriedTypes"/> together with the rows. Null in a session of an older version: its rows have no
    /// known type, so rows that are added later can't give the column one.
    /// </summary>
    public void RestoreCarriedTypes(IReadOnlyDictionary<string, string>? types)
    {
        _carriedTypesKnown = true;
        foreach (var (column, name) in types ?? new Dictionary<string, string>())
            if (DeclaredType.Of(name) is { } type) _carriedTypes[column] = type;
    }

    private void CarryTypes(TableSchema source)
    {
        if (_carriedTypesKnown) return;
        _carriedTypesKnown = true;
        foreach (var column in _columnOrder)
            if (source.TypeOf(column) is { } type && Schema.TryGetValue(column, out var definition) && TypeCatalog.IsUntyped(definition.DataType))
                _carriedTypes[column] = type;
    }

    /// <summary>Drops the carried type of each column that gets a value the type does not have, such as by UPDATE.</summary>
    private void DropUntrueTypes(Row row, DataTable current)
    {
        if (_carriedTypes.Count == 0) return;
        List<string>? untrue = null;
        foreach (var (column, type) in _carriedTypes)
            if (row.HasColumn(column) && !type.Holds(row[column])) (untrue ??= []).Add(column);
        if (untrue == null) return;
        foreach (var column in untrue)
        {
            _carriedTypes.Remove(column);
            foreach (var schema in _batches.Append(current).Select(batch => batch.Schema))
                if (schema.GetIndex(column) is >= 0 and var index) schema.SetType(index, null);
        }
    }

    public void AddColumn(ColumnDefinition col)
    {
        if (Schema.ContainsKey(col.ColumnName))
            throw new ExecutionException($"Column {col.ColumnName} already exists.");
        Schema[col.ColumnName] = col;
        _columnOrder.Add(col.ColumnName);

        foreach (var batch in _batches)
        {
            batch.AddColumn(col.ColumnName);
            batch.Schema.SetType(batch.Schema.ColumnCount - 1, DeclaredType.Of(col.DataType));
            // Note: The rows themselves already handle missing keys as null, 
            // but we could explicitly add them here if we wanted to evaluate defaults for existing data.
        }
        RecalculateResidentMemoryReservation();
    }

    public void DropColumn(string columnName)
    {
        if (!Schema.ContainsKey(columnName))
            throw new ExecutionException($"Column {columnName} not found.");
        // COMPAT_BREAK: 0.24.0 — the column was dropped, and then no row could be added (#380).
        bool Has(List<string> columns) => columns.Contains(columnName, StringComparer.OrdinalIgnoreCase);
        if (TableConstraints.Any(rule => rule switch
        {
            TablePrimaryKeyConstraint key => key.Columns.Count > 1 && Has(key.Columns),
            TableUniqueConstraint key => key.Columns.Count > 1 && Has(key.Columns),
            TableForeignKeyConstraint key => key.Columns.Count > 1 && Has(key.Columns),
            TableCheckConstraint check => TableRules.Uses(check.Expression, columnName),
            _ => false
        }) || Schema.Values.Any(column => column.CheckConstraint is { } check
            && !column.ColumnName.Equals(columnName, StringComparison.OrdinalIgnoreCase) && TableRules.Uses(check, columnName)))
            throw new ExecutionException($"Column {columnName} can't be dropped: another rule of the table uses it.");
        // A key of this column only goes with it.
        TableConstraints.RemoveAll(rule => rule is TablePrimaryKeyConstraint key && Has(key.Columns)
            || rule is TableUniqueConstraint unique && Has(unique.Columns) || rule is TableForeignKeyConstraint foreign && Has(foreign.Columns));
        Schema.Remove(columnName);
        _carriedTypes.Remove(columnName);
        _columnOrder.RemoveAll(c => c.Equals(columnName, StringComparison.OrdinalIgnoreCase));
        if (IdentityColumn?.ColumnName.Equals(columnName, StringComparison.OrdinalIgnoreCase) == true) IdentityColumn = null;
        _index.Remove(columnName);

        foreach (var batch in _batches)
        {
            batch.RemoveColumn(columnName);
            // In a high-perf scenario, we don't necessarily need to clear the underlying array storage immediately.
            // It just becomes inaccessible via the schema.
        }
        RecalculateResidentMemoryReservation();
    }

    public void RenameColumn(string oldName, string newName)
    {
        if (!Schema.TryGetValue(oldName, out var colDef))
            throw new ExecutionException($"Column {oldName} not found.");
        if (Schema.ContainsKey(newName))
            throw new ExecutionException($"Column {newName} already exists.");

        // COMPAT_BREAK: 0.24.0 — the new name keeps NOT NULL and the other rules of the column (#380).
        var newColDef = colDef with { ColumnName = newName };
        if (ReferenceEquals(IdentityColumn, colDef)) IdentityColumn = newColDef;
        var order = _columnOrder.Select(name => Schema[name]).ToList();
        if (TableConstraints.Count > 0 || order.Exists(column => column.CheckConstraint != null))
        {
            var renamed = TableRules.Rename(order, TableConstraints, oldName, newName);
            for (int i = 0; i < order.Count; i++)
            {
                if (order[i].CheckConstraint == null) continue;
                var check = renamed.Columns[i].CheckConstraint;
                if (ReferenceEquals(order[i], colDef)) newColDef.CheckConstraint = check;
                else Schema[order[i].ColumnName] = order[i] with { CheckConstraint = check };
            }
            if (IdentityColumn != null && Schema.TryGetValue(IdentityColumn.ColumnName, out var numbered) && !ReferenceEquals(numbered, colDef))
                IdentityColumn = numbered;
            TableConstraints.Clear();
            TableConstraints.AddRange(renamed.TableConstraints);
        }
        Schema.Remove(oldName);
        Schema[newName] = newColDef;
        if (_carriedTypes.Remove(oldName, out var carried)) _carriedTypes[newName] = carried;

        for (int i = 0; i < _columnOrder.Count; i++)
        {
            if (_columnOrder[i].Equals(oldName, StringComparison.OrdinalIgnoreCase))
            {
                _columnOrder[i] = newName;
                break;
            }
        }

        var renamedIndexes = _index.RenameColumn(oldName, newName);

        foreach (var batch in _batches)
        {
            batch.RenameColumn(oldName, newName);
            // The new schema indices will map to the same slots in the row array.
        }

        // After the rows carry the new name: the definitions moved, their data is rebuilt here.
        foreach (var columns in renamedIndexes)
            _index.RebuildIndex(columns, _batches);
    }

    public async Task TruncateAsync()
    {
        await _lock.WaitAsync();
        try
        {
            _batches.Clear();
            _totalRowCount = 0;
            // Clear existing index data while preserving the index definitions
            _index.ClearData();
            ResetMemoryReservation();

            if (ExecutionContext != null)
            {
                DeleteChunks(_spillChunkNames);
            }
            _spillChunkNames.Clear();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Removes resident rows matching <paramref name="predicate"/> and returns how many were
    /// removed. Used by data-quality retention pruning on engine-managed targets. Returns
    /// <c>-1</c> when the table has spilled to disk — pruning a partially spilled table would
    /// silently prune only the resident part, so the caller is told it did not run.
    /// </summary>
    /// <remarks>
    /// This method intentionally calls <see cref="System.Threading.SemaphoreSlim.Wait()"/> (the
    /// synchronous overload) because <c>RemoveRows</c> is part of a synchronous public API and
    /// cannot be made <c>async</c> without cascading caller changes. Avoid calling this method
    /// from async hot paths to prevent thread-pool starvation. Use the async pipeline instead
    /// when pruning is initiated from an async context.
    /// </remarks>
    public int RemoveRows(Predicate<Row> predicate)
    {
        _lock.Wait();
        try
        {
            if (!_spillChunkNames.IsEmpty) return -1;

            int removed = 0;
            foreach (var batch in _batches)
            {
                removed += batch.Rows.RemoveAll(predicate);
            }
            if (removed == 0) return 0;

            _batches.RemoveAll(b => b.Rows.Count == 0);
            _totalRowCount -= removed;
            _index.ClearData(preserveUniqueKeys: false);
            foreach (var indexedColumns in _index.IndexedColumnSets)
                _index.RebuildIndex(indexedColumns, _batches);
            RecalculateResidentMemoryReservation();
            return removed;
        }
        finally
        {
            _lock.Release();
        }
    }

    public void CreateIndex(string columnName, bool isUnique = false)
    {
        CreateIndex(new[] { columnName }, isUnique);
    }

    public void CreateIndex(IEnumerable<string> columns, bool isUnique = false)
    {
        var cols = columns.ToList();
        var indexKey = _index.GetIndexKey(cols);
        _index.AddIndexDefinition(indexKey, cols, isUnique);
        _index.RebuildIndex(cols, _batches);
        RecalculateResidentMemoryReservation();
    }

    /// <summary>Adds an index to a table that can have rows, also on disk. A failure leaves the indexes as they were.</summary>
    public async Task CreateIndexAsync(List<string> columns, bool isUnique, CancellationToken cancellationToken)
    {
        if (_columnOrder.Count > 0 && columns.Find(column => !_columnOrder.Contains(column, StringComparer.OrdinalIgnoreCase)) is { } unknown)
            throw new ExecutionException($"Column {unknown} not found.");
        var indexKey = _index.GetIndexKey(columns);
        if (!isUnique || _index.IsUnique(indexKey))
        {
            if (!_index.HasIndex(indexKey)) CreateIndex(columns, isUnique);
            return;
        }

        var replacesIndex = _index.HasIndex(indexKey);
        _index.AddIndexDefinition(indexKey, columns, true);
        try
        {
            _index.RebuildIndex(columns, []);
            await foreach (var batch in ReadBatches(10000, cancellationToken)) _index.UpdateIndexWithBatch(columns, batch);
        }
        catch
        {
            _index.Remove(indexKey);
            if (replacesIndex) CreateIndex(columns);
            throw;
        }
        RecalculateResidentMemoryReservation();
    }

    /// <summary>Removes an index, unless a PRIMARY KEY or UNIQUE rule of the table needs it.</summary>
    public void DropIndex(List<string> columns)
    {
        var indexKey = _index.GetIndexKey(columns);
        if (UniqueKeyColumnSets().Exists(key => _index.GetIndexKey(key).Equals(indexKey, StringComparison.OrdinalIgnoreCase))) return;
        _index.Remove(indexKey);
        RecalculateResidentMemoryReservation();
    }

    public List<Row>? Lookup(string columnName, object? value)
    {
        return _index.Lookup(columnName, value);
    }

    public bool HasIndex(string columnName) => _index.HasIndex(columnName);

    public IDataSource WithTable(string tableName) => this;

    public async Task<long> CountRowsValidatedAsync(CancellationToken cancellationToken = default)
    {
        List<string> chunks;
        List<DataTable> memoryCopy;
        long expectedCount;
        await _lock.WaitAsync(cancellationToken);
        try
        {
            chunks = _spillChunkNames.ToList();
            memoryCopy = _batches.ToList();
            expectedCount = _totalRowCount;
        }
        finally { _lock.Release(); }

        long physicalCount = memoryCopy.Sum(batch => (long)batch.Rows.Count);
        if (chunks.Count > 0 && ExecutionContext?.SpillStore == null)
            throw new ExecutionException("Spill-to-disk operation failed: IExecutionContext.SpillStore is null but spilled data exists.");

        foreach (var spillName in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var reader = await ExecutionContext!.SpillStore.CreateReaderAsync(spillName);
            if (reader is IColumnarSpillReader columnarReader)
            {
                await foreach (var batch in columnarReader.AsColumnBatchesAsync().WithCancellation(cancellationToken))
                {
                    using (batch) physicalCount += batch.RowCount;
                }
            }
            else
            {
                await foreach (var _ in reader.AsEnumerableAsync().WithCancellation(cancellationToken))
                    physicalCount++;
            }
        }

        if (physicalCount != expectedCount)
            throw new ExecutionException(
                $"Temp-table physical row-count validation failed: expected {expectedCount:N0}, read {physicalCount:N0}.");

        return physicalCount;
    }

    public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
        ReadBatches(batchSize, ExecutionContext?.CancellationToken ?? CancellationToken.None);

    public async IAsyncEnumerable<DataTable> ReadBatches(
        int batchSize,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // 1. Yield from disk spill first (if any)
        List<string> chunks;
        List<DataTable> memoryCopy;
        await _lock.WaitAsync(cancellationToken);
        try
        {
            chunks = _spillChunkNames.ToList();
            memoryCopy = _batches.ToList();
        }
        finally { _lock.Release(); }

        long targetBytes = ExecutionContext?.EffectiveBatchTargetBytes ?? ETL_SQL.Core.Spill.SpillFanOut.DefaultTargetBatchBytes;

        if (ExecutionContext != null)
        {
            foreach (var spillName in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ExecutionContext.SpillStore == null)
                    throw new ExecutionException("Spill-to-disk operation failed: IExecutionContext.SpillStore is null but spilled data exists.");

                await using var reader = await ExecutionContext.SpillStore.CreateReaderAsync(spillName);
                var batch = NewBatch();
                long batchBytes = 0;

                await foreach (var row in reader.AsEnumerableAsync().WithCancellation(cancellationToken))
                {
                    await batch.AddRowAsync(row);
                    batchBytes += row.EstimateHeapBytes();
                    if (batch.Rows.Count >= batchSize || (targetBytes > 0 && batchBytes >= targetBytes))
                    {
                        yield return batch;
                        batch = NewBatch();
                        batchBytes = 0;
                    }
                }

                if (batch.Rows.Count > 0)
                {
                    yield return batch;
                }
            }
        }

        // 2. Yield from memory buffer
        foreach (var b in memoryCopy)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (b.Rows.Count > 1 && (b.Rows.Count > batchSize || (targetBytes > 0 && EstimateResidentMemoryBytes(b) > targetBytes)))
            {
                var sub = new DataTable { Schema = b.Schema };
                long subBytes = 0;
                foreach (var row in b.Rows)
                {
                    sub.Rows.Add(row);
                    subBytes += row.EstimateHeapBytes();
                    if (sub.Rows.Count >= batchSize || (targetBytes > 0 && subBytes >= targetBytes))
                    {
                        yield return sub;
                        sub = new DataTable { Schema = b.Schema };
                        subBytes = 0;
                    }
                }
                if (sub.Rows.Count > 0)
                    yield return sub;
            }
            else
            {
                yield return b;
            }
        }
    }

    public async Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false)
        => await WriteBatchesCore(batches, append, takeOwnership: false, ExecutionContext?.CancellationToken ?? CancellationToken.None);

    public async Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        => await WriteBatchesCore(batches, append, takeOwnership: false, cancellationToken);

    /// <summary>
    /// Writes engine-owned batches without cloning each row. The caller must not read or mutate a
    /// yielded batch after ownership transfers to this data source.
    /// </summary>
    public async Task WriteOwnedBatches(IAsyncEnumerable<DataTable> batches, bool append = false)
        => await WriteBatchesCore(batches, append, takeOwnership: true, ExecutionContext?.CancellationToken ?? CancellationToken.None);

    /// <summary>The column sets a row must not repeat: unique and primary key columns, then table keys.</summary>
    private List<List<string>> UniqueKeyColumnSets()
    {
        var uniqueKeys = new List<List<string>>();
        foreach (var kv in Schema)
        {
            if (kv.Value.IsUnique || kv.Value.IsPrimaryKey)
                uniqueKeys.Add(new List<string> { kv.Key });
        }
        foreach (var tc in TableConstraints)
        {
            if (tc is TablePrimaryKeyConstraint pk) uniqueKeys.Add(pk.Columns);
            else if (tc is TableUniqueConstraint uk) uniqueKeys.Add(uk.Columns);
        }
        return uniqueKeys;
    }

    private bool KeyConflicts(Row existingRow, Row newRow, List<string> keyCols)
    {
        foreach (var col in keyCols)
        {
            var existVal = existingRow[col];
            var newVal = newRow[col];
            if (existVal == null || existVal == DBNull.Value || newVal == null || newVal == DBNull.Value)
                return false;
            if (!IsSoftEqual(existVal, newVal))
                return false;
        }
        return true;
    }

    /// <summary>
    /// INSERT OR REPLACE on a table with rows spilled to disk. The resident replace step only sees
    /// rows in memory, while the unique index still holds the spilled keys, so a replaced key that
    /// had spilled failed as a unique constraint violation. The table is rewritten without the
    /// rows the incoming batches replace, the way UPDATE rewrites a table, and the incoming rows
    /// are then appended as usual.
    /// </summary>
    private async Task RemoveConflictsFromSpilledTableAsync(List<DataTable> incoming, CancellationToken cancellationToken)
    {
        var uniqueKeys = UniqueKeyColumnSets();
        if (uniqueKeys.Count == 0) return;
        var incomingRows = incoming.SelectMany(batch => batch.Rows).ToList();
        if (incomingRows.Count == 0) return;

        var kept = new List<DataTable>();
        var removed = false;
        await foreach (var batch in ReadBatches().WithCancellation(cancellationToken))
        {
            var keptBatch = new DataTable();
            keptBatch.SetColumnsOf(batch);
            foreach (var row in batch.Rows)
            {
                if (uniqueKeys.Any(keys => incomingRows.Any(newRow => KeyConflicts(row, newRow, keys))))
                    removed = true;
                else
                    keptBatch.Rows.Add(row.Clone());
            }
            if (keptBatch.Rows.Count > 0) kept.Add(keptBatch);
        }
        if (!removed) return;

        var replace = ReplaceOnConflict;
        ReplaceOnConflict = false;
        try
        {
            await WriteBatchesCore(kept.ToAsyncEnumerable(), append: false, takeOwnership: true, cancellationToken);
        }
        finally
        {
            ReplaceOnConflict = replace;
        }
    }

    private async Task WriteBatchesCore(
        IAsyncEnumerable<DataTable> batches,
        bool append,
        bool takeOwnership,
        CancellationToken cancellationToken)
    {
        if (append && ReplaceOnConflict && !_spillChunkNames.IsEmpty)
        {
            var incoming = new List<DataTable>();
            await foreach (var batch in batches.WithCancellation(cancellationToken)) incoming.Add(batch);
            await RemoveConflictsFromSpilledTableAsync(incoming, cancellationToken);
            batches = incoming.ToAsyncEnumerable();
        }
        if (!append) await TruncateAsync();
        ISpillWriter? extentWriter = null;
        string? extentName = null;
        long extentEstimatedBytes = 0;
        // Established by the first batch and reused by every later one, across extents: per-batch
        // inference would give a column that is entirely NULL in some batch a different physical
        // type, which the columnar writer rejects and a reader would see as a schema change.
        Dictionary<string, ColumnDefinition>? spillColumnSchema = null;
        Task? pendingSpillWrite = null;
        var currentExtentIndexedBatches = new List<DataTable>();
        // What this call added, so that a call that fails adds nothing (#430).
        var residentBatches = new List<DataTable>();
        var completedExtents = new List<string>();
        var replacedRows = new List<Row>();
        DataTable? unfinishedBatch = null;
        long addedRows = 0;
        _openReferences = null;

        try
        {
            await foreach (var b in batches.WithCancellation(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_columnOrder.Count == 0)
                {
                    _columnOrder.AddRange(b.ColumnNames);
                    foreach (var col in _columnOrder)
                    {
                        if (!Schema.ContainsKey(col))
                            Schema[col] = new ColumnDefinition(col, "UNKNOWN", false);
                    }
                }
                CarryTypes(b.Schema);

                IMemoryGrantLease? batchLease = null;
                await _lock.WaitAsync();
                try
                {
                    if (ReplaceOnConflict)
                    {
                        var uniqueKeys = UniqueKeyColumnSets();

                        var rowsToDelete = new List<Row>();
                        foreach (var newRow in b.Rows)
                        {
                            foreach (var keyCols in uniqueKeys)
                            {
                                foreach (var batch in _batches)
                                {
                                    foreach (var existingRow in batch.Rows)
                                    {
                                        if (KeyConflicts(existingRow, newRow, keyCols) && !rowsToDelete.Contains(existingRow))
                                        {
                                            rowsToDelete.Add(existingRow);
                                        }
                                    }
                                }
                            }
                        }

                        if (rowsToDelete.Count > 0)
                        {
                            foreach (var batch in _batches)
                            {
                                foreach (var r in rowsToDelete)
                                {
                                    if (batch.Rows.Remove(r))
                                    {
                                        replacedRows.Add(r);
                                        _totalRowCount--;
                                    }
                                }
                            }
                            if (_index.Count > 0)
                            {
                                foreach (var col in _index.Keys.ToList())
                                {
                                    if (_index.TryGetColumns(col, out var cols))
                                    {
                                        _index.RebuildIndex(cols!, _batches);
                                    }
                                }
                            }
                        }
                    }

                    var processedBatch = NewBatch();
                    unfinishedBatch = processedBatch;

                    // Loop-invariant and lazy: hoisted so the wrapper array + Concat iterator are not
                    // allocated per row (~880 MB per 10M rows in the Gate F round-trip profile). The
                    // deferred sequence still observes rows added to processedBatch when a constraint
                    // check actually enumerates it.
                    var activeBatches = _batches.Concat(new[] { processedBatch });
                    var skippedRows = 0;
                    string? firstSkipReason = null;
                    foreach (var row in b.Rows)
                    {
                        try
                        {
                            var rowClone = takeOwnership ? row : row.Clone();
                            await ValidateRow(rowClone, activeBatches);
                            DropUntrueTypes(rowClone, processedBatch);
                            if (_index.AddUniqueKeys(rowClone) is { } columns)
                            {
                                var reason = $"Unique index violation on columns ({string.Join(",", columns)})";
                                if (SkipsInvalidRows) throw new RowSkipException(reason);
                                throw new ExecutionException($"{reason} for value {_index.GetRowKey(columns, rowClone)}");
                            }
                            await processedBatch.AddRowAsync(rowClone);
                            ObserveIdentity(rowClone);
                        }
                        catch (RowSkipException ex)
                        {
                            // SKIP_ERROR drops a row that violates a table constraint. Count it so the
                            // load reports the rows it lost instead of shrinking silently. The logged
                            // reason names the rule and column, never the row's values.
                            skippedRows++;
                            firstSkipReason ??= ex.Reason;
                        }
                    }
                    if (skippedRows > 0)
                        ExecutionContext?.LoggingContext.Logger.Warning(
                            "SKIP_ERROR dropped {Count} row(s) that violate table constraints. First: {Reason}",
                            skippedRows, firstSkipReason);

                    if (processedBatch.Rows.Count == 0) continue;

                    long threshold = ExecutionContext?.TempTableSpillThresholdRows ?? LanguageMetadata.DefaultTempTableSpillThresholdRows;
                    long processedBatchBytes = EstimateResidentMemoryBytes(processedBatch) +
                        EstimateIndexGrowthBytes(processedBatch.Rows.Count);
                    bool rowThresholdExceeded = _totalRowCount + processedBatch.Rows.Count > threshold;

                    // Account the producer slot independently from the resident table and the pending
                    // writer slot. If the writer currently owns the available headroom, wait for it and
                    // retry before admitting another batch. This is the pipeline's memory backpressure.
                    var pipelineArbiter = ExecutionContext?.MemoryArbiter ?? MemoryGrantArbiter.Shared;
                    batchLease = ExecutionContext == null ? null : pipelineArbiter.AcquireLease();
                    bool batchReserved = batchLease?.RegisterAndCheckSpill(processedBatchBytes) != true;
                    if (!batchReserved && pendingSpillWrite != null)
                    {
                        await AwaitPendingSpillAsync();
                        batchReserved = batchLease?.RegisterAndCheckSpill(processedBatchBytes) != true;
                    }

                    bool bytePressure = !batchReserved;
                    if (!rowThresholdExceeded && !bytePressure)
                    {
                        // Transfer accounting from the transient producer slot to retained table memory.
                        batchLease?.Dispose();
                        batchLease = null;
                        bytePressure = _memoryLease?.RegisterAndCheckSpill(
                            _residentEstimatedBytes + processedBatchBytes) == true;
                        if (bytePressure)
                        {
                            // Best effort reservation for the immediate writer slot. If the resident
                            // table already consumes the grant this may still be rejected; the batch is
                            // then synchronously handed to spill rather than retained.
                            batchLease = ExecutionContext == null ? null : pipelineArbiter.AcquireLease();
                            batchReserved = batchLease?.RegisterAndCheckSpill(processedBatchBytes) != true;
                            if (!batchReserved)
                            {
                                batchLease?.Dispose();
                                batchLease = null;
                            }
                        }
                    }

                    if (bytePressure || rowThresholdExceeded)
                    {
                        var executionContext = ExecutionContext;
                        if (executionContext != null)
                        {
                            // Keep at most one batch in the writer while the producer validates the
                            // next batch. Awaiting here bounds the pipeline to two logical batches:
                            // one being encoded/written and one being produced.
                            await AwaitPendingSpillAsync();

                            UpdateIndexesWithBatch(processedBatch);
                            if (_index.Count > 0)
                                currentExtentIndexedBatches.Add(processedBatch);
                            unfinishedBatch = null;
                            var estimatedBytes = EstimateSpillPayloadBytes(processedBatch);
                            pendingSpillWrite = WriteSpillBatchAsync(processedBatch, estimatedBytes, batchLease);
                            batchLease = null; // ownership transfers to the pending writer task
                            if (executionContext.EffectivePipelineDepth <= 0)
                                await AwaitPendingSpillAsync();
                            _totalRowCount += processedBatch.Rows.Count;
                            addedRows += processedBatch.Rows.Count;

                            // A row-threshold spill may occur after the arbiter accepted the
                            // prospective resident size. Rebase to the bytes that actually remain
                            // resident so the process-wide reservation does not retain phantom RAM.
                            RecalculateResidentMemoryReservation();

                            if (executionContext.Telemetry.IsProfiling)
                                executionContext.LoggingContext.Logger.Debug(
                                    "Temp table spill triggered by {Reason} (row threshold {Threshold}). Appended batch to extent: {ExtentName}",
                                    bytePressure ? "memory grant" : "row threshold", threshold, extentName);

                            continue;
                        }
                    }

                    batchLease?.Dispose();

                    _batches.Add(processedBatch);
                    residentBatches.Add(processedBatch);
                    unfinishedBatch = null;
                    _residentEstimatedBytes += processedBatchBytes;
                    _totalRowCount += processedBatch.Rows.Count;
                    addedRows += processedBatch.Rows.Count;

                    UpdateIndexesWithBatch(processedBatch);
                }
                finally
                {
                    batchLease?.Dispose();
                    _lock.Release();
                }
            }

            await AwaitPendingSpillAsync();

            if (extentWriter != null)
            {
                await CompleteExtentAsync();
            }

            if (_openReferences?.Find(open => HasKey(open.Columns, open.Values) != true) is { Message: not null } missing)
                throw new ExecutionException(missing.Message);
        }
        catch
        {
            // Observe an in-flight spill write before disposing the extent writer: the pending
            // task writes through extentWriter, so disposing/deleting underneath it races the
            // live write (and leaves its spill accounting nondeterministic). Its own failure is
            // secondary to the original exception.
            if (pendingSpillWrite != null)
            {
                try { await AwaitPendingSpillAsync(); }
                catch (Exception second)
                {
                    // The first error is the one to report.
                    ExecutionContext?.LoggingContext.Logger.Debug("A spill write also failed: {Error}", second.GetType().Name);
                }
            }
            if (extentWriter != null)
            {
                try
                {
                    await extentWriter.DisposeAsync();
                }
                catch (Exception second)
                {
                    ExecutionContext?.LoggingContext.Logger.Debug("The spill writer could not be closed: {Error}", second.GetType().Name);
                }
                if (ExecutionContext != null && extentName != null)
                    ExecutionContext.SpillStore.DeleteChunk(extentName);
            }
            await RemoveAddedRowsAsync();
            throw;
        }

        async Task RemoveAddedRowsAsync()
        {
            await _lock.WaitAsync();
            try
            {
                var mine = residentBatches.ToHashSet(ReferenceEqualityComparer.Instance);
                var residentRows = _batches.Where(mine.Contains).Sum(batch => (long)batch.Rows.Count);
                _totalRowCount -= addedRows - residentBatches.Sum(batch => (long)batch.Rows.Count) + residentRows;
                // Memory pressure can move the rows of a table to disk between two batches, together with older rows.
                if (_batches.RemoveAll(mine.Contains) < residentBatches.Count)
                    ExecutionContext?.LoggingContext.Logger.Warning(
                        "The statement failed after a part of its rows was moved to disk. Those rows are still in the table.");
                foreach (var batch in currentExtentIndexedBatches.Concat(residentBatches)) _index.RemoveUniqueKeysForBatch(batch);
                if (unfinishedBatch != null) _index.RemoveUniqueKeysForBatch(unfinishedBatch);

                if (completedExtents.Count > 0)
                {
                    var kept = _spillChunkNames.Except(completedExtents).ToList();
                    _spillChunkNames.Clear();
                    foreach (var name in kept) _spillChunkNames.Enqueue(name);
                    DeleteChunks(completedExtents);
                }
                if (replacedRows.Count > 0)
                {
                    var replaced = new DataTable();
                    replaced.SetColumns(_columnOrder);
                    replaced.Rows.AddRange(replacedRows);
                    _batches.Add(replaced);
                    _totalRowCount += replaced.Rows.Count;
                    foreach (var row in replaced.Rows) _index.AddUniqueKeys(row);
                }
                foreach (var columns in _index.IndexedColumnSets)
                    if (!_index.IsUnique(_index.GetIndexKey(columns))) _index.RebuildIndex(columns, _batches);
                RecalculateResidentMemoryReservation();
            }
            finally { _lock.Release(); }
            if (completedExtents.Count > 0) await ReadUniqueKeysAgainAsync(CancellationToken.None);
        }

        async Task CompleteExtentAsync()
        {
            var writer = extentWriter!;
            var name = extentName!;
            await writer.DisposeAsync();
            SpillTotalBytes += writer.BytesWritten;
            _spillChunkNames.Enqueue(name);
            completedExtents.Add(name);
            extentWriter = null;
            extentName = null;
            extentEstimatedBytes = 0;
            currentExtentIndexedBatches.Clear();
        }

        async Task AwaitPendingSpillAsync()
        {
            if (pendingSpillWrite == null) return;
            var pending = pendingSpillWrite;
            pendingSpillWrite = null;
            await pending;
        }

        async Task WriteSpillBatchAsync(
            DataTable batch,
            long estimatedBytes,
            IMemoryGrantLease? pipelineLease)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (extentWriter == null)
                {
                    extentName = $"{Guid.NewGuid():N}.tmp";
                    extentWriter = await ExecutionContext!.SpillStore.CreateWriterAsync(extentName);
                    extentEstimatedBytes = 0;
                }

                if (extentWriter is IColumnarSpillWriter columnarWriter)
                {
                    using var columnBatch = ColumnBatchAdapter.FromDataTable(batch, noEvidenceFallback: spillColumnSchema);
                    spillColumnSchema ??= ColumnBatchAdapter.LogicalSchemaOf(columnBatch);
                    await columnarWriter.WriteBatchAsync(columnBatch);
                }
                else
                {
                    await extentWriter.WriteRowsAsync(batch.Rows);
                }
                extentEstimatedBytes += estimatedBytes;
                cancellationToken.ThrowIfCancellationRequested();

                if (extentEstimatedBytes >= Math.Max(1, SpillExtentTargetBytes))
                    await CompleteExtentAsync();
            }
            finally
            {
                pipelineLease?.Dispose();
            }
        }
    }

    private static long EstimateSpillPayloadBytes(DataTable batch)
    {
        // Arrow currently normalizes most fixed-width values to eight bytes and maintains null
        // metadata. Use a conservative per-cell allowance; include variable-width payload so a
        // string-heavy extent does not grow without bound. Exact physical bytes depend on optional
        // encryption/compression and are reported separately by the spill writer.
        long bytes = 0;
        foreach (var row in batch.Rows)
            bytes += row.EstimateHeapBytes();
        return bytes;
    }

    private long EstimateResidentMemoryBytes(DataTable batch)
    {
        // Row object + slot array + boxed/reference slots. Variable-width payload is added below.
        // The estimate is intentionally conservative because it is a governor input, not a storage
        // size report. Indexed tables include additional key/reference overhead per resident row.
        long bytes = 0;
        foreach (var row in batch.Rows)
            bytes += row.EstimateHeapBytes();
        return bytes;
    }

    private long EstimateIndexGrowthBytes(int rowCount)
        => (long)rowCount * (_index.UniqueIndexCount * 64L + _index.NonUniqueIndexCount * 16L);

    /// <summary>Adds the rows to the indexes that are not unique. <see cref="InMemoryTableIndex.AddUniqueKeys"/> added the unique keys.</summary>
    private void UpdateIndexesWithBatch(DataTable batch)
    {
        foreach (var indexKey in _index.Keys.ToList())
            if (!_index.IsUnique(indexKey) && _index.TryGetColumns(indexKey, out var columns))
                _index.UpdateIndexWithBatch(columns!, batch);
    }

    private void ResetMemoryReservation(long retainedBytes = 0)
    {
        _memoryLease?.Dispose();
        _memoryLease = _executionContext == null
            ? null
            : (_executionContext.MemoryArbiter ?? MemoryGrantArbiter.Shared).AcquireLease();
        Interlocked.Exchange(ref _residentEstimatedBytes, retainedBytes);
        if (retainedBytes > 0 && _memoryLease?.RegisterAndCheckSpill(retainedBytes) == true)
            throw new ExecutionException(
                $"Unique-key storage requires {retainedBytes:N0} bytes, exceeding the process memory grant.");
    }

    private void RebaseMemoryReservation()
    {
        _memoryLease?.Dispose();
        _memoryLease = _executionContext == null
            ? null
            : (_executionContext.MemoryArbiter ?? MemoryGrantArbiter.Shared).AcquireLease();
        if (_residentEstimatedBytes > 0)
        {
            if (_memoryLease?.RegisterAndCheckSpill(_residentEstimatedBytes) == true)
                throw new ExecutionException(
                    $"In-memory table requires {_residentEstimatedBytes:N0} bytes, exceeding the process memory grant.");
        }
    }

    private void RecalculateResidentMemoryReservation()
    {
        var residentRows = _batches.Sum(batch => (long)batch.Rows.Count);
        var bytes = _batches.Sum(EstimateResidentMemoryBytes) +
            _index.EstimatedUniqueKeyBytes +
            residentRows * _index.NonUniqueIndexCount * 16L;
        Interlocked.Exchange(ref _residentEstimatedBytes, bytes);
        RebaseMemoryReservation();
    }

    private async Task<long> SpillResidentBatchesToExtentsAsync(string extension)
    {
        if (ExecutionContext == null) throw new InvalidOperationException("A spill context is required.");
        var completedNames = new List<string>();
        ISpillWriter? writer = null;
        string? currentName = null;
        long extentBytes = 0;
        long totalBytes = 0;
        // See the note on the streaming spill path: the schema is established once for the whole
        // relation, not re-inferred per batch.
        Dictionary<string, ColumnDefinition>? columnSchema = null;

        try
        {
            foreach (var batch in _batches)
            {
                if (writer == null)
                {
                    currentName = $"{Guid.NewGuid():N}.{extension}";
                    writer = await ExecutionContext.SpillStore.CreateWriterAsync(currentName);
                    extentBytes = 0;
                }

                if (writer is IColumnarSpillWriter columnarWriter)
                {
                    using var columnBatch = ColumnBatchAdapter.FromDataTable(batch, noEvidenceFallback: columnSchema);
                    columnSchema ??= ColumnBatchAdapter.LogicalSchemaOf(columnBatch);
                    await columnarWriter.WriteBatchAsync(columnBatch);
                }
                else
                {
                    await writer.WriteRowsAsync(batch.Rows);
                }
                extentBytes += EstimateSpillPayloadBytes(batch);
                if (extentBytes >= Math.Max(1, SpillExtentTargetBytes))
                    await CompleteCurrentAsync();
            }

            if (writer != null) await CompleteCurrentAsync();
            foreach (var name in completedNames) _spillChunkNames.Enqueue(name);
            return totalBytes;
        }
        catch
        {
            if (writer != null) await writer.DisposeAsync();
            if (currentName != null) ExecutionContext.SpillStore.DeleteChunk(currentName);
            foreach (var name in completedNames) ExecutionContext.SpillStore.DeleteChunk(name);
            throw;
        }

        async Task CompleteCurrentAsync()
        {
            var completedWriter = writer!;
            var completedName = currentName!;
            await completedWriter.DisposeAsync();
            totalBytes += completedWriter.BytesWritten;
            completedNames.Add(completedName);
            writer = null;
            currentName = null;
            extentBytes = 0;
        }
    }

    public async Task<bool> ExistsAsync(List<string> columns, List<object?> values)
    {
        await _lock.WaitAsync();
        try
        {
            if (HasKey(columns, values) is { } known) return known;
            if (_batches.Exists(batch => batch.Rows.Exists(row => HasValues(row, columns, values)))) return true;
            if (_spillChunkNames.IsEmpty) return false;
        }
        finally { _lock.Release(); }

        await foreach (var batch in ReadBatches())
            if (batch.Rows.Exists(row => HasValues(row, columns, values))) return true;
        return false;
    }

    internal static bool HasValues(Row row, List<string> columns, List<object?> values)
    {
        for (int i = 0; i < columns.Count; i++)
            if (row[columns[i]] is null or DBNull || !IsSoftEqual(row[columns[i]], values[i])) return false;
        return true;
    }

    /// <summary>Looks in the unique index of the columns. Returns null when they have none.</summary>
    private bool? HasKey(List<string> columns, List<object?> values)
    {
        var indexKey = _index.GetIndexKey(columns);
        if (!_index.IsUnique(indexKey)) return null;

        // The index has the values in the types of its columns, in the order of their names.
        var parts = new object?[columns.Count];
        var order = columns.Select((name, at) => (name, at)).OrderBy(c => c.name, StringComparer.OrdinalIgnoreCase).ToList();
        for (int i = 0; i < parts.Length; i++)
        {
            var value = values[order[i].at];
            if (value is null or DBNull) return false;
            try
            {
                parts[i] = Schema.TryGetValue(order[i].name, out var column) ? TypeConverter.Cast(value, column.DataType) : value;
            }
            catch (ExecutionException)
            {
                return false; // A value that the type of the key can't hold is not in the table.
            }
            if (parts[i] == null) return false;
            parts[i] = ValueComparison.ComparableKey(parts[i]);
        }
        return _index.ContainsKey(indexKey, parts.Length == 1 ? parts[0]! : new CompositeKey(parts));
    }

    /// <summary>Whether this is the same table as <paramref name="other"/>, or the copy that a statement builds to replace it.</summary>
    public bool IsSameTable(InMemoryDataSource other) => ReferenceEquals(_identity, other._identity);

    // Rows that refer to a row of this table that is not there yet. A later row of the statement can bring it.
    private List<(List<string> Columns, List<object?> Values, string Message)>? _openReferences;

    private async Task<bool> HasParentAsync(ForeignKeyReference reference, List<string> columns, Row row, string message)
    {
        if (!Validator!.IsForeignKeyTo(reference, this)) return await Validator.ValidateForeignKey(reference, columns, row);

        // The lock of this table is taken here, so the validator can't ask the table.
        var values = columns.Select(column => row[column]).ToList();
        if (values.Exists(value => value is null or DBNull)) return true;
        var found = HasKey(reference.Columns, values)
            ?? throw new ExecutionException(
                $"A foreign key to its own table needs a PRIMARY KEY or UNIQUE rule on ({string.Join(", ", reference.Columns)}).");
        if (found || HasValues(row, reference.Columns, values)) return true;
        if (SkipsInvalidRows) return false;
        (_openReferences ??= []).Add((reference.Columns, values, message));
        return true;
    }

    private static bool IsSoftEqual(object? a, object? b)
    {
        if (a == null || a == DBNull.Value) return b == null || b == DBNull.Value;
        if (b == null || b == DBNull.Value) return false;
        return a.Equals(b) || ValueComparison.TextEquals(a.ToString(), b.ToString(), caseSensitive: true);
    }

    public async Task<List<Row>> DeleteRows(Func<Row, Task<bool>> predicate)
    {
        await _lock.WaitAsync();
        try
        {
            var deleted = new List<Row>();
            foreach (var batch in _batches)
            {
                for (int i = batch.Rows.Count - 1; i >= 0; i--)
                {
                    var row = batch.Rows[i];
                    if (await predicate(row))
                    {
                        batch.Rows.RemoveAt(i);
                        deleted.Add(row);
                        _totalRowCount--;
                    }
                }
            }
            if (deleted.Count > 0 && _index.Count > 0)
            {
                // Simplest to rebuild indexes for now if rows were deleted
                foreach (var col in _index.Keys.ToList())
                {
                    if (_index.TryGetColumns(col, out var cols))
                    {
                        _index.RebuildIndex(cols!, _batches);
                    }
                }
            }
            if (deleted.Count > 0) RecalculateResidentMemoryReservation();
            return deleted;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<List<(Row Before, Row After)>> UpdateRows(Func<Row, Task<bool>> predicate, Func<Row, Task> updateAction)
    {
        await _lock.WaitAsync();
        try
        {
            var updated = new List<(Row Before, Row After)>();
            foreach (var batch in _batches)
            {
                for (int i = 0; i < batch.Rows.Count; i++)
                {
                    var row = batch.Rows[i];
                    if (await predicate(row))
                    {
                        var before = row.Clone();
                        var after = row.Clone();

                        // Perform update on the clone to ensure atomicity
                        await updateAction(after);

                        // Swap the row in the batch
                        batch.Rows[i] = after;
                        updated.Add((before, after));
                    }
                }
            }
            if (updated.Count > 0 && _index.Count > 0)
            {
                foreach (var col in _index.Keys.ToList())
                {
                    if (_index.TryGetColumns(col, out var cols))
                    {
                        _index.RebuildIndex(cols!, _batches);
                    }
                }
            }
            if (updated.Count > 0) RecalculateResidentMemoryReservation();
            return updated;
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult(_columnOrder.Count > 0 ? (IEnumerable<string>)_columnOrder : (_batches.Any() ? _batches.First().ColumnNames : Enumerable.Empty<string>()));

    /// <summary>What a transaction saves of a table: a copy of the rows in memory, and the names of the chunks on disk.</summary>
    private sealed record SavedRows(List<DataTable> Batches, List<string> Chunks, long RowCount);

    // The chunks that an open transaction needs for ROLLBACK. Chunks never change, so keeping them is enough (#424).
    private HashSet<string>? _heldChunks;

    private void DeleteChunks(IEnumerable<string> chunks)
    {
        foreach (var chunk in chunks)
            if (_heldChunks?.Contains(chunk) != true) ExecutionContext?.SpillStore.DeleteChunk(chunk);
    }

    /// <summary>
    /// Saves the rows for ROLLBACK. The chunks on disk stay until <see cref="ReleaseSnapshot"/>, also when the table is
    /// emptied or dropped.
    /// </summary>
    public object? Snapshot()
    {
        var saved = new SavedRows(_batches.Select(b => b.Clone()).ToList(), _spillChunkNames.ToList(), _totalRowCount);
        _heldChunks = saved.Chunks.ToHashSet(StringComparer.Ordinal);
        return saved;
    }

    /// <summary>Ends the transaction for this table: deletes the saved chunks that it does not use any more.</summary>
    public void ReleaseSnapshot()
    {
        var unused = _heldChunks?.Except(_spillChunkNames).ToList();
        _heldChunks = null;
        if (unused != null) DeleteChunks(unused);
    }

    /// <summary>
    /// Puts back the rows that <paramref name="source"/> saved. It is another table when this one was dropped and created
    /// again in the transaction; the chunks then belong to this table.
    /// </summary>
    public async Task RestoreAsync(InMemoryDataSource source, object? snapshot, CancellationToken cancellationToken)
    {
        Restore(snapshot);
        source._heldChunks = null;
        // The unique keys of the rows on disk are not in the saved copy, so they are read again.
        if (!_spillChunkNames.IsEmpty) await ReadUniqueKeysAgainAsync(cancellationToken);
    }

    private async Task ReadUniqueKeysAgainAsync(CancellationToken cancellationToken)
    {
        if (_index.UniqueIndexCount == 0) return;
        var unique = _index.IndexedColumnSets.Where(columns => _index.IsUnique(_index.GetIndexKey(columns))).ToList();
        foreach (var columns in unique) _index.RebuildIndex(columns, []);
        await foreach (var batch in ReadBatches(10000, cancellationToken))
            foreach (var columns in unique) _index.UpdateIndexWithBatch(columns, batch);
        RecalculateResidentMemoryReservation();
    }

    public void Restore(object? snapshot)
    {
        if (snapshot is SavedRows saved)
        {
            DeleteChunks(_spillChunkNames.Except(saved.Chunks).ToList());
            _spillChunkNames.Clear();
            foreach (var chunk in saved.Chunks) _spillChunkNames.Enqueue(chunk);
            _batches.Clear();
            _batches.AddRange(saved.Batches);
            _totalRowCount = saved.RowCount;
            ResetMemoryReservation();
            _residentEstimatedBytes = _batches.Sum(EstimateResidentMemoryBytes);
            RebaseMemoryReservation();
            if (_index.Count > 0)
            {
                foreach (var col in _index.Keys.ToList())
                {
                    if (_index.TryGetColumns(col, out var cols))
                    {
                        _index.RebuildIndex(cols!, _batches);
                    }
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        SpillList(_executionContext)?.UnregisterSpillable(this);
        _batches.Clear();
        _index.Clear();
        ResetMemoryReservation();
        _memoryLease?.Dispose();
        _memoryLease = null;

        if (ExecutionContext != null && !ExecutionContext.IsPersistentSession) DeleteChunks(_spillChunkNames);
        _spillChunkNames.Clear();
    }

    /// <summary>
    /// Takes over the saved rows. They are read only if their number was not saved, or for the unique keys, so that a later
    /// duplicate is found.
    /// </summary>
    public async Task RehydrateAsync(IEnumerable<string> chunks, long? rowCount, int batchSize, CancellationToken cancellationToken)
    {
        _spillChunkNames.Clear();
        foreach (var chunk in chunks)
            _spillChunkNames.Enqueue(chunk);
        _totalRowCount = rowCount ?? 0;
        if (rowCount != null && _index.UniqueIndexCount == 0) return;

        long rows = 0;
        await foreach (var batch in ReadBatches(batchSize).WithCancellation(cancellationToken))
        {
            rows += batch.Rows.Count;
            foreach (var columns in _index.IndexedColumnSets) _index.UpdateIndexWithBatch(columns, batch);
        }
        _index.ClearData(preserveUniqueKeys: true);
        _totalRowCount = rows;
        ResetMemoryReservation(_index.EstimatedUniqueKeyBytes);
    }

    public IEnumerable<string> GetSpillChunks() => _spillChunkNames.ToArray();

    public async Task FlushToSpillAsync()
    {
        await _lock.WaitAsync();
        try
        {
            if (_batches.Count == 0) return;
            if (ExecutionContext?.SpillStore == null)
                throw new ExecutionException("The rows of a table can't be saved: there is no place on disk for them.");

            SpillTotalBytes += await SpillResidentBatchesToExtentsAsync("tmp");
            _batches.Clear();
            _index.ClearData(preserveUniqueKeys: true);
            ResetMemoryReservation(_index.EstimatedUniqueKeyBytes);
        }
        finally { _lock.Release(); }
    }
}

public class StreamingSubqueryDataSource : IDataSource, IEngineLocalDataSource
{
    private IAsyncEnumerator<DataTable>? _enumerator;
    private List<string>? _columns;
    private DataTable? _firstBatch;
    public string Path => "";
    public Dictionary<string, string>? Options => null;

    public StreamingSubqueryDataSource(IAsyncEnumerable<DataTable> batches)
    {
        _enumerator = batches.GetAsyncEnumerator();
    }

    public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000)
    {
        if (_firstBatch != null)
        {
            yield return _firstBatch;
            _firstBatch = null;
        }
        while (_enumerator != null && await _enumerator.MoveNextAsync())
        {
            if (_columns == null) _columns = _enumerator.Current.ColumnNames.ToList();
            yield return _enumerator.Current;
        }
        if (_enumerator != null)
        {
            await _enumerator.DisposeAsync();
            _enumerator = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_enumerator != null)
        {
            await _enumerator.DisposeAsync();
            _enumerator = null;
        }
    }

    public IDataSource WithTable(string tableName) => this;
    public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => throw new NotSupportedException();
    public string ConnectorType => "STREAMING";

    public async Task<IEnumerable<string>> GetColumnsAsync()
    {
        if (_columns != null) return _columns;
        if (_firstBatch == null && _enumerator != null)
        {
            if (await _enumerator.MoveNextAsync())
            {
                _firstBatch = _enumerator.Current;
                _columns = _firstBatch.ColumnNames.ToList();
            }
        }
        return _columns ?? Enumerable.Empty<string>();
    }

    public object? Snapshot() => null;
    public void Restore(object? snapshot) { }
}
