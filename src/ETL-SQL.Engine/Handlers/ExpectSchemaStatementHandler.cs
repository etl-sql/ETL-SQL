using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles EXPECT SCHEMA statements.
/// Compares the declared column manifest against the actual schema of a #temp table or
/// named connection, raising an ExecutionException (or logging a warning) on drift.
/// </summary>
public class ExpectSchemaStatementHandler : IStatementHandler
{
    private readonly ILogger _logger;
    public Type SupportedStatementType => typeof(ExpectSchemaStatement);

    public ExpectSchemaStatementHandler(ILogger logger) => _logger = logger;

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (ExpectSchemaStatement)statement;

        _logger.Debug($"EXPECT SCHEMA checking '{stmt.Target}'");

        List<ExpectedSchemaColumn> expectedColumns;
        if (stmt.SchemaPath != null)
        {
            var cleanPath = stmt.SchemaPath.Trim('\'', '"');
            var resolvedPath = context.ResolvePath(cleanPath);
            resolvedPath = new FileSystemPolicyAuthorizer(context.SecurityService)
                .Authorize(context, resolvedPath, FileSystemAccessKind.Read, validateFileType: false)
                .CanonicalPath;
            if (!File.Exists(resolvedPath))
            {
                throw new ExecutionException($"EXPECT SCHEMA: JSON specification file not found at '{resolvedPath}'.");
            }

            try
            {
                expectedColumns = new List<ExpectedSchemaColumn>();
                using var stream = File.OpenRead(resolvedPath);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.TryGetProperty("schema", out var schemaProp) && schemaProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var colElem in schemaProp.EnumerateArray())
                    {
                        string colName = colElem.GetProperty("column_name").GetString() ?? "";
                        string typeFamily = colElem.GetProperty("type_family").GetString() ?? "VARCHAR";

                        string dataType = typeFamily;
                        if (colElem.TryGetProperty("max_length", out var maxLenProp) && maxLenProp.ValueKind == JsonValueKind.Number)
                        {
                            dataType += $"({maxLenProp.GetInt32()})";
                        }
                        else if (colElem.TryGetProperty("precision", out var precProp) && precProp.ValueKind == JsonValueKind.Number)
                        {
                            int precision = precProp.GetInt32();
                            int scale = colElem.TryGetProperty("scale", out var scaleProp) && scaleProp.ValueKind == JsonValueKind.Number ? scaleProp.GetInt32() : 0;
                            dataType += $"({precision},{scale})";
                        }

                        bool nullable = colElem.TryGetProperty("nullable", out var nullProp) && nullProp.ValueKind == JsonValueKind.True;

                        expectedColumns.Add(new ExpectedSchemaColumn
                        {
                            ColumnName = colName,
                            DataType = dataType,
                            NotNull = !nullable
                        });
                    }
                }
                else
                {
                    throw new ExecutionException($"EXPECT SCHEMA: JSON specification file at '{resolvedPath}' does not contain a valid 'schema' array.");
                }
            }
            catch (Exception ex) when (ex is not ExecutionException)
            {
                throw new ExecutionException($"EXPECT SCHEMA: Failed to parse JSON specification file at '{resolvedPath}': {ex.Message}");
            }
        }
        else
        {
            expectedColumns = stmt.Columns ?? new List<ExpectedSchemaColumn>();
        }

        // Resolve the actual schema from the data source
        Dictionary<string, string> actual = await GetActualSchemaAsync(stmt.Target, context);

        // Build a diff
        var issues = new List<string>();

        foreach (var expected in expectedColumns)
        {
            if (!actual.TryGetValue(expected.ColumnName, out var actualType))
            {
                issues.Add($"  MISSING   : {expected.ColumnName} (expected {expected.DataType})");
            }
            else if (actualType != "UNKNOWN" &&
                     !SameTypeFamily(expected.DataType, actualType))
            {
                issues.Add($"  TYPE DRIFT: {expected.ColumnName} — expected {NormalizeBase(expected.DataType)}, found {NormalizeBase(actualType)}");
            }
        }

        // COMPAT_BREAK: 0.24 — NOT NULL was read and then ignored (#442).
        var notNull = expectedColumns.Where(c => c.NotNull && actual.ContainsKey(c.ColumnName)).Select(c => c.ColumnName).ToList();
        foreach (var column in await FindColumnsWithNullAsync(context.Connections[stmt.Target], notNull, context))
            issues.Add($"  NULL VALUE: {column} (expected NOT NULL)");

        if (issues.Count == 0)
        {
            _logger.Debug($"EXPECT SCHEMA '{stmt.Target}' passed — no drift detected.");
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Schema drift on '{stmt.Target}':");
        foreach (var issue in issues) sb.AppendLine(issue);
        var message = sb.ToString().TrimEnd();

        if (stmt.WarnOnDrift)
        {
            _logger.Warning(message);
        }
        else
        {
            _logger.Error(message);
            throw new ExecutionException(message);
        }
    }

    // ── Schema retrieval ────────────────────────────────────────────────────

    private static async Task<Dictionary<string, string>> GetActualSchemaAsync(
        string target, IExecutionContext context)
    {
        if (!context.Connections.TryGetValue(target, out var ds))
            throw new ExecutionException($"EXPECT SCHEMA: target '{target}' not found. Declare it with CREATE TABLE or CREATE CONNECTION before using EXPECT SCHEMA.");

        // InMemoryDataSource (#temp tables and in-memory connections) carries full type info
        if (ds is InMemoryDataSource mem)
        {
            return mem.Schema.ToDictionary(
                kvp => kvp.Key,
                kvp => kvp.Value.DataType ?? "VARCHAR",
                StringComparer.OrdinalIgnoreCase);
        }
        if (ds is AppendOnlyColumnDataSource columnar)
        {
            return columnar.LogicalSchema.ToDictionary(
                kvp => kvp.Key,
                kvp => kvp.Value.DataType ?? "VARCHAR",
                StringComparer.OrdinalIgnoreCase);
        }

        // For all other connectors: read the first batch to discover column names.
        // Type info is not reliably available across all connectors, so types are marked UNKNOWN
        // and only column presence is checked.
        var schema = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var batch in ds.ReadBatches(1))
        {
            foreach (var col in batch.ColumnNames)
                schema[col] = "UNKNOWN";
            break;
        }
        return schema;
    }

    /// <summary>The columns that have a NULL in a row. A declaration that only allows NULL is not a problem.</summary>
    private static async Task<List<string>> FindColumnsWithNullAsync(
        IDataSource source, List<string> columns, IExecutionContext context)
    {
        var found = new List<string>();
        var left = new List<string>(columns);
        if (left.Count == 0) return found;

        await foreach (var batch in source.ReadBatches(context.EffectiveBatchSize).WithCancellation(context.CancellationToken))
        {
            for (var i = left.Count - 1; i >= 0; i--)
            {
                var column = left[i];
                if (!batch.Rows.Exists(row => row[column] is null or DBNull)) continue;
                found.Add(column);
                left.RemoveAt(i);
            }
            if (left.Count == 0) break;
        }
        return columns.Where(found.Contains).ToList();
    }

    // ── Type family comparison ───────────────────────────────────────────────

    private static bool SameTypeFamily(string expected, string actual) =>
        GetFamily(expected).Equals(GetFamily(actual), StringComparison.OrdinalIgnoreCase);

    // The catalog knows the other names of a type. A type without a family is only equal to itself (#442).
    private static string GetFamily(string rawType)
    {
        var name = TypeCatalog.Find(rawType)?.Name ?? NormalizeBase(rawType).Trim().ToUpperInvariant();
        return name switch
        {
            "TINYINT" or "SMALLINT" or "BIGINT" => "INT",
            "REAL" or "FLOAT" or "SMALLMONEY" => "DECIMAL",
            "DATETIME" or "DATETIMEOFFSET" => "DATE",
            "CLOB" => "VARCHAR",
            "IMAGE" => "VARBINARY",
            _ => name
        };
    }

    // Strip length/precision: "VARCHAR(50)" → "VARCHAR", "DECIMAL(18,2)" → "DECIMAL"
    private static string NormalizeBase(string dataType) =>
        dataType.Contains('(') ? dataType[..dataType.IndexOf('(')] : dataType;
}
