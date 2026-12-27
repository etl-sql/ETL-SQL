using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Engines;

namespace ETL_SQL.Engine.Services;

public class PushdownEngine(ILogger logger)
{
    private readonly ILogger _logger = logger;

    private static readonly HashSet<string> LocalOnlyFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "FILE_EXISTS", "DIRECTORY_EXISTS", "DIRECTORY_SIZE", "DIRECTORY_FILE_COUNT", "FILE_LIST", "ARCHIVE_LIST", "EXCEL_SHEET_LIST", "DIRECTORY", "FILE_HASH", "FILE_SIZE", "FILE_MODIFIED",
        "FILE_LINE_COUNT", "FILE_CREATED", "FILE_ACCESSED", "FILE_READONLY", "REMOTE_FILE_LIST", "REMOTE_FILE_EXISTS", "REMOTE_DIRECTORY_EXISTS", "REMOTE_FILE_SIZE", "REMOTE_FILE_MODIFIED",
        "PATH_COMBINE", "PATH_FILENAME", "PATH_FILENAME_NO_EXT", "PATH_EXTENSION", "PATH_CHANGE_EXTENSION", "PATH_DIRECTORY", "PATH_ROOT", "PATH_IS_ABSOLUTE",
        "GET_JOB_STATE", "SET_JOB_STATE", "ENV", "CONNECTION_PROPERTY",
        "ERROR_NUMBER", "ERROR_MESSAGE", "ERROR_SEVERITY", "ERROR_STATE", "ERROR_LINE",
        "APPEND_TO_LIST", "ADD_TO_LIST", "REMOVE_FROM_LIST", "SORT_LIST",
        "GET_TAGS", "GET_TAG_VALUE", "HAS_TAG",
        "CLEAN_TEXT", "STANDARDIZE",
        "CONVERT", "TRY_CONVERT",
        "QUOTIENT", "RANDOM", "RANDOM_INT", "RANDOM_DECIMAL"
    };

    /// <summary>Functions that one database does not have. The engine then runs the query (#403).</summary>
    private static readonly Dictionary<string, HashSet<string>> UnsupportedFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SQLITE"] = new(StringComparer.OrdinalIgnoreCase) { "TRY_CAST", "CONVERT", "TRY_CONVERT" },
        ["MSSQL"] = new(StringComparer.OrdinalIgnoreCase) { "MEDIAN", "TRUNCATE" },
        ["POSTGRES"] = new(StringComparer.OrdinalIgnoreCase) { "MEDIAN", "TRUNCATE", "DATETRUNC", "LISTAGG" },
        ["MYSQL"] = new(StringComparer.OrdinalIgnoreCase) { "MEDIAN", "DATETRUNC", "LISTAGG" },
        ["ORACLE"] = new(StringComparer.OrdinalIgnoreCase) { "TRUNCATE", "DATETRUNC", "POW" },
        ["SNOWFLAKE"] = new(StringComparer.OrdinalIgnoreCase) { "DATETRUNC" },
    };

    /// <summary>
    /// Whether the database lacks a function that the query uses, so that the engine has to run the query. Several of these
    /// take a date part first. Sent anyway, the part reads as a column name: column "year" does not exist (#594).
    /// </summary>
    internal static bool LacksFunction(Statement query, string dialect) =>
        ContainsLocalOnlyEngineFunctions(query, call => LacksFunction(call, dialect));

    private static bool LacksFunction(FunctionCallExpression call, string dialect)
    {
        var name = call.FunctionName.ToUpperInvariant();
        if (UnsupportedFunctions.TryGetValue(dialect, out var unsupported) && unsupported.Contains(name)) return true;

        var part = call.Arguments.FirstOrDefault() is IdentifierExpression identifier ? identifier.Name.ToUpperInvariant() : null;
        return (name, dialect.ToUpperInvariant()) switch
        {
            // SQL Server counts these from the session's first day of the week and has other names for a quarter.
            ("DATEPART" or "DATENAME", "MSSQL") => part is null or "WEEK" or "WK" or "WW" or "WEEKDAY" or "DW" or "W" or "DOY"
                || name == "DATENAME" && part is "QUARTER" or "QQ" or "Q",
            ("DATEADD" or "DATEDIFF", "MSSQL") => part is null,
            // MySQL has its own DATEDIFF, with two dates.
            ("DATEDIFF", "MYSQL") => call.Arguments.Count != 2,
            // The database has these, with the part as text.
            ("DATE_PART" or "DATE_TRUNC", "POSTGRES") => part != null,
            ("DATEADD" or "DATEDIFF" or "DATE_PART" or "DATE_TRUNC", "SNOWFLAKE") => false,
            // BigQuery takes the part last.
            ("DATE_TRUNC", "BIGQUERY") => false,
            ("DATEPART" or "DATENAME" or "DATEADD" or "DATEDIFF" or "DATE_PART" or "DATE_TRUNC" or "DATETRUNC", _) => true,
            _ => false,
        };
    }

    private static bool ContainsLocalOnlyEngineFunctions(Expression? expr, Func<FunctionCallExpression, bool>? extra = null)
    {
        if (expr == null) return false;

        if (expr is FunctionCallExpression f)
        {
            if (LocalOnlyFunctions.Contains(f.FunctionName) || (extra != null && extra(f))) return true;
            if (f.Arguments.Any(a => ContainsLocalOnlyEngineFunctions(a, extra))) return true;
            if (f.Filter != null && ContainsLocalOnlyEngineFunctions(f.Filter, extra)) return true;
        }
        else if (expr is BinaryExpression bin)
        {
            return ContainsLocalOnlyEngineFunctions(bin.Left, extra) || ContainsLocalOnlyEngineFunctions(bin.Right, extra);
        }
        else if (expr is CaseExpression c)
        {
            if (c.InputExpression != null && ContainsLocalOnlyEngineFunctions(c.InputExpression, extra)) return true;
            if (c.WhenClauses.Any(w => ContainsLocalOnlyEngineFunctions(w.Condition, extra) || ContainsLocalOnlyEngineFunctions(w.Result, extra))) return true;
            if (c.ElseResult != null && ContainsLocalOnlyEngineFunctions(c.ElseResult, extra)) return true;
        }
        else if (expr is InExpression inExp)
        {
            if (ContainsLocalOnlyEngineFunctions(inExp.Left, extra)) return true;
            if (inExp.Right != null && ContainsLocalOnlyEngineFunctions(inExp.Right, extra)) return true;
            if (inExp.Subquery != null && ContainsLocalOnlyEngineFunctions(inExp.Subquery, extra)) return true;
        }
        else if (expr is BetweenExpression bet)
        {
            return ContainsLocalOnlyEngineFunctions(bet.Left, extra) ||
                   ContainsLocalOnlyEngineFunctions(bet.Start, extra) ||
                   ContainsLocalOnlyEngineFunctions(bet.End, extra);
        }
        else if (expr is LikeExpression like)
        {
            return ContainsLocalOnlyEngineFunctions(like.Left, extra) ||
                   ContainsLocalOnlyEngineFunctions(like.Pattern, extra) ||
                   (like.EscapeChar != null && ContainsLocalOnlyEngineFunctions(like.EscapeChar, extra));
        }
        else if (expr is ExistsExpression ex)
        {
            return ContainsLocalOnlyEngineFunctions(ex.Subquery, extra);
        }
        else if (expr is UnaryExpression un)
        {
            return ContainsLocalOnlyEngineFunctions(un.Expression, extra);
        }
        else if (expr is IsNullExpression nullExpr)
        {
            return ContainsLocalOnlyEngineFunctions(nullExpr.Expression, extra);
        }
        else if (expr is IsDistinctFromExpression idf)
        {
            return ContainsLocalOnlyEngineFunctions(idf.Left, extra) || ContainsLocalOnlyEngineFunctions(idf.Right, extra);
        }
        else if (expr is ListExpression list)
        {
            return list.Items.Any(i => ContainsLocalOnlyEngineFunctions(i, extra));
        }
        else if (expr is SubqueryExpression sub)
        {
            return ContainsLocalOnlyEngineFunctions(sub.Query, extra);
        }
        else if (expr is AtTimeZoneExpression tz)
        {
            return ContainsLocalOnlyEngineFunctions(tz.Left, extra) || ContainsLocalOnlyEngineFunctions(tz.TimeZone, extra);
        }
        else if (expr is MemberAccessExpression ma)
        {
            return ContainsLocalOnlyEngineFunctions(ma.Expression, extra);
        }

        return false;
    }

    private static bool ContainsLocalOnlyEngineFunctions(Statement? stmt, Func<FunctionCallExpression, bool>? extra = null)
    {
        if (stmt == null) return false;
        if (stmt is SelectStatement sel)
        {
            if (sel.Columns.Any(c => ContainsLocalOnlyEngineFunctions(c.Expression, extra))) return true;
            if (ContainsLocalOnlyEngineFunctions(sel.WhereClause, extra)) return true;
            if (sel.GroupBy != null && sel.GroupBy.Any(g => ContainsLocalOnlyEngineFunctions(g, extra))) return true;
            if (ContainsLocalOnlyEngineFunctions(sel.HavingClause, extra)) return true;
            if (sel.OrderBy != null && sel.OrderBy.Any(o => ContainsLocalOnlyEngineFunctions(o.Expression, extra))) return true;
            if (ContainsLocalOnlyEngineFunctions(sel.LimitCount, extra)) return true;
            if (ContainsLocalOnlyEngineFunctions(sel.Offset, extra)) return true;
            if (ContainsLocalOnlyEngineFunctions(sel.TopCount, extra)) return true;
            if (ContainsLocalOnlyEngineFunctions(sel.QualifyClause, extra)) return true;

            if (sel.Joins != null)
            {
                foreach (var join in sel.Joins)
                {
                    if (ContainsLocalOnlyEngineFunctions(join.Condition, extra)) return true;
                    if (join.Table?.Subquery != null && ContainsLocalOnlyEngineFunctions(join.Table.Subquery, extra)) return true;
                }
            }
        }
        else if (stmt is SetOperationStatement setOp)
        {
            return ContainsLocalOnlyEngineFunctions(setOp.Left, extra) || ContainsLocalOnlyEngineFunctions(setOp.Right, extra);
        }
        return false;
    }

    public bool IsPushdownPossible(SelectStatement stmt, IExecutionContext context, out string? connectionName)
    {
        connectionName = null;
        if (stmt.FromTable == null || stmt.FromTable.ConnectionName == null) return false;
        if (stmt.GroupingSet != null) return false;

        connectionName = stmt.FromTable.ConnectionName;
        var targetConn = connectionName;
        bool allSameConn = (stmt.Joins == null || stmt.Joins.Count == 0) ||
                           stmt.Joins.All(j => (j.Table.ConnectionName ?? j.Table.TableName).Equals(targetConn, StringComparison.OrdinalIgnoreCase));

        if (!allSameConn) return false;
        if (!context.IsSqlPushdown(connectionName)) return false;

        // Check for window functions and subqueries which must be handled locally
        var aggregateEngine = new AggregateEngine(context, _logger);
        var windowEngine = new WindowEngine(context, aggregateEngine);
        var subqueryAnalyzer = new SubqueryAnalyzer();

        bool hasSubqueries = stmt.Columns.Any(c => HasSubqueries(c.Expression, subqueryAnalyzer)) ||
                             HasSubqueries(stmt.WhereClause, subqueryAnalyzer) ||
                             HasSubqueries(stmt.HavingClause, subqueryAnalyzer) ||
                             (stmt.Joins != null && stmt.Joins.Any(j => HasSubqueries(j.Condition, subqueryAnalyzer)));

        bool hasWindowFunctions = stmt.Columns.Any(c => windowEngine.IsWindowFunction(c.Expression));

        if (hasSubqueries || hasWindowFunctions) return false;

        if (ContainsLocalOnlyEngineFunctions(stmt)) return false;

        // Verify compilation
        try
        {
            if (context.Connections.TryGetValue(connectionName, out var ds) && ds is IDatabaseSource db)
            {
                if (LacksFunction(stmt, db.Dialect)) return false;
                context.CompileQuery(stmt, db.Dialect);
            }
            else
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        return true;
    }

    private bool HasSubqueries(Expression? expr, SubqueryAnalyzer analyzer)
    {
        if (expr == null) return false;
        if (expr is SubqueryExpression) return true;
        if (expr is ExistsExpression) return true;
        if (expr is InExpression inExp && inExp.Right is SubqueryExpression) return true;

        // Check nested expressions
        if (expr is BinaryExpression bin) return HasSubqueries(bin.Left, analyzer) || HasSubqueries(bin.Right, analyzer);
        if (expr is FunctionCallExpression f) return f.Arguments.Any(a => HasSubqueries(a, analyzer)) || HasSubqueries(f.Filter, analyzer);
        if (expr is CaseExpression c) return c.WhenClauses.Any(w => HasSubqueries(w.Condition, analyzer) || HasSubqueries(w.Result, analyzer)) || HasSubqueries(c.ElseResult, analyzer);

        return false;
    }

    public async Task<DataTable> ExecutePushdown(SelectStatement stmt, string connectionName, IExecutionContext context)
    {
        _logger.Debug("Pushing down SELECT to remote connection: {ConnName}", connectionName);
        var conn = (IDatabaseSource)context.Connections[connectionName];
        var compiled = context.CompileQuery(stmt, conn.Dialect);
        var pushdownBatches = conn.ExecuteRawSql(compiled.Sql, compiled.Parameters.Values, context.CancellationToken);

        var result = new DataTable();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool isFirst = true;
        long totalRows = 0;
        bool capped = false;

        await foreach (var databaseBatch in pushdownBatches.WithCancellation(context.CancellationToken))
        {
            var batch = databaseBatch.WithUniqueColumnNames();
            if (result.ColumnNames.Count == 0) result.SetColumns(batch.ColumnNames);

            DataTable? displayBatch = null;
            if (!context.RedirectOutput)
            {
                displayBatch = new DataTable();
                displayBatch.SetColumns(batch.ColumnNames);
            }

            bool shouldStop = false;
            foreach (var r in batch.Rows)
            {
                if (result.Rows.Count < context.MaxLastResultRows)
                {
                    totalRows++;
                    await result.AddRowAsync(r);
                    if (displayBatch != null) await displayBatch.AddRowAsync(r);
                }
                else if (!context.RedirectOutput)
                {
                    if (!capped)
                    {
                        capped = true;
                        result.IsCapped = true;
                        _logger.Debug("[SELECT] Result buffer reached {MaxLastResultRows} rows. Stopping consumption to prevent memory exhaustion.", context.MaxLastResultRows);
                    }
                    shouldStop = true;
                    break;
                }
                else
                {
                    totalRows++;
                    if (!capped)
                    {
                        capped = true;
                        result.IsCapped = true;
                    }
                }
            }

            if (!context.RedirectOutput && displayBatch != null && displayBatch.Rows.Count > 0)
            {
                ResultFormatter.PrintBatch(displayBatch, isFirst);
                isFirst = false;
            }

            if (shouldStop) break;
        }

        sw.Stop();
        result.ExecutionTimeMs = sw.ElapsedMilliseconds;
        result.TotalRowsMatched = (int)Math.Min(totalRows, int.MaxValue);
        context.Telemetry.RowsProcessed += totalRows;
        return result;
    }

    /// <param name="intoTarget">The table that the rows are written to. Repeated column names are then refused.</param>
    public async IAsyncEnumerable<DataTable> ExecuteStreamingPushdown(
        SelectStatement stmt, string connectionName, IExecutionContext context, string? intoTarget = null)
    {
        _logger.Debug("[SELECT] Pushing down query (possibly paged) to remote: {ConnName}", connectionName);
        var conn = (IDatabaseSource)context.Connections[connectionName];
        var compiled = context.CompileQuery(stmt, conn.Dialect);
        await foreach (var batch in conn.ExecuteRawSql(compiled.Sql, compiled.Parameters.Values, context.CancellationToken)
            .WithCancellation(context.CancellationToken))
        {
            if (intoTarget != null) QueryMetadataHelper.RequireUnique(batch.ColumnNames, intoTarget, stmt);
            yield return batch.WithUniqueColumnNames();
        }
    }
}

