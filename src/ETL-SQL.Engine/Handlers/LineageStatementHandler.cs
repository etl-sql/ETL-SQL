using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Lineage;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using ETL_SQL.Engine.Lineage;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the LINEAGE statement, providing a visual and detailed trace of data origins and transformations.
/// </summary>
public class LineageStatementHandler : IStatementHandler
{
    /// <summary>What a register entry names: the statement, never a path.</summary>
    private const string Operation = "LINEAGE EXPORT";

    private readonly ILogger _logger;
    public Type SupportedStatementType => typeof(LineageStatement);

    public LineageStatementHandler(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>Executes the LINEAGE statement, rendering both a visual graph and a detailed audit log.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (LineageStatement)statement;

        // OpenLineage export mode
        if (stmt.ExportAsOpenLineage && !string.IsNullOrEmpty(stmt.ExportPath))
        {
            var fullPath = new FileSystemPolicyAuthorizer(context.SecurityService)
                .Authorize(context, context.ResolvePath(stmt.ExportPath), FileSystemAccessKind.Write, validateFileType: false)
                .CanonicalPath;
            if (context.IsWhatIf)
            {
                context.Log($"WHAT IF: Would export lineage to '{fullPath}'.", ConsoleColor.Yellow);
                return;
            }

            var scriptName = LineageJobName.Resolve(context.JobName, context.LineageTracker.GlobalMetadata, context.CurrentScriptPath);
            var jobNamespace = context.LineageNamespace ?? "etl-sql";

            var connectionNamespaces = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in context.Connections)
            {
                if (kv.Value != null)
                {
                    connectionNamespaces[kv.Key] = OpenLineageExporter.ResolveConnectionNamespace(kv.Key, kv.Value, context.NoSaveConnection);
                }
            }

            await MutationGuard.LocalFileAsync(Operation, () => OpenLineageExporter.ExportToFileAsync(
                context.LineageTracker,
                context.SessionId ?? "session",
                scriptName,
                fullPath,
                jobNamespace,
                connectionNamespaces,
                _logger));
            _logger.WriteLine($"OpenLineage export written to: {fullPath}", ConsoleColor.Green);
            return;
        }

        string? targetName = stmt.TargetTable?.FullyQualifiedName;

        var entries = (targetName != null
            ? (stmt.ColumnName != null
                ? context.LineageTracker.GetColumnLineage(targetName, stmt.ColumnName)
                : context.LineageTracker.GetLineage(targetName))
            : context.LineageTracker.GetFullLineage()).ToList();

        if (!string.IsNullOrEmpty(stmt.IntoTable))
        {
            var table = await BuildLineageTable(entries, context.Connections);
            await DestinationReplacement.StoreResultAsync(context, stmt.IntoTable, table);
            context.LastResult = table;
            context.LastResultSets.Add(table);
            context.OnResultSet?.Invoke(table);
            return;
        }

        if (!entries.Any())
        {
            _logger.WriteLine($"No lineage information found for '{targetName}'{(stmt.ColumnName != null ? "." + stmt.ColumnName : "")}.", ConsoleColor.Yellow);
            return;
        }

        string Display(LineageEntry entry, string table, string physical)
        {
            var logical = context.LineageTracker.NameInScript(entry, table);
            return (logical == physical ? logical : $"{logical} ({physical})").ReplaceLineEndings(" ");
        }

        string Sources(LineageEntry entry) => entry.SourceTables.Count == 0
            ? "(Direct Values)"
            : string.Join(", ", entry.SourceTables.Select((name, i) => Display(entry, name, entry.SourceTableDisplay(i))));

        static string Cell(string text) => text.Replace("|", "&#124;").ReplaceLineEndings("<br/>");

        var targets = entries.Where(e => string.Equals(e.TargetTable, targetName, StringComparison.OrdinalIgnoreCase))
            .Select(e => Display(e, e.TargetTable, e.TargetTableDisplay)).Distinct().ToList();
        var heading = targets.Count == 0 ? targetName ?? "All tables" : string.Join(", ", targets);
        var renderer = new LineageGraphRenderer();

        // Handle Export
        if (!string.IsNullOrEmpty(stmt.ExportPath))
        {
            var fullPath = new FileSystemPolicyAuthorizer(context.SecurityService)
                .Authorize(context, context.ResolvePath(stmt.ExportPath), FileSystemAccessKind.Write, validateFileType: false)
                .CanonicalPath;
            if (context.IsWhatIf)
            {
                context.Log($"WHAT IF: Would export lineage to '{fullPath}'.", ConsoleColor.Yellow);
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"# Data Lineage Report: {Cell(heading)}");
            if (stmt.ColumnName != null) sb.AppendLine($"## Column: {stmt.ColumnName}");
            sb.AppendLine();
            sb.AppendLine("## Visual Graph");
            sb.AppendLine("```mermaid");
            sb.AppendLine(renderer.RenderMermaid(context.LineageTracker, targetName, stmt.ColumnName));
            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("## Detailed Audit Log");
            sb.AppendLine("| Timestamp | Operation | Target | Sources | Metadata | transformation_kind | transformation_expression | functions_applied |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |");

            foreach (var entry in Storage.LineageDataSource.MergeHops(entries))
            {
                string sources = Sources(entry);
                if (entry.SourceColumns.Any()) sources += $" ({string.Join(", ", entry.SourceColumns)})";

                var metaParts = entry.Metadata.Select(kv => $"**{kv.Key}**: {kv.Value}").ToList();
                if (!string.IsNullOrEmpty(entry.DerivedFromDescriptions)) metaParts.Add($"*Derived From*: {entry.DerivedFromDescriptions}");
                string metadataStr = string.Join("<br/>", metaParts);

                var target = Display(entry, entry.TargetTable, entry.TargetTableDisplay);
                if (entry.TargetColumn != null) target += "." + entry.TargetColumn;
                var formula = SecretRedactor.Redact(context.LineageTracker.FormulaToShare(entry)) ?? "";
                var functions = string.Join(", ", entry.FunctionsApplied ?? []);
                sb.AppendLine($"| {entry.Timestamp:yyyy-MM-dd HH:mm:ss} | {Cell(entry.Operation)} | {Cell(target)} | {Cell(sources)} | {Cell(metadataStr)} | {entry.TransformationKind} | {Cell(formula)} | {Cell(functions)} |");
            }

            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) MutationGuard.LocalFile(Operation, () => Directory.CreateDirectory(dir));
            await MutationGuard.LocalFileAsync(Operation, () => File.WriteAllTextAsync(fullPath, sb.ToString()));
            _logger.WriteLine($"Lineage report exported to: {fullPath}", ConsoleColor.Green);
        }

        // Visual Tree Representation (Console)
        _logger.WriteLine($"\nVisual Lineage for {heading}{(stmt.ColumnName != null ? "." + stmt.ColumnName : "")}:", ConsoleColor.Cyan);
        string graph = renderer.Render(context.LineageTracker, targetName, stmt.ColumnName);
        _logger.WriteLine(graph, ConsoleColor.Gray);

        _logger.WriteLine($"\nDetailed Audit Log for {heading}:", ConsoleColor.Cyan);
        _logger.WriteLine(new string('-', 80));
        _logger.WriteLine($"{"Timestamp",-20} | {"Operation",-15} | Target | Sources");
        _logger.WriteLine(new string('-', 80));

        foreach (var entry in entries)
        {
            string sources = Sources(entry);
            _logger.WriteLine($"{entry.Timestamp:yyyy-MM-dd HH:mm:ss} | {entry.Operation,-15} | {Display(entry, entry.TargetTable, entry.TargetTableDisplay)} | {sources}");

            if (entry.TargetColumn != null)
            {
                string srcCols = entry.SourceColumns.Any() ? string.Join(", ", entry.SourceColumns) : "(None)";
                _logger.WriteLine($"  -> Column: {entry.TargetColumn,-15} (Sources: {srcCols})", ConsoleColor.DarkGray);
            }

            foreach (var tag in entry.Metadata)
            {
                _logger.WriteLine($"  -> @{tag.Key}: {tag.Value}", ConsoleColor.DarkMagenta);
            }

            if (!string.IsNullOrEmpty(entry.DerivedFromDescriptions))
            {
                _logger.WriteLine($"  -> Derived From: {entry.DerivedFromDescriptions}", ConsoleColor.DarkCyan);
            }

            if (!string.IsNullOrEmpty(entry.SourceFile) || entry.Line > 0)
            {
                string loc = $"[{entry.SourceFile ?? "Script"}:{entry.Line},{entry.Column}]";
                _logger.WriteLine($"  -> Source Location: {loc}", ConsoleColor.DarkYellow);
            }
        }
        _logger.WriteLine(new string('-', 80) + "\n");
    }

    private static async Task<DataTable> BuildLineageTable(
        IEnumerable<LineageEntry> entries,
        IDictionary<string, IDataSource>? connections = null)
    {
        var table = new DataTable();
        table.SetColumns(new[]
        {
            "timestamp", "operation", "target_table", "target_column",
            "source_tables", "source_physical_paths", "source_columns", "description", "metadata",
            "derived_from_descriptions", "source_file", "line", "column",
            "transformation_kind", "transformation_expression", "functions_applied"
        });

        foreach (var entry in entries)
        {
            var row = new Row();
            row["timestamp"] = entry.Timestamp;
            row["operation"] = entry.Operation;
            row["target_table"] = entry.TargetTableDisplay;
            row["target_column"] = entry.TargetColumn;
            row["source_tables"] = string.Join(", ", entry.SourceTables);
            row["source_physical_paths"] = ResolvePhysicalPaths(entry, connections);
            row["source_columns"] = string.Join(", ", entry.SourceColumns);
            row["description"] = entry.Description;
            row["metadata"] = System.Text.Json.JsonSerializer.Serialize(entry.Metadata);
            row["derived_from_descriptions"] = entry.DerivedFromDescriptions;
            row["source_file"] = entry.SourceFile;
            row["line"] = entry.Line;
            row["column"] = entry.Column;
            row["transformation_kind"] = entry.TransformationKind == TransformationKind.Unknown ? null : entry.TransformationKind.ToString();
            row["transformation_expression"] = entry.TransformationExpression;
            row["functions_applied"] = entry.FunctionsApplied != null ? string.Join(", ", entry.FunctionsApplied) : null;
            await table.AddRowAsync(row);
        }

        return table;
    }

    /// <summary>
    /// Physical identifiers for an entry's sources ("FLATFILE C:\tmp\patients.csv",
    /// "localhost:EDW.dbo.Patient"). The tracker resolves these when the entry is recorded, while
    /// the connection is still open, so they survive into exported and re-imported lineage.
    /// An unresolved source shows only its connector type: the live connection's path can be a service
    /// address that holds a key, and the alias may have been reused since the entry was recorded.
    /// </summary>
    private static string? ResolvePhysicalPaths(
        LineageEntry entry,
        IDictionary<string, IDataSource>? connections)
    {
        if (entry.SourceTables.Count == 0) return null;

        var labels = new List<string>(entry.SourceTables.Count);
        bool anyResolved = false;

        for (int i = 0; i < entry.SourceTables.Count; i++)
        {
            var physical = i < entry.SourceTablesPhysical.Count ? entry.SourceTablesPhysical[i] : null;
            if (physical != null)
            {
                anyResolved = true;
                labels.Add(physical);
                continue;
            }

            // Source may be qualified: "pats.FILE" — the connection alias is the first segment.
            var src = entry.SourceTables[i];
            var alias = src.Split('.')[0];
            if (connections != null && connections.TryGetValue(alias, out var ds))
            {
                anyResolved = true;
                labels.Add(ds.ConnectorType?.ToUpperInvariant() ?? "SOURCE");
            }
            else
            {
                labels.Add(src);
            }
        }
        return anyResolved ? string.Join(", ", labels) : null;
    }
}
