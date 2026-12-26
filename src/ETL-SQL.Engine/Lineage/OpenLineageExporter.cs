using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using ETL_SQL.Engine.Handlers;

namespace ETL_SQL.Engine.Lineage
{
    /// <summary>
    /// Serializes ETL-SQL lineage data to the OpenLineage RunEvent format (Linux Foundation standard).
    /// Supports file (.jsonl append) and HTTP endpoint export modes.
    /// </summary>
    public static class OpenLineageExporter
    {
        private static readonly HttpClient _http = PolicyBoundHttp.CreateClient();

        public static Task ExportToFileAsync(
            ILineageTracker tracker,
            string sessionId,
            string? scriptName,
            string filePath,
            ILogger logger,
            CancellationToken ct = default)
        {
            return ExportToFileAsync(tracker, sessionId, scriptName, filePath, "etl-sql", logger, ct);
        }

        public static async Task ExportToFileAsync(
            ILineageTracker tracker,
            string sessionId,
            string? scriptName,
            string filePath,
            string jobNamespace,
            ILogger logger,
            CancellationToken ct = default)
        {
            try
            {
                var json = BuildRunEvent(tracker, sessionId, scriptName, jobNamespace, null);
                var dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                await File.AppendAllTextAsync(filePath, json + "\n", ct);
                logger.Info("OpenLineage event appended to: {Path}", filePath);
            }
            catch (Exception ex)
            {
                logger.Warning("OpenLineage file export failed: {Message}", ex.Message);
            }
        }

        public static async Task ExportToFileAsync(
            ILineageTracker tracker,
            string sessionId,
            string? scriptName,
            string filePath,
            string jobNamespace,
            IReadOnlyDictionary<string, string> connectionNamespaces,
            ILogger logger,
            CancellationToken ct = default)
        {
            try
            {
                var json = BuildRunEvent(tracker, sessionId, scriptName, jobNamespace, connectionNamespaces);
                var dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                await File.AppendAllTextAsync(filePath, json + "\n", ct);
                logger.Info("OpenLineage event appended to: {Path}", filePath);
            }
            catch (Exception ex)
            {
                logger.Warning("OpenLineage file export failed: {Message}", ex.Message);
            }
        }

        public static Task ExportToHttpAsync(
            ILineageTracker tracker,
            string sessionId,
            string? scriptName,
            string endpoint,
            ILogger logger,
            CancellationToken ct = default)
        {
            return ExportToHttpAsync(tracker, sessionId, scriptName, endpoint, "etl-sql", logger, ct);
        }

        public static async Task ExportToHttpAsync(
            ILineageTracker tracker,
            string sessionId,
            string? scriptName,
            string endpoint,
            string jobNamespace,
            ILogger logger,
            CancellationToken ct = default)
        {
            try
            {
                var json = BuildRunEvent(tracker, sessionId, scriptName, jobNamespace, null);
                var content = new StringContent(json, Encoding.UTF8, "application/json");
                var response = await _http.PostAsync(endpoint, content, ct);
                if (!response.IsSuccessStatusCode)
                    logger.Warning("OpenLineage HTTP export returned {Status}: {Endpoint}", (int)response.StatusCode, endpoint);
            }
            catch (Exception ex)
            {
                logger.Warning("OpenLineage HTTP export failed: {Message}", ex.Message);
            }
        }

        public static async Task ExportToHttpAsync(
            ILineageTracker tracker,
            string sessionId,
            string? scriptName,
            string endpoint,
            string jobNamespace,
            IReadOnlyDictionary<string, string> connectionNamespaces,
            ILogger logger,
            CancellationToken ct = default)
        {
            try
            {
                var json = BuildRunEvent(tracker, sessionId, scriptName, jobNamespace, connectionNamespaces);
                var content = new StringContent(json, Encoding.UTF8, "application/json");
                var response = await _http.PostAsync(endpoint, content, ct);
                if (!response.IsSuccessStatusCode)
                    logger.Warning("OpenLineage HTTP export returned {Status}: {Endpoint}", (int)response.StatusCode, endpoint);
            }
            catch (Exception ex)
            {
                logger.Warning("OpenLineage HTTP export failed: {Message}", ex.Message);
            }
        }

        /// <summary>
        /// Builds an OpenLineage RunEvent JSON string from the current lineage tracker state.
        /// The result is a single-line JSON object suitable for .jsonl files.
        /// </summary>
        public static string BuildRunEvent(
            ILineageTracker tracker,
            string sessionId,
            string? scriptName,
            string jobNamespace = "etl-sql",
            IReadOnlyDictionary<string, string>? connectionNamespaces = null)
        {
            var entries = tracker.GetFullLineage()
                .Where(e => !(e.TargetTable == "VARIABLE" && e.Operation is "DECLARE" or "FOR_LOOP" or "FOREACH_LOOP"))
                .ToList();
            var now = DateTime.UtcNow.ToString("O");
            var runId = Guid.NewGuid().ToString();
            var jobName = scriptName ?? "etl-sql-script";

            (string ns, string name) Resolve(LineageEntry entry, string table, string? physical)
            {
                var alias = LineageName.AliasOf(table);
                if (entry.LineageNameOf(table) is { } lineageName)
                {
                    // The label is the name and the table, or only the name for a file.
                    var label = physical?.StartsWith(lineageName + ".", StringComparison.OrdinalIgnoreCase) == true ? physical : table;
                    label = label[(label.IndexOf('.') + 1)..];
                    if (tracker.NoSaveConnection && LineageTracker.WrittenWithProject(entry, table)) label = LineageTracker.WithoutProject(label);
                    return (LineageName.ToNamespace(lineageName), label);
                }

                if (LineageTracker.TryGetPhysicalFilePath(physical, out var path)) return ("file://", path);

                // The alias tells two databases of a script apart, which the type and the database do not.
                if (tracker.NoSaveConnection && alias != null && !(LineageTracker.WrittenWithProject(entry, table) && table.Split('.').Length == 3))
                {
                    string? bound = null;
                    bool known = (entry.BoundNamespaces ?? connectionNamespaces)?.TryGetValue(alias, out bound) == true || physical != null;
                    if (known && bound?.StartsWith("file://", StringComparison.OrdinalIgnoreCase) != true)
                    {
                        var hidden = tracker.NameInScript(entry, table);
                        return (LineageName.TryFromNamespace(bound, out _) ? bound! : LineageName.AliasNamespace(alias), hidden[(hidden.IndexOf('.') + 1)..]);
                    }
                }

                // Older persisted entries retain their physical label but no connector scheme.
                // Never attach a different live connection to an earlier observation.
                if (physical != null && entry.BoundNamespaces is { Count: 0 })
                {
                    return ("etl-sql://external", physical);
                }

                if (tracker.NoSaveConnection && entry.ProjectTables?.Contains(table, StringComparer.OrdinalIgnoreCase) == true)
                    return ("etl-sql://external", string.Join('.', table.Split('.')[^2..]));

                var resolved = ResolveNamespace(table, sessionId, entry.BoundNamespaces ?? connectionNamespaces);
                return tracker.NoSaveConnection ? WithoutPlace(resolved.ns, resolved.name) : resolved;
            }

            (string ns, string name) Source(LineageEntry entry, int index) =>
                Resolve(entry, entry.SourceTables[index], entry.SourceTablesPhysical.ElementAtOrDefault(index));

            // The formula of a column can name a table with its server or project. Quotes and spaces allow
            // many spellings, so a formula that may name a table is left out as a whole.
            string Formula(LineageEntry entry) =>
                entry.TransformationExpression is { } text && !(tracker.NoSaveConnection && LineageName.MayNameATable(text)) ? text : "";

            // Tells the importer that a name starts with a BigQuery project, which the "external" namespace does not say.
            string ProjectMark(LineageEntry entry, string table) =>
                !tracker.NoSaveConnection && entry.ProjectTables?.Contains(table, StringComparer.OrdinalIgnoreCase) == true ? ",\"etlSqlProject\":true" : "";

            // OpenLineage identifies a dataset by its namespace and name. Resolve each occurrence
            // before grouping so a later binding cannot change earlier inputs or column facets.
            var outputTables = entries.ToLookup(e => Resolve(e, e.TargetTable, e.TargetTablePhysical));
            var inputs = entries.SelectMany(e => e.SourceTables.Select((_, i) => Source(e, i)))
                .Distinct()
                .Where(dataset => !outputTables.Contains(dataset))
                .Select(dataset => $"{{\"namespace\":{JsonStr(dataset.ns)},\"name\":{JsonStr(dataset.name)}}}")
                .ToList();

            var outputs = new List<string>();
            foreach (var group in outputTables)
            {
                var (targetNs, targetName) = group.Key;
                var targetEntries = group.ToList();
                var colLineageJson = BuildColumnLineageFacet(targetEntries, Source, Formula, ProjectMark);
                var tagsJson = BuildTagsFacet(targetEntries);

                var facetParts = new List<string>();
                if (colLineageJson != null) facetParts.Add(colLineageJson);
                if (tagsJson != null) facetParts.Add(tagsJson);

                var facets = facetParts.Count > 0
                    ? $",\"facets\":{{{string.Join(",", facetParts)}}}"
                    : "";
                outputs.Add($"{{\"namespace\":{JsonStr(targetNs)},\"name\":{JsonStr(targetName)}{targetEntries.Select(e => ProjectMark(e, e.TargetTable)).Max()}{facets}}}");
            }

            var sb = new StringBuilder();
            sb.Append('{');
            sb.Append($"\"eventType\":\"COMPLETE\",");
            sb.Append($"\"eventTime\":{JsonStr(now)},");
            sb.Append($"\"producer\":\"https://etl-sql/openlineage\",");
            sb.Append($"\"schemaURL\":\"https://openlineage.io/spec/2-0-2/OpenLineage.json\",");
            sb.Append($"\"run\":{{");
            sb.Append($"\"runId\":{JsonStr(runId)},");
            sb.Append($"\"facets\":{{\"nominalTime\":{{");
            sb.Append($"\"_producer\":\"https://etl-sql/openlineage\",");
            sb.Append($"\"_schemaURL\":\"https://openlineage.io/spec/facets/1-0-0/NominalTimeRunFacet.json\",");
            sb.Append($"\"nominalStartTime\":{JsonStr(now)},");
            sb.Append($"\"nominalEndTime\":{JsonStr(now)}");
            sb.Append("}}},");
            sb.Append($"\"job\":{{\"namespace\":{JsonStr(jobNamespace)},\"name\":{JsonStr(jobName)}}},");
            sb.Append($"\"inputs\":[{string.Join(",", inputs)}],");
            sb.Append($"\"outputs\":[{string.Join(",", outputs)}]");
            sb.Append('}');
            return sb.ToString();
        }

        private static string? BuildColumnLineageFacet(
            List<LineageEntry> entries,
            Func<LineageEntry, int, (string ns, string name)> source,
            Func<LineageEntry, string> formula,
            Func<LineageEntry, string, string> projectMark)
        {
            var byCol = entries
                .Where(e => e.TargetColumn != null)
                .GroupBy(e => e.TargetColumn!, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!byCol.Any()) return null;

            var fieldParts = new List<string>();
            foreach (var colGroup in byCol)
            {
                var inputFields = new List<string>();
                foreach (var entry in colGroup)
                {
                    if (!entry.SourceTables.Any()) continue;
                    for (int i = 0; i < entry.SourceTables.Count; i++)
                    {
                        var srcNs = source(entry, i);
                        var srcCols = entry.SourceColumns.Any()
                            ? entry.SourceColumns
                            : new List<string> { colGroup.Key };

                        foreach (var srcCol in srcCols)
                        {
                            var (tType, tSubtype) = MapTransformationType(entry.TransformationKind);
                            var desc = formula(entry);
                            // OpenLineage's subtype vocabulary is smaller than ours and the mapping
                            // is many-to-one — StringOperation and FunctionCall both become
                            // FUNCTION, CaseExpression and Conditional both become CONDITIONAL — so
                            // a document read back through the standard field alone returns a
                            // different kind than it was written with. Carry the exact kind in an
                            // additional field: standard consumers ignore what they do not know,
                            // and our own import round-trips without loss.
                            var transformJson =
                                $"{{\"type\":{JsonStr(tType)},\"subtype\":{JsonStr(tSubtype)}," +
                                $"\"etlSqlKind\":{JsonStr(entry.TransformationKind.ToString())}," +
                                $"\"description\":{JsonStr(desc)},\"masking\":false}}";
                            inputFields.Add(
                                $"{{\"namespace\":{JsonStr(srcNs.ns)},\"name\":{JsonStr(srcNs.name)},\"field\":{JsonStr(srcCol)}{projectMark(entry, entry.SourceTables[i])},\"transformations\":[{transformJson}]}}");
                        }
                    }
                }

                if (inputFields.Any())
                    fieldParts.Add($"{JsonStr(colGroup.Key)}:{{\"inputFields\":[{string.Join(",", inputFields)}]}}");
            }

            if (!fieldParts.Any()) return null;

            return $"\"columnLineage\":{{" +
                   $"\"_producer\":\"https://etl-sql/openlineage\"," +
                   $"\"_schemaURL\":\"https://openlineage.io/spec/facets/1-0-0/ColumnLineageDatasetFacet.json\"," +
                   $"\"fields\":{{{string.Join(",", fieldParts)}}}}}";
        }

        private static string? BuildTagsFacet(List<LineageEntry> entries)
        {
            var allTags = entries
                .SelectMany(e => e.Metadata)
                .GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .SelectMany(g => g.DistinctBy(kv => kv.Value))
                .ToList();

            if (!allTags.Any()) return null;

            var tagItems = allTags.Select(kv =>
                $"{{\"name\":{JsonStr(kv.Key)},\"value\":{JsonStr(kv.Value)}}}");

            return $"\"tags\":{{" +
                   $"\"_producer\":\"https://etl-sql/openlineage\"," +
                   $"\"_schemaURL\":\"https://openlineage.io/spec/facets/1-0-0/TagsDatasetFacet.json\"," +
                   $"\"tags\":[{string.Join(",", tagItems)}]}}";
        }

        private static (string type, string subtype) MapTransformationType(TransformationKind kind)
            => kind switch
            {
                TransformationKind.PassThrough => ("DIRECT", "IDENTITY"),
                TransformationKind.Unknown => ("DIRECT", "UNKNOWN"),
                TransformationKind.FunctionCall => ("INDIRECT", "FUNCTION"),
                TransformationKind.CaseExpression => ("INDIRECT", "CONDITIONAL"),
                TransformationKind.Arithmetic => ("INDIRECT", "ARITHMETIC"),
                TransformationKind.StringOperation => ("INDIRECT", "FUNCTION"),
                TransformationKind.Aggregation => ("INDIRECT", "AGGREGATE"),
                TransformationKind.WindowFunction => ("INDIRECT", "WINDOW"),
                TransformationKind.Conditional => ("INDIRECT", "CONDITIONAL"),
                TransformationKind.Literal => ("INDIRECT", "LITERAL"),
                TransformationKind.Subquery => ("INDIRECT", "SUBQUERY"),
                TransformationKind.Cast => ("INDIRECT", "CAST"),
                _ => ("INDIRECT", kind.ToString().ToUpperInvariant())
            };

        internal static (string ns, string name) ResolveNamespace(
            string tableName,
            string sessionId,
            IReadOnlyDictionary<string, string>? connectionNamespaces = null)
        {
            if (tableName.StartsWith('#') || tableName.StartsWith('@'))
                return ($"etl-sql://session/{sessionId}", tableName);
            if (tableName.StartsWith("report:", StringComparison.OrdinalIgnoreCase))
            {
                var rName = tableName[7..];
                return ($"etl-sql://report/{rName}", rName);
            }
            if (tableName.StartsWith("dataset:", StringComparison.OrdinalIgnoreCase))
            {
                var dName = tableName[8..];
                return ($"etl-sql://dataset/{dName}", dName);
            }
            if (tableName.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                return ("file://", tableName[7..]);

            // External table: connectionAlias.schema.table or connectionAlias.table
            var dotIndex = tableName.IndexOf('.');
            if (dotIndex > 0 && connectionNamespaces != null)
            {
                var alias = tableName.Substring(0, dotIndex);
                if (connectionNamespaces.TryGetValue(alias, out var nsUri))
                {
                    return (nsUri, tableName.Substring(dotIndex + 1));
                }
            }
            return ("etl-sql://external", tableName);
        }

        /// <summary>A dataset without the server, the Snowflake account or the BigQuery project.</summary>
        private static (string ns, string name) WithoutPlace(string ns, string name)
        {
            int schemeEnd = ns.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd <= 0) return (ns, name);

            var parts = name.Split('.');
            switch (ns[..schemeEnd].ToLowerInvariant())
            {
                case "file":
                    return (ns, name);
                case "etl-sql":
                    // The type of a restored connection is not known. In alias.project.dataset.table, the project is left out.
                    return (ns, ns == "etl-sql://external" && parts.Length > 3 ? $"{parts[0]}.{parts[^2]}.{parts[^1]}" : name);
                case "bigquery" when parts.Length > 2:
                    name = $"{parts[^2]}.{parts[^1]}";
                    break;
            }
            int authority = schemeEnd + 3;
            int slash = ns.IndexOf('/', authority);
            return (ns[..authority] + (slash < 0 ? "/" : ns[slash..]), name);
        }

        /// <summary>
        /// The server and port of a HOST option, which can be a web address with a user, a password or a key. Empty when an
        /// '@' after the path makes it unclear which part is the server.
        /// </summary>
        private static string ServerOf(string host)
        {
            int scheme = host.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0) host = host[(scheme + 3)..];
            int end = host.IndexOfAny(['/', '?', '#']);
            if (end >= 0)
            {
                if (host.IndexOf('@', end) >= 0) return "";
                host = host[..end];
            }
            return host[(host.LastIndexOf('@') + 1)..];
        }

        private static readonly ConditionalWeakTable<IDataSource, string> Places = new();

        /// <summary>What tells two databases apart: the type, server and database. It can hold a server, so it is never shown.</summary>
        internal static string PlaceOf(IDataSource source) => Places.GetValue(source, s => LocationNamespace(s, noSaveConnection: false));

        /// <summary>The namespace of a connection: its lineage name, or else its type, server and database.</summary>
        public static string ResolveConnectionNamespace(string alias, IDataSource source, bool noSaveConnection = false) =>
            ConnectionDeclarations.LineageNameOf(source) is { } name ? LineageName.ToNamespace(name) : LocationNamespace(source, noSaveConnection);

        /// <summary>The type, server and database, also for a connection with a lineage name.</summary>
        internal static string LocationNamespace(IDataSource source, bool noSaveConnection)
        {
            var connectorType = source.ConnectorType?.ToUpperInvariant() ?? "";
            var options = source.Options;

            // Try to extract host, port, database from Options
            string host = "localhost";
            string? port = null;
            string? database = null;

            if (options != null)
            {
                if (options.TryGetValue("SERVER", out var sValue)) host = sValue;
                else if (options.TryGetValue("HOST", out var hValue)) host = hValue;

                if (options.TryGetValue("PORT", out var pValue)) port = pValue;

                if (options.TryGetValue("DATABASE", out var dValue)) database = dValue;
                else if (options.TryGetValue("DB", out var dbValue)) database = dbValue;
            }

            if (connectorType is "MSSQL" or "SQLSERVER" or "POSTGRES" or "NPSQL" or "MYSQL" or "MARIADB" or "ORACLE")
            {
                var location = source.GetLineageLocation();
                host = location.Server ?? host;
                database = location.Database ?? database;
                if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) host = host[4..];
            }

            host = ServerOf(host);
            if (LineageTracker.IsAddress(database)) database = null;

            int separator = host.LastIndexOfAny([':', ',']);
            if (separator > 0 && (host[separator] == ',' || host.IndexOf(':') == separator || host[separator - 1] == ']')
                && ushort.TryParse(host[(separator + 1)..], out _))
            {
                port ??= host[(separator + 1)..];
                host = host[..separator];
            }
            int instance = host.IndexOf('\\');
            if (instance >= 0) host = host[..instance];
            if (host.Contains(':') && !host.StartsWith('[')) host = $"[{host}]";

            string? portSuffix = string.IsNullOrEmpty(port) ? null : $":{port}";
            if (noSaveConnection)
            {
                host = "";
                portSuffix = "";
            }
            switch (connectorType)
            {
                case "MSSQL":
                case "SQLSERVER":
                    return $"mssql://{host}{portSuffix}/{database ?? "master"}";
                case "POSTGRES":
                case "NPSQL":
                    return $"postgresql://{host}{portSuffix ?? ":5432"}/{database ?? "postgres"}";
                case "MYSQL":
                case "MARIADB":
                    return $"mysql://{host}{portSuffix ?? ":3306"}/{database ?? "mysql"}";
                case "ORACLE":
                    string? serviceName = null;
                    options?.TryGetValue("SERVICE_NAME", out serviceName);
                    return $"oracle://{host}{portSuffix ?? ":1521"}/{serviceName ?? database ?? "ORCL"}";
                case "SNOWFLAKE":
                    string? account = null;
                    options?.TryGetValue("ACCOUNT", out account);
                    return $"snowflake://{(noSaveConnection ? "" : account ?? "unknown")}/{database ?? "unknown"}";
                case "BIGQUERY":
                    string? project = null;
                    options?.TryGetValue("PROJECT_ID", out project);
                    return $"bigquery://{(noSaveConnection ? "" : project ?? "unknown")}/{database ?? "unknown"}";
                case "FLATFILE":
                case "CSV":
                case "EXCEL":
                case "JSON":
                case "XML":
                case "PARQUET":
                case "AVRO":
                case "DIRECTORY":
                    return "file://";
                default:
                    // Fallback to connectorType://host/database or etl-sql://external
                    if (!string.IsNullOrEmpty(connectorType))
                    {
                        var scheme = connectorType.ToLowerInvariant();
                        return $"{scheme}://{host}{portSuffix}/{database ?? "default"}";
                    }
                    return "etl-sql://external";
            }
        }

        private static string JsonStr(string? s)
            => s == null ? "null" : JsonSerializer.Serialize(s);
    }
}
