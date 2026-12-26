using System;
using System.Collections.Generic;
using System.Text.Json;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Engine.Lineage
{
    /// <summary>
    /// Reverse of <see cref="OpenLineageExporter"/>: parses OpenLineage RunEvent JSON (a .jsonl file
    /// may contain one RunEvent per line) back into <see cref="LineageEntry"/> rows so previously
    /// exported lineage can be re-imported via INSERT LINEAGE ... FROM.
    ///
    /// Round-trip notes (inherent to the OpenLineage shape we emit):
    /// - One entry is produced per (output table, column) with paired source table/column lists,
    ///   so multi-source columns survive the lineage-tracker's location-based dedup.
    /// - Tags are emitted by the exporter at the output (table) level, so re-imported tags land as
    ///   table-level metadata even if they originated on a specific column.
    /// - TransformationKind is reconstructed best-effort from the OpenLineage transformation subtype.
    /// </summary>
    public static class OpenLineageImporter
    {
        public static List<LineageEntry> Import(string content) => Import(content, null);

        /// <summary>
        /// Parses OpenLineage content into lineage entries.
        /// </summary>
        /// <param name="content">One RunEvent per line (.jsonl), or a single JSON object.</param>
        /// <param name="namespaceAliases">
        /// Maps an OpenLineage dataset namespace ("mssql://localhost/EDW") to the connection alias
        /// the importing script uses for it. Export strips the alias, because the alias is a
        /// script-local name and the namespace is the portable identity — so without this map an
        /// imported "dbo.Patient" would never chain to this script's "hospital.dbo.Patient".
        /// Re-qualifying on the way in is what lets lineage continue across scripts that name the
        /// same database differently.
        /// </param>
        /// <param name="localAliases">
        /// The connections of the importing script. A lineage name or an alias of another script can be an alias
        /// here that means another database, so such a table keeps only its own name.
        /// </param>
        public static List<LineageEntry> Import(string content, IReadOnlyDictionary<string, string>? namespaceAliases, IReadOnlyCollection<string>? localAliases = null)
        {
            var entries = new List<LineageEntry>();
            if (string.IsNullOrWhiteSpace(content)) return entries;

            foreach (var rawLine in content.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(line);
                }
                catch (JsonException ex)
                {
                    throw new ExecutionException($"Invalid OpenLineage JSON: {ex.Message}");
                }

                using (doc)
                {
                    ImportRunEvent(doc.RootElement, entries, namespaceAliases, localAliases);
                }
            }

            return entries;
        }

        /// <summary>Re-attaches the importing script's connection alias to a dataset name.</summary>
        private static string Qualify(string? ns, string name, IReadOnlyDictionary<string, string>? namespaceAliases)
        {
            if (namespaceAliases == null || string.IsNullOrEmpty(ns)) return name;
            // Temp tables and other session-local datasets keep their own names.
            if (name.StartsWith('#') || name.StartsWith('@')) return name;
            // A file dataset's name is already its full path — that is its identity, and every file
            // connector shares the one "file://" namespace, so aliasing would merge unrelated files.
            if (ns.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return name;
            return namespaceAliases.TryGetValue(ns, out var alias) && !string.IsNullOrEmpty(alias)
                ? $"{alias}.{name}"
                : name;
        }

        /// <summary>
        /// A table on a connection that this script does not have, but whose lineage name or alias the file has:
        /// it keeps that, so the next export says the same.
        /// </summary>
        private static string KeepPlace(string? ns, string name, string table, IReadOnlyCollection<string>? localAliases, Places places)
        {
            if (table != name) return table;
            bool IsLocal(string place) => localAliases?.Contains(place, StringComparer.OrdinalIgnoreCase) == true;
            if (LineageName.TryFromNamespace(ns, out var lineageName) && !IsLocal(lineageName))
            {
                (places.Names ??= new(StringComparer.OrdinalIgnoreCase))[lineageName] = lineageName;
                return $"{lineageName}.{name}";
            }
            if (!LineageName.TryAliasFromNamespace(ns, out var alias) || IsLocal(alias)) return table;
            (places.Namespaces ??= new(StringComparer.OrdinalIgnoreCase))[alias] = ns!;
            return $"{alias}.{name}";
        }

        /// <summary>A whole file is shown by its lineage name alone, as the tracker does.</summary>
        private static string Shown(string table) =>
            table.EndsWith(".FILE", StringComparison.OrdinalIgnoreCase) && table.IndexOf('.') == table.Length - 5 ? table[..^5] : table;

        private static IReadOnlyDictionary<string, string>? Join(Dictionary<string, string>? target, IReadOnlyDictionary<string, string>? sources)
        {
            if (target == null || sources == null) return target ?? sources;
            foreach (var (key, value) in sources) target.TryAdd(key, value);
            return target;
        }

        private sealed class Places
        {
            public Dictionary<string, string>? Names { get; set; }
            public Dictionary<string, string>? Namespaces { get; set; }
        }

        /// <summary>A BigQuery table that is written with its project: project.dataset.table.</summary>
        private static bool StartsWithProject(JsonElement dataset, string? ns, string name) =>
            name.Split('.').Length > 2
            && (ns?.StartsWith("bigquery://", StringComparison.OrdinalIgnoreCase) == true
                || (dataset.TryGetProperty("etlSqlProject", out var mark) && mark.ValueKind == JsonValueKind.True));

        private static void ImportRunEvent(JsonElement root, List<LineageEntry> entries, IReadOnlyDictionary<string, string>? namespaceAliases, IReadOnlyCollection<string>? localAliases)
        {
            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("outputs", out var outputs) || outputs.ValueKind != JsonValueKind.Array) return;

            foreach (var output in outputs.EnumerateArray())
            {
                if (!output.TryGetProperty("name", out var nameEl)) continue;
                var rawName = nameEl.GetString();
                if (string.IsNullOrEmpty(rawName)) continue;

                var ns = output.TryGetProperty("namespace", out var nsEl) ? nsEl.GetString() : null;
                var places = new Places();
                var table = KeepPlace(ns, rawName, Qualify(ns, rawName, namespaceAliases), localAliases, places);

                if (!output.TryGetProperty("facets", out var facets) || facets.ValueKind != JsonValueKind.Object)
                    continue;

                int start = entries.Count;
                ImportColumnLineage(table, facets, entries, namespaceAliases, localAliases);
                ImportTableTags(table, facets, entries);
                bool withProject = StartsWithProject(output, ns, rawName);
                foreach (var entry in entries.Skip(start))
                {
                    if (withProject) entry.ProjectTables = [table, .. entry.ProjectTables ?? []];
                    if (places.Names != null) entry.TargetTablePhysical = Shown(table);
                    entry.LineageNames = Join(places.Names, entry.LineageNames);
                    entry.BoundNamespaces = Join(places.Namespaces, entry.BoundNamespaces);
                }
            }
        }

        private static void ImportColumnLineage(string table, JsonElement facets, List<LineageEntry> entries, IReadOnlyDictionary<string, string>? namespaceAliases, IReadOnlyCollection<string>? localAliases)
        {
            if (!facets.TryGetProperty("columnLineage", out var colLin) || colLin.ValueKind != JsonValueKind.Object) return;
            if (!colLin.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object) return;

            foreach (var field in fields.EnumerateObject())
            {
                var places = new Places();
                var srcTables = new List<string>();
                var srcColumns = new List<string>();
                var projectTables = new List<string>();
                var physical = new List<string?>();
                var kind = TransformationKind.Unknown;
                string? transformExpr = null;

                if (field.Value.TryGetProperty("inputFields", out var inputs) && inputs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var inp in inputs.EnumerateArray())
                    {
                        var st = inp.TryGetProperty("name", out var n) ? n.GetString() : null;
                        if (string.IsNullOrEmpty(st)) continue;

                        var srcNs = inp.TryGetProperty("namespace", out var snsEl) ? snsEl.GetString() : null;
                        var sc = inp.TryGetProperty("field", out var f) ? f.GetString() : null;
                        var source = KeepPlace(srcNs, st, Qualify(srcNs, st, namespaceAliases), localAliases, places);
                        srcTables.Add(source);
                        physical.Add(places.Names?.ContainsKey(LineageName.AliasOf(source) ?? "") == true ? Shown(source) : null);
                        if (StartsWithProject(inp, srcNs, st)) projectTables.Add(source);
                        srcColumns.Add(sc ?? string.Empty);

                        if (kind == TransformationKind.Unknown
                            && inp.TryGetProperty("transformations", out var trs)
                            && trs.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var tr in trs.EnumerateArray())
                            {
                                // Prefer the exact kind when the document carries one — the standard
                                // subtype is a lossy projection of it. Documents from other
                                // producers have no such field and fall back to the subtype.
                                if (tr.TryGetProperty("etlSqlKind", out var exact)
                                    && Enum.TryParse<TransformationKind>(exact.GetString(), true, out var exactKind))
                                {
                                    kind = exactKind;
                                }
                                else
                                {
                                    var subtype = tr.TryGetProperty("subtype", out var sub) ? sub.GetString() : null;
                                    kind = ReverseTransform(subtype);
                                }
                                if (tr.TryGetProperty("description", out var d))
                                {
                                    var ds = d.GetString();
                                    if (!string.IsNullOrEmpty(ds)) transformExpr = ds;
                                }
                                break;
                            }
                        }
                    }
                }

                entries.Add(new LineageEntry(table, "IMPORTED")
                {
                    TargetColumn = field.Name,
                    SourceTables = srcTables,
                    SourceTablesPhysical = physical,
                    LineageNames = places.Names,
                    BoundNamespaces = places.Namespaces,
                    SourceColumns = srcColumns,
                    TransformationKind = kind,
                    TransformationExpression = transformExpr,
                    ProjectTables = projectTables.Count > 0 ? projectTables : null
                });
            }
        }

        private static void ImportTableTags(string table, JsonElement facets, List<LineageEntry> entries)
        {
            if (!facets.TryGetProperty("tags", out var tagsFacet) || tagsFacet.ValueKind != JsonValueKind.Object) return;
            if (!tagsFacet.TryGetProperty("tags", out var tagArr) || tagArr.ValueKind != JsonValueKind.Array) return;

            var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tag in tagArr.EnumerateArray())
            {
                var k = tag.TryGetProperty("name", out var nm) ? nm.GetString() : null;
                if (string.IsNullOrEmpty(k)) continue;
                var v = tag.TryGetProperty("value", out var vv) ? vv.GetString() : null;
                meta[k] = v ?? string.Empty;
            }

            if (meta.Count > 0)
                entries.Add(new LineageEntry(table, "IMPORTED") { Metadata = meta });
        }

        /// <summary>Best-effort reverse of <c>OpenLineageExporter.MapTransformationType</c>.</summary>
        private static TransformationKind ReverseTransform(string? subtype) => subtype?.ToUpperInvariant() switch
        {
            "IDENTITY" => TransformationKind.PassThrough,
            "FUNCTION" => TransformationKind.FunctionCall,
            "CONDITIONAL" => TransformationKind.Conditional,
            "ARITHMETIC" => TransformationKind.Arithmetic,
            "AGGREGATE" => TransformationKind.Aggregation,
            "WINDOW" => TransformationKind.WindowFunction,
            "LITERAL" => TransformationKind.Literal,
            "SUBQUERY" => TransformationKind.Subquery,
            "CAST" => TransformationKind.Cast,
            "UNKNOWN" => TransformationKind.Unknown,
            null => TransformationKind.Unknown,
            _ => Enum.TryParse<TransformationKind>(subtype, true, out var k) ? k : TransformationKind.Unknown
        };
    }
}
