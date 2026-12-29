using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;

public sealed record WatermarkConfig(
    string Column,
    string Key,
    string? InitialValue,
    bool Inclusive,
    string StateKey,
    int OutputOrdinal = -1,
    string OutputName = "");

/// <summary>
/// Manages declarative incremental watermarks on SELECT queries (WITH (WATERMARK = 'column', ...)).
/// Handles state retrieval, WHERE filter predicate injection, and high-water mark tracking and persistence.
/// </summary>
public static class WatermarkManager
{
    public static bool HasWatermark(TableReference tableRef)
    {
        if (tableRef == null || tableRef.Options == null) return false;
        return tableRef.Options.ContainsKey("WATERMARK");
    }

    /// <summary>MERGE, UPDATE and DELETE read a table without a query, so a WATERMARK there had no effect (#443).</summary>
    public static void Refuse(string statement, params IEnumerable<TableReference?> tables)
    {
        // COMPAT_BREAK: 0.24 — it was ignored, and every row was used.
        if (tables.Any(table => table != null && HasWatermark(table)))
            throw new ExecutionException(
                $"{statement} can't use a WATERMARK on a table. Use it in a query, such as USING (SELECT ... FROM source WITH (WATERMARK = 'id')) AS s.");
    }

    /// <summary>
    /// The watermark of a query, or null if it has none. A query that could move the watermark past rows that it does not
    /// load, or that could never move it, is an error (#443).
    /// </summary>
    public static async Task<WatermarkConfig?> ReadConfigAsync(SelectStatement query, IExecutionContext context)
    {
        // COMPAT_BREAK: 0.24 — WATERMARK on a joined table was ignored (#443).
        if (query.Joins != null && query.Joins.Exists(join => HasWatermark(join.Table)))
            throw new ExecutionException("WATERMARK works only on the first table of a FROM clause, not on a joined table.");
        if (query.FromTable == null || !HasWatermark(query.FromTable)) return null;

        var table = query.FromTable;
        var column = WrittenName(table.Options["WATERMARK"])
            ?? throw new SyntaxException("WITH (WATERMARK = ...) needs a column name that is written in the script, not a variable or an expression.");
        var key = await ReadOptionAsync(table, "KEY", context);
        var initial = await ReadOptionAsync(table, "INITIAL", context);
        if (initial == null && table.Options.ContainsKey("INITIAL"))
            throw new ExecutionException("The INITIAL value of a WATERMARK is NULL.");

        var inclusive = await ReadFlagAsync(table, "INCLUSIVE", context)
            ?? !(await ReadFlagAsync(table, "STRICT", context) ?? true);

        var tableKey = !string.IsNullOrEmpty(table.FullyQualifiedName) ? table.FullyQualifiedName : table.TableName;
        // COMPAT_BREAK: 0.25
        if (table.Options.ContainsKey("KEY") && string.IsNullOrWhiteSpace(key))
            throw new ExecutionException("A WATERMARK KEY cannot be empty. Omit KEY to use the default.");
        var stateKey = key ?? $"{tableKey}:{column}";
        if (context is Evaluator evaluator)
            evaluator.RegisterWatermark(stateKey, tableKey, column);
        var (ordinal, name) = FindOutput(query, column);
        RequireLowestRowsFirst(query, column);
        return new WatermarkConfig(column, key ?? stateKey, initial, inclusive, stateKey, ordinal, name);
    }

    /// <summary>The output column that holds the watermark. The ordinal is -1 if only the name is known, after a <c>*</c>.</summary>
    private static (int Ordinal, string Name) FindOutput(SelectStatement query, string column)
    {
        var afterStar = false;
        for (var i = 0; i < query.Columns.Count; i++)
        {
            var item = query.Columns[i];
            switch (item.Expression)
            {
                case StarExpression star:
                    afterStar = true;
                    if (star.Pattern != null || !IsFirstTable(query, star.Qualifier)
                        || star.Exclude.Contains(column, StringComparer.OrdinalIgnoreCase)
                        || star.Replace.Exists(r => Same(r.Column, column))) break;
                    var renamed = star.Rename.Find(r => Same(r.Column, column)).NewName;
                    return (-1, renamed ?? column);
                case IdentifierExpression { Name: var star } when star == "*" || star.EndsWith(".*", StringComparison.Ordinal):
                    afterStar = true;
                    if (!IsFirstTable(query, star.Length > 2 ? star[..^2] : null)) break;
                    return (-1, column);
                case IdentifierExpression id when IsWatermark(query, id, column):
                    if (!afterStar) return (i, item.Alias ?? column);
                    return (-1, item.Alias ?? column);
                // The highest value of each group is a watermark too.
                case FunctionCallExpression { Window: null, Arguments: [IdentifierExpression inner] } max
                    when Same(max.FunctionName, "MAX") && IsWatermark(query, inner, column) && (!afterStar || item.Alias != null):
                    return (afterStar ? -1 : i, item.Alias ?? column);
            }
        }
        // COMPAT_BREAK: 0.24 — another output column with that name was used, or the watermark never moved (#443).
        throw new ExecutionException(
            $"The WATERMARK column '{column}' must be in the select list, as the column itself, as MAX({column}) or through *.");
    }

    // With TOP or LIMIT, rows that are not returned must be newer than the watermark, or no later run loads them.
    private static void RequireLowestRowsFirst(SelectStatement query, string column)
    {
        if (query.TopCount == null && query.LimitCount == null && query.Offset == null && query.Sample == null) return;
        if (query.Offset == null && query.Sample == null
            && query.OrderBy is [{ Descending: false, Expression: IdentifierExpression first }, ..] && IsWatermark(query, first, column))
            return;
        throw new ExecutionException(
            $"A query with a WATERMARK and TOP or LIMIT needs ORDER BY {column}. It can't have OFFSET or a sample. Other rows would never be loaded.");
    }

    private static bool IsWatermark(SelectStatement query, IdentifierExpression id, string column)
    {
        var dot = id.Name.LastIndexOf('.');
        return Same(id.Name[(dot + 1)..], column) && IsFirstTable(query, dot < 0 ? null : id.Name[..dot]);
    }

    private static bool IsFirstTable(SelectStatement query, string? qualifier) =>
        qualifier == null || Same(qualifier, query.FromTable.Alias) || Same(qualifier, query.FromTable.TableName)
        || Same(qualifier, query.FromTable.FullyQualifiedName);

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    // The name becomes part of the SQL that a database runs, so it can't come from data. INITIAL is sent as a parameter.
    private static string? WrittenName(Expression expression)
    {
        var name = expression switch
        {
            LiteralExpression { Type: TokenType.STRING_LITERAL } literal => literal.Value?.ToString(),
            IdentifierExpression id => id.Name,
            _ => null
        };
        return string.IsNullOrWhiteSpace(name) || name.StartsWith('@') ? null : name;
    }

    private static async Task<string?> ReadOptionAsync(TableReference table, string option, IExecutionContext context)
    {
        if (!table.Options.TryGetValue(option, out var expression)) return null;
        // A bare word is a name. A variable or an expression has a value.
        if (expression is IdentifierExpression { Name: var name } && !name.StartsWith('@')) return name;
        if (expression is LiteralExpression { Value: not null } literal && literal.Type != TokenType.NULL) return literal.Value.ToString();
        var value = await context.EvaluateOperand(expression, new Row());
        return value is null or DBNull ? null : FormatWatermarkValue(value);
    }

    private static async Task<bool?> ReadFlagAsync(TableReference table, string option, IExecutionContext context)
    {
        if (!table.Options.ContainsKey(option)) return null;
        return (await ReadOptionAsync(table, option, context))?.ToUpperInvariant() switch
        {
            "TRUE" or "1" or "ON" => true,
            "FALSE" or "0" or "OFF" => false,
            var other => throw new ExecutionException($"The {option} option of a WATERMARK is TRUE or FALSE, not '{other ?? "NULL"}'.")
        };
    }

    /// <summary>The watermarks that wait for the end of the script, to give to <see cref="Restore"/>.</summary>
    public static Dictionary<string, string> Save(IExecutionContext context) =>
        context.PendingJobStateUpdates.Where(state => context.WatermarkKeys.Contains(state.Key))
            .ToDictionary(state => state.Key, state => state.Value, context.PendingJobStateUpdates.Comparer);

    /// <summary>Puts the watermarks back, because the rows that moved them did not stay. Other job state is not changed.</summary>
    public static void Restore(IExecutionContext context, Dictionary<string, string> saved)
    {
        foreach (var key in context.WatermarkKeys)
        {
            if (saved.TryGetValue(key, out var value)) context.PendingJobStateUpdates[key] = value;
            else context.PendingJobStateUpdates.Remove(key);
        }
    }

    public static async Task<string?> GetCurrentWatermarkAsync(WatermarkConfig config, IExecutionContext context,
        TableReference? table = null)
    {
        var value = await ReadCurrentAsync(config, context);
        // COMPAT_BREAK: 0.25 — validate the bound before a mixed-type comparison can silently exclude every row.
        if (value != null && table is { ConnectionName: null, DatabaseName: null, SchemaName: null }
            && (context.LocalSources.TryGetValue(table.TableName, out var source)
                || context.Connections.TryGetValue(table.TableName, out source))
            && source is InMemoryDataSource memory && memory.Schema.TryGetValue(config.Column, out var column))
        {
            try
            {
                TypeConverter.Cast(value, column.DataType);
            }
            catch (ExecutionException)
            {
                throw new ExecutionException($"The WATERMARK for '{config.Column}' must convert to {column.DataType}. Check the saved state or INITIAL.");
            }
        }
        return value;
    }

    private static async Task<string?> ReadCurrentAsync(WatermarkConfig config, IExecutionContext context)
    {
        JobStateAccess.Require(context);

        // 1. Check in-flight pending updates from earlier statements in this session
        if (context.PendingJobStateUpdates.TryGetValue(config.StateKey, out var pendingVal))
            return pendingVal;

        // 2. Check in-memory session state from committed runs in this session
        if (context.SessionJobState != null && context.SessionJobState.TryGetValue(config.StateKey, out var sessionVal))
            return sessionVal;

        // 3. Check the dispatch snapshot (a hosted run), the persistent store, or local state
        if (context.JobId.IsAssigned && context.ServiceProvider.GetService(typeof(IAssignedJobState)) is IAssignedJobState assigned)
        {
            if (assigned.TryGet(config.StateKey, out var snapshotVal) && !string.IsNullOrEmpty(snapshotVal)) return snapshotVal;
        }
        else if (context.JobId.IsAssigned)
        {
            var store = context.ServiceProvider.GetService(typeof(IJobHistoryStore)) as IJobHistoryStore;
            if (store != null)
            {
                var val = await store.GetJobStateAsync(context.JobId, config.StateKey);
                if (!string.IsNullOrEmpty(val)) return val;
            }
        }
        else
        {
            var localVal = LocalJobState.Read(context, config.StateKey);
            if (localVal != null) return localVal;
        }

        // 3. Fallback to INITIAL value
        return config.InitialValue;
    }

    public static SelectStatement InjectWatermarkFilter(SelectStatement stmt, WatermarkConfig config, string? currentWatermark)
    {
        if (currentWatermark == null) return stmt;

        var colExpr = new IdentifierExpression(config.Column);
        var op = config.Inclusive ? TokenType.GREATER_EQUALS : TokenType.GREATER_THAN;

        Expression valExpr;
        if (decimal.TryParse(currentWatermark, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            valExpr = new LiteralExpression(currentWatermark, TokenType.NUMBER);
        else
            valExpr = new LiteralExpression(currentWatermark, TokenType.STRING_LITERAL);

        var watermarkPredicate = new BinaryExpression(colExpr, op, valExpr);

        var newWhere = stmt.WhereClause != null
            ? new BinaryExpression(stmt.WhereClause, TokenType.AND, watermarkPredicate)
            : watermarkPredicate;

        return stmt with { WhereClause = newWhere };
    }

    public static IAsyncEnumerable<DataTable> TrackWatermarkStream(
        IAsyncEnumerable<DataTable> stream,
        WatermarkConfig config,
        IExecutionContext context,
        ILogger logger)
    {
        return TrackWatermarkStreamCore(stream, config, context, logger);
    }

    private static async IAsyncEnumerable<DataTable> TrackWatermarkStreamCore(
        IAsyncEnumerable<DataTable> stream,
        WatermarkConfig config,
        IExecutionContext context,
        ILogger logger)
    {
        object? maxVal = null;
        long rowCount = 0;

        await foreach (var batch in stream)
        {
            if (batch.Rows.Count > 0)
            {
                var ordinal = config.OutputOrdinal >= 0
                    ? config.OutputOrdinal
                    : batch.ColumnNames.FindIndex(name => Same(name, config.OutputName) || Same(name[(name.LastIndexOf('.') + 1)..], config.OutputName));
                if (ordinal < 0 || ordinal >= batch.ColumnNames.Count)
                    throw new ExecutionException($"The WATERMARK column '{config.OutputName}' is not in the result of the query.");
                foreach (var row in batch.Rows)
                {
                    rowCount++;
                    var cellVal = row[ordinal];

                    if (cellVal != null && cellVal != DBNull.Value)
                    {
                        if (maxVal == null || CompareWatermarkValues(cellVal, maxVal) > 0)
                        {
                            maxVal = cellVal;
                        }
                    }
                }
            }
            yield return batch;
        }

        if (maxVal != null)
        {
            string formattedVal = FormatWatermarkValue(maxVal);
            context.WatermarkKeys.Add(config.StateKey);
            context.PendingJobStateUpdates[config.StateKey] = formattedVal;
            logger.Debug($"[WATERMARK] Updated watermark '{config.StateKey}' to '{formattedVal}' ({rowCount} rows processed).");
        }
    }

    public static int CompareWatermarkValues(object a, object b)
    {
        if (a is not string && a.GetType() == b.GetType() && a is IComparable same) return same.CompareTo(b);
        if (TryToNumber(a, out var numberA) && TryToNumber(b, out var numberB)) return numberA.CompareTo(numberB);
        if (EvaluationUtils.TryToDateTime(a, out var parsedA) && EvaluationUtils.TryToDateTime(b, out var parsedB))
            return parsedA.CompareTo(parsedB);
        return string.Compare(a.ToString(), b.ToString(), StringComparison.Ordinal);
    }

    private static bool TryToNumber(object value, out decimal number) => decimal.TryParse(
        Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out number);

    /// <summary>The text of a watermark. It has every digit of the value and does not depend on the language of the host (#443).</summary>
    public static string FormatWatermarkValue(object val) => val switch
    {
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss." + Fraction(dt.Ticks), CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss." + Fraction(dto.Ticks) + " zzz", CultureInfo.InvariantCulture),
        byte[] => throw new ExecutionException("A WATERMARK column can't be binary.."),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => val.ToString() ?? ""
    };

    // Three digits if they are enough: a DATETIME of SQL Server does not accept a text with more.
    private static string Fraction(long ticks) => ticks % TimeSpan.TicksPerMillisecond == 0 ? "fff" : "fffffff";
}
