using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core;

namespace ETL_SQL.Engine.Jobs;

/// <summary>
/// The lineage requests a hosted worker can make of its parent. All are within the run's own tenant. The parent also decides
/// which job, script and time saved lineage is filed under, so a request has no place for them.
/// </summary>
public static class LineageServiceContract
{
    public const string Save = "lineage.save";
    public const string ForTable = "lineage.table";
    public const string ForTag = "lineage.tag";
    public const string ForJob = "lineage.job";
    public const string Recent = "lineage.recent";
    public const string MissingMetadata = "lineage.missing";

    public const string RequestInvalid = "LINEAGE_REQUEST_INVALID";
    public const string RowTooLarge = "LINEAGE_ROW_TOO_LARGE";

    /// <summary>The most rows one read can ask for.</summary>
    public const int MaximumRows = 10_000;

    /// <summary>The most JSON in one save, unless a single row is larger.</summary>
    public const int SaveBytes = 128 * 1024;

    /// <summary>The largest row that fits in a save.</summary>
    public const int MaximumSavedRowBytes = 240 * 1024;
}

/// <summary>What the catalog keeps of a <see cref="LineageEntry"/>.</summary>
public sealed record LineageRow(
    string TargetTable, string? TargetColumn, IReadOnlyList<string> SourceTables, IReadOnlyList<string> SourceColumns, string Operation,
    IReadOnlyDictionary<string, string> Tags, string? SourceFile, int Line, TransformationKind TransformationKind,
    string? TransformationExpression, IReadOnlyList<string>? FunctionsApplied, string? DerivedFromDescriptions)
{
    public static LineageRow From(LineageEntry entry) => new(
        entry.TargetTable, entry.TargetColumn, entry.SourceTables, entry.SourceColumns, entry.Operation, entry.Metadata, entry.SourceFile,
        entry.Line, entry.TransformationKind, entry.TransformationExpression, entry.FunctionsApplied, entry.DerivedFromDescriptions);

    public LineageEntry ToEntry() => new(TargetTable, Operation)
    {
        TargetColumn = TargetColumn,
        SourceTables = SourceTables.ToList(),
        SourceColumns = SourceColumns.ToList(),
        Metadata = new Dictionary<string, string>(Tags),
        SourceFile = SourceFile,
        Line = Line,
        TransformationKind = TransformationKind,
        TransformationExpression = TransformationExpression,
        FunctionsApplied = FunctionsApplied,
        DerivedFromDescriptions = DerivedFromDescriptions,
    };
}

public sealed record LineageSaveRequest(IReadOnlyList<LineageRow> Rows);

public sealed record LineageSaved(int Rows);

/// <param name="Name">The table, tag or job; null where the read takes none.</param>
/// <param name="Value">The tag's value; null for any, and for every other read.</param>
/// <param name="RequiredTags">Only for missing metadata.</param>
/// <param name="Limit">How many rows the whole read may return.</param>
/// <param name="Skip">How many of them the caller already has.</param>
public sealed record LineageReadRequest(string? Name, string? Value, IReadOnlyList<string>? RequiredTags, int Limit, int Skip);
