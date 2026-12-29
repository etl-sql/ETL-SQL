using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ETL_SQL.Core;

namespace ETL_SQL.Analysis.Lineage;

public class LineageGraphRenderer
{
    public string Render(ILineageTracker tracker, string? targetTable = null, string? targetColumn = null)
    {
        var sb = new StringBuilder();
        var allEntries = targetTable != null
            ? tracker.GetAncestors(targetTable, targetColumn).ToList()
            : tracker.GetFullLineage().ToList();

        if (!allEntries.Any()) return "No lineage data found.";

        // Find roots (terminal nodes in the graph we are looking at)
        var sourceTables = allEntries.SelectMany(e => e.SourceTables).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var roots = allEntries.Where(e => !sourceTables.Contains(e.TargetTable) || (targetColumn != null && e.TargetColumn == targetColumn)).ToList();

        if (targetTable != null)
        {
            roots = roots.Where(e => e.TargetTable.Equals(targetTable, StringComparison.OrdinalIgnoreCase)).ToList();
            if (targetColumn != null)
            {
                roots = roots.Where(e => e.TargetColumn == null || e.TargetColumn.Equals(targetColumn, StringComparison.OrdinalIgnoreCase)).ToList();
            }
        }

        var groupedByTable = roots.GroupBy(e => e.TargetTable, StringComparer.OrdinalIgnoreCase);

        foreach (var tableGroup in groupedByTable)
        {
            sb.AppendLine(FormatGroupHeader(tableGroup.First().TargetTableDisplay));

            var columns = tableGroup.Where(e => e.TargetColumn != null).GroupBy(e => e.TargetColumn!, StringComparer.OrdinalIgnoreCase);
            if (targetColumn != null) columns = columns.Where(g => g.Key.Equals(targetColumn, StringComparison.OrdinalIgnoreCase));

            int colCount = columns.Count();
            int colIdx = 0;
            foreach (var colGroup in columns)
            {
                bool isLastCol = ++colIdx == colCount;
                string prefix = isLastCol ? "└── " : "├── ";
                sb.AppendLine($"{prefix}{colGroup.Key}");

                var entry = colGroup.First();
                RenderSources(sb, tracker, entry, isLastCol ? "    " : "│   ", 1, new HashSet<string>());
            }

            // Also handle table-level lineage if no columns or specifically asked for table
            if (!columns.Any() || targetColumn == null)
            {
                var tableEntry = tableGroup.FirstOrDefault(e => e.TargetColumn == null);
                if (tableEntry != null)
                {
                    RenderSources(sb, tracker, tableEntry, "    ", 1, new HashSet<string>());
                }
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public string RenderMermaid(ILineageTracker tracker, string? targetTable = null, string? targetColumn = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("graph TD");
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = targetTable != null
            ? tracker.GetAncestors(targetTable, targetColumn).ToList()
            : tracker.GetFullLineage().ToList();

        var edges = new HashSet<(string Source, string Target)>();
        foreach (var entry in entries)
        {
            // Node identity stays logical (stable across scripts); only the label is physical.
            string target = tracker.NameInScript(entry, entry.TargetTable);
            string rawNodeId = entry.TargetColumn != null ? $"{target}_{entry.TargetColumn}" : target;
            string nodeId = CleanId(rawNodeId);
            string label = Qualify(entry.TargetTableDisplay, entry.TargetColumn);

            if (visited.Add(nodeId))
            {
                sb.AppendLine(MermaidNode(nodeId, entry.TargetTable, label));
            }

            for (int i = 0; i < entry.SourceTables.Count; i++)
            {
                string srcTable = entry.SourceTables[i];
                string? srcCol = entry.SourceColumns.Count > i ? entry.SourceColumns[i] : null;
                string source = tracker.NameInScript(entry, srcTable);
                string rawSrcNodeId = srcCol != null ? $"{source}_{srcCol}" : source;
                string srcNodeId = CleanId(rawSrcNodeId);
                string srcLabel = Qualify(entry.SourceTableDisplay(i), srcCol);

                if (visited.Add(srcNodeId))
                {
                    sb.AppendLine(MermaidNode(srcNodeId, srcTable, srcLabel));
                }
                if (edges.Add((srcNodeId, nodeId)))
                    sb.AppendLine($"    {srcNodeId} --> {nodeId}");
            }
        }

        return sb.ToString();
    }

    private string CleanId(string id) => new string(id.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());

    /// <summary>
    /// Appends a column to a source label. Dot notation is the SQL convention and stays for table
    /// names, but a file descriptor ("FLATFILE C:\tmp\patients.csv") already contains dots, so
    /// "....csv.date_of_birth" would read as another path segment — those get brackets instead.
    /// </summary>
    private static string Qualify(string sourceDisplay, string? column)
    {
        if (string.IsNullOrEmpty(column)) return sourceDisplay;
        return sourceDisplay.Contains(' ')
            ? $"{sourceDisplay} [{column}]"
            : $"{sourceDisplay}.{column}";
    }

    private static string FormatGroupHeader(string tableName) =>
        tableName.StartsWith("report:", StringComparison.OrdinalIgnoreCase)
            ? $"[Visual: {tableName[7..]}]"
            : tableName.StartsWith("dataset:", StringComparison.OrdinalIgnoreCase)
                ? $"[Dataset: {tableName[8..]}]"
                : $"[Table: {tableName}]";

    private static string MermaidNode(string nodeId, string tableName, string label)
    {
        if (tableName.StartsWith("report:", StringComparison.OrdinalIgnoreCase))
            return $"    {nodeId}(\"{label}\")";      // rounded rectangle — report visual
        if (tableName.StartsWith("dataset:", StringComparison.OrdinalIgnoreCase))
            return $"    {nodeId}[(\"{label}\")]";    // cylinder — dataset
        return $"    {nodeId}[\"{label}\"]";           // rectangle — table/temp
    }

    private void RenderSources(StringBuilder sb, ILineageTracker tracker, LineageEntry entry, string indent, int depth, HashSet<string> visited)
    {
        string key = entry.TargetColumn != null ? $"{entry.TargetTable}.{entry.TargetColumn}.{entry.Operation}" : $"{entry.TargetTable}.{entry.Operation}";
        if (visited.Contains(key)) return;
        visited.Add(key);

        // Show transformation annotation on the entry itself (before its sources)
        if (entry.TransformationKind != TransformationKind.Unknown && entry.TransformationKind != TransformationKind.PassThrough)
        {
            string kindLabel = entry.TransformationKind.ToString();
            string fnLabel = entry.FunctionsApplied?.Count > 0 ? $" [{string.Join(", ", entry.FunctionsApplied)}]" : string.Empty;
            sb.AppendLine($"{indent}    ⟶ {kindLabel}{fnLabel}");
        }

        int sourceCount = entry.SourceTables.Count;
        for (int i = 0; i < sourceCount; i++)
        {
            string sourceTable = entry.SourceTables[i];
            string? sourceCol = entry.SourceColumns.Count > i ? entry.SourceColumns[i] : null;

            bool isLastSource = i == sourceCount - 1;
            string prefix = isLastSource ? "└── " : "├── ";
            // Display the physical identifier ("FLATFILE C:\tmp\patients.csv") but keep walking
            // the graph by the logical name, which is what the tracker is keyed on.
            string label = Qualify(entry.SourceTableDisplay(i), sourceCol);

            sb.AppendLine($"{indent}{prefix}{label}");

            var deeperEntries = sourceCol != null
                ? tracker.GetColumnLineage(sourceTable, sourceCol).ToList()
                : tracker.GetLineage(sourceTable).ToList();

            if (deeperEntries.Any())
            {
                RenderSources(sb, tracker, deeperEntries.First(), indent + (isLastSource ? "    " : "│   "), depth + 1, visited);
            }
        }
    }
}
