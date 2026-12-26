using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using ETL_SQL.Engine.Lineage;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles INSERT LINEAGE FOR TABLE &lt;table&gt; FROM &lt;source&gt; — imports lineage from an
/// OpenLineage JSON document (a file path, or inline JSON). The import is intended as an up-front
/// seed: any lineage the script subsequently produces accrues on top (last-writer-wins). The
/// FOR TABLE clause names the focus table for error context; the whole document is imported.
/// </summary>
public class CreateLineageStatementHandler : IStatementHandler
{
    public Type SupportedStatementType => typeof(CreateLineageStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (CreateLineageStatement)statement;
        var row = new Row();

        var source = (await context.EvaluateOperand(stmt.Source, row))?.ToString();
        if (string.IsNullOrWhiteSpace(source))
            throw new ExecutionException("INSERT LINEAGE: the FROM source evaluated to null or empty.");

        string content;
        var trimmed = source.TrimStart();
        if (trimmed.StartsWith("{") || trimmed.StartsWith("["))
        {
            content = source; // inline JSON
        }
        else
        {
            var path = new FileSystemPolicyAuthorizer(context.SecurityService)
                .Authorize(context, context.ResolvePath(source), FileSystemAccessKind.Read, validateFileType: false)
                .CanonicalPath;
            if (!File.Exists(path))
                throw new ExecutionException($"INSERT LINEAGE: lineage source file not found: {source}");
            try
            {
                content = await File.ReadAllTextAsync(path);
            }
            catch (IOException ex)
            {
                throw new ExecutionException($"INSERT LINEAGE: could not read lineage source: {ex.Message}");
            }
        }

        // Map each live connection's OpenLineage namespace back to the alias this script uses, so
        // imported datasets are re-qualified into names the rest of the script will chain to even
        // when the exporting script called the same database something else.
        var namespaceAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var focus = (await context.EvaluateOperand(stmt.TableName, row))?.ToString();
        var focusAlias = LineageName.AliasOf(focus ?? "");
        foreach (var kv in context.Connections.OrderByDescending(c => c.Key.Equals(focusAlias, StringComparison.OrdinalIgnoreCase)))
        {
            if (kv.Value == null) continue;
            var ns = OpenLineageExporter.ResolveConnectionNamespace(kv.Key, kv.Value);
            // Every file connector resolves to the same "file://" namespace, so it identifies no
            // single connection; file datasets carry their full path as the name instead.
            if (ns.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) continue;
            // Two connections can stand for one place. The one that the statement names comes first.
            namespaceAliases.TryAdd(ns, kv.Key);
        }
        // SET NO_SAVE_CONNECTION leaves the server out of an export. The rest is enough if only one connection fits.
        foreach (var candidates in context.Connections
            .Where(kv => kv.Value != null && namespaceAliases.ContainsValue(kv.Key))
            .GroupBy(kv => OpenLineageExporter.LocationNamespace(kv.Value, noSaveConnection: true), kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1 && !group.Key.EndsWith("/unknown", StringComparison.Ordinal)).ToList())
            namespaceAliases.TryAdd(candidates.Key, candidates.Single());

        List<LineageEntry> entries;
        try
        {
            entries = OpenLineageImporter.Import(content, namespaceAliases, context.Connections.Keys.ToList());
        }
        catch (ExecutionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ExecutionException($"INSERT LINEAGE: failed to parse OpenLineage document: {ex.Message}");
        }

        if (entries.Count == 0)
        {
            context.Log("INSERT LINEAGE: no lineage edges found in the source document.");
            return;
        }

        // OpenLineage carries namespaces, not tracker display strings. Capture the mapped
        // connection here so a later session restore never needs to resolve it again.
        var tracker = context.LineageTracker;
        string? Physical(string table) => LineageTracker.ResolvePhysicalDescriptor(
            table, tracker.ConnectionResolver, tracker.NoSaveConnection);
        foreach (var entry in entries)
        {
            entry.TargetTablePhysical ??= Physical(entry.TargetTable);
            entry.SourceTablesPhysical = entry.SourceTables.Select((table, i) => entry.SourceTablesPhysical.ElementAtOrDefault(i) ?? Physical(table)).ToList();
            var names = tracker.LineageNamesOf(entry.SourceTables.Prepend(entry.TargetTable));
            if (names != null)
                entry.LineageNames = names.Concat(entry.LineageNames ?? new Dictionary<string, string>())
                    .DistinctBy(n => n.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(n => n.Key, n => n.Value, StringComparer.OrdinalIgnoreCase);
        }
        tracker.LoadState(entries);

        var tableCount = entries.Select(e => e.TargetTable).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        context.Log($"Imported lineage for {tableCount} table(s), {entries.Count} entry(ies).");

        if (!string.IsNullOrWhiteSpace(focus) &&
            !entries.Any(e => string.Equals(e.TargetTable, focus, StringComparison.OrdinalIgnoreCase)))
        {
            context.Log($"Note: INSERT LINEAGE focus table '{focus}' was not present in the imported document.");
        }
    }
}
