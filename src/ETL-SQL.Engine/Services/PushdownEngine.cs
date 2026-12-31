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

    /// <summary>
    /// Why the database can't run the statement, or null if it can. Every table has to be in <paramref name="connection"/>,
    /// and every part needs a form in that database with the same meaning (#535).
    /// </summary>
    internal static string? WhyNotSent(Statement statement, IDatabaseSource database, string? connection, IExecutionContext context)
    {
        try
        {
            context.CompileQuery(statement, database.SqlDialect, connection);
            return null;
        }
        catch (NotSentException refused)
        {
            return refused.Part;
        }
    }

    /// <summary>Whether the database can run the statement. The log says which part it does not have.</summary>
    internal static bool CanSend(Statement statement, IDatabaseSource database, string? connection, IExecutionContext context)
    {
        if (WhyNotSent(statement, database, connection, context) is not { } part) return true;
        context.Logger.Debug("The engine runs the statement on {ConnName}. This part is not sent to the database: {Part}", connection ?? database.ConnectorType, part);
        return false;
    }

    public bool IsPushdownPossible(SelectStatement stmt, IExecutionContext context, out string? connectionName) =>
        IsPushdownPossible(stmt, context, out connectionName, out _);

    /// <param name="stmt">The query.</param>
    /// <param name="context">The run.</param>
    /// <param name="connectionName">The connection of the query's first table.</param>
    /// <param name="keptBy">The part that keeps the query in the engine, if it reads a database that takes queries.</param>
    public bool IsPushdownPossible(SelectStatement stmt, IExecutionContext context, out string? connectionName, out string? keptBy)
    {
        keptBy = null;
        connectionName = stmt.FromTable?.ConnectionName;
        if (connectionName == null || !context.IsSqlPushdown(connectionName)
            || !context.Connections.TryGetValue(connectionName, out var source) || source is not IDatabaseSource database) return false;

        keptBy = HasSubqueries(stmt) ? "A subquery"
            // A CTE could read tables of other connections.
            : stmt.Ctes is { Count: > 0 } ? "WITH"
            : WhyNotSent(stmt, database, connectionName, context);
        if (keptBy == null) return true;
        _logger.Debug("The engine runs the query on {ConnName}. This part is not sent to the database: {Part}", connectionName, keptBy);
        return false;
    }

    private bool HasSubqueries(SelectStatement stmt)
    {
        var analyzer = new SubqueryAnalyzer();
        return stmt.Columns.Any(c => HasSubqueries(c.Expression, analyzer)) || HasSubqueries(stmt.WhereClause, analyzer)
            || HasSubqueries(stmt.HavingClause, analyzer) || stmt.Joins?.Any(join => HasSubqueries(join.Condition, analyzer)) == true;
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
        var compiled = context.CompileQuery(stmt, conn.SqlDialect);
        var pushdownBatches = conn.ExecuteRawSql(compiled.Sql, compiled.Parameters.Values, context.CancellationToken);

        var result = new DataTable();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool isFirst = true;
        long totalRows = 0;
        bool capped = false;

        await foreach (var databaseBatch in pushdownBatches.WithCancellation(context.CancellationToken))
        {
            var batch = databaseBatch.WithUniqueColumnNames();
            if (result.ColumnNames.Count == 0) result.SetColumnsOf(batch);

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
        var compiled = context.CompileQuery(stmt, conn.SqlDialect);
        await foreach (var batch in conn.ExecuteRawSql(compiled.Sql, compiled.Parameters.Values, context.CancellationToken)
            .WithCancellation(context.CancellationToken))
        {
            if (intoTarget != null) QueryMetadataHelper.RequireUnique(batch.ColumnNames, intoTarget, stmt);
            yield return batch.WithUniqueColumnNames();
        }
    }
}

