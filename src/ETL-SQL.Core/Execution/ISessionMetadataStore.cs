using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Core.Execution;

/// <summary>
/// Defines operations for persisting session state metadata to high-performance storage.
/// Supports variables, lineage, and temp table rehydration.
/// </summary>
public interface ISessionMetadataStore : IDisposable
{
    Task InitializeAsync();

    Task SaveVariablesAsync(IDictionary<string, object?> variables, IDictionary<string, VariableMetadata> metadata);
    Task<(Dictionary<string, object?>, Dictionary<string, VariableMetadata>)> LoadVariablesAsync();

    /// <summary>Stores the content pins of the scripts a run checked before it started, sealed. Null removes them.</summary>
    Task SavePreflightPinsAsync(PreflightPins? pins);

    /// <summary>The stored pins, or null when they are absent, not sealed, or were changed.</summary>
    Task<PreflightPins?> LoadPreflightPinsAsync();

    Task SaveLineageAsync(IEnumerable<LineageEntry> entries);
    Task<IEnumerable<LineageEntry>> LoadLineageAsync();

    Task<IEnumerable<SavedTempTable>> LoadAllTempTablesAsync();
    Task SaveTempTablesAsync(IEnumerable<SavedTempTable> tables);

    Task SaveConnectionsAsync(IEnumerable<ETL_SQL.Core.Data.ConnectionInfo> connections);
    Task<IEnumerable<ETL_SQL.Core.Data.ConnectionInfo>> LoadConnectionsAsync();




    Task SaveDockerStateAsync(string? lastConn, IDictionary<string, string>? connStrings);
    Task<(string? LastConn, Dictionary<string, string> ConnStrings)> LoadDockerStateAsync();
}

public interface ISessionMetadataStoreFactory
{
    ISessionMetadataStore Create(
        string sessionId,
        string sessionRoot,
        string machineKeyEntropy,
        string? keyScope = null);
}

/// <summary>
/// The scripts one run checked before its first statement: a digest of the root and of every child it names
/// with a literal path. A resumed run continues only with the same content.
/// </summary>
public sealed record PreflightPins(string SessionId, string Root, SortedDictionary<string, string> Children)
{
    // Keep pending updates inside the protected checkpoint alongside the script identity.
    public PendingJobState? JobState { get; init; }

    public bool Matches(PreflightPins? other) => other is not null
        && SessionId == other.SessionId && Root == other.Root && Children.SequenceEqual(other.Children);
}

/// <param name="Rules">
/// CREATE TABLE as text, when the table has a DEFAULT, CHECK, foreign key or table-level rule. An expression can't be read
/// back from JSON, so <paramref name="Schema"/> leaves these out.
/// </param>
/// <param name="CarriedTypes">The declared types that came with the rows, for columns that the table itself declares no type for.</param>
public record SavedTempTable(string TableName, List<ColumnDefinition> Schema, List<string> ChunkNames, string? Rules = null, long? RowCount = null, long? LastIdentity = null, List<SavedIndex>? Indexes = null,
    Dictionary<string, string>? CarriedTypes = null);

/// <summary>An index that <c>CREATE INDEX</c> made on a temp table.</summary>
public record SavedIndex(string Name, List<string> Columns, bool IsUnique);

public sealed record PendingJobState(string? ScriptPath, Dictionary<string, string> Updates, string[] WatermarkKeys,
    bool CaseSensitive, Dictionary<string, WatermarkSource> Sources);

public sealed record WatermarkSource(string Table, string Column);
