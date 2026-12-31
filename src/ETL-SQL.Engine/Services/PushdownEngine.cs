using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Dialects;
using ETL_SQL.Data;
using ETL_SQL.Engine.Engines;

namespace ETL_SQL.Engine.Services;

/// <summary>What happens to a query that may run in a database.</summary>
/// <param name="Connection">The connection of the query's first table.</param>
/// <param name="Query">The query for the database, or null if the engine runs it.</param>
/// <param name="KeptBy">The part that keeps the query in the engine, if it reads a database that takes queries.</param>
public readonly record struct PushdownPlan(string? Connection, CompiledSql? Query, string? KeptBy);

public class PushdownEngine(ILogger logger)
{
    private readonly ILogger _logger = logger;

    /// <summary>
    /// Translates a statement for a database, or refuses it with <see cref="NotSentException"/>. Every table has to be in
    /// <paramref name="connection"/>, and every part needs a form in that database with the same meaning (#535). If the
    /// translation depends on the types of the columns, the database is asked for them. They are read again for each
    /// statement, because they can change at any time.
    /// </summary>
    internal static async Task<CompiledSql> TranslateAsync(Statement statement, IDatabaseSource database, string? connection, IExecutionContext context)
    {
        var tables = new Dictionary<string, Dictionary<string, SqlKind>>(StringComparer.Ordinal);
        SqlKind? KindOf(string table, string column) =>
            !tables.TryGetValue(table, out var columns) ? SqlKind.Unknown : columns.TryGetValue(column, out var kind) ? kind : null;

        while (true)
        {
            List<string> unread;
            try
            {
                return context.CompileQuery(statement, database.SqlDialect, connection, KindOf);
            }
            catch (NotSentException refused) when (refused.UnreadTables.Any(table => !tables.ContainsKey(table)))
            {
                unread = [.. refused.UnreadTables.Where(table => !tables.ContainsKey(table))];
            }
            foreach (var table in unread) tables[table] = await ReadColumnsAsync(table, database, context);
        }
    }

    /// <summary>Asks for no rows, only for the columns.</summary>
    private static async Task<Dictionary<string, SqlKind>> ReadColumnsAsync(string table, IDatabaseSource database, IExecutionContext context)
    {
        var kinds = new Dictionary<string, SqlKind>(StringComparer.OrdinalIgnoreCase);
        await foreach (var batch in database.ExecuteRawSql($"SELECT * FROM {table} WHERE 1 = 0", null, context.CancellationToken))
            for (var i = 0; i < batch.ColumnNames.Count; i++) kinds[batch.ColumnNames[i]] = QueryCompiler.KindOfColumn(batch.Schema.TypeAt(i));
        return kinds;
    }

    /// <summary>The statement for the database, or null if the engine has to run it. The log says which part the database does not have.</summary>
    internal static async Task<CompiledSql?> TryTranslateAsync(Statement statement, IDatabaseSource database, string? connection, IExecutionContext context)
    {
        try
        {
            return await TranslateAsync(statement, database, connection, context);
        }
        catch (NotSentException refused)
        {
            context.Logger.Debug("The engine runs the statement on {ConnName}. This part is not sent to the database: {Part}", connection ?? database.ConnectorType, refused.Part);
            return null;
        }
    }

    /// <summary>Decides whether the database runs the query, and translates it.</summary>
    public async Task<PushdownPlan> PlanAsync(SelectStatement stmt, IExecutionContext context)
    {
        var connection = stmt.FromTable?.ConnectionName;
        if (connection == null || !context.IsSqlPushdown(connection)
            || !context.Connections.TryGetValue(connection, out var source) || source is not IDatabaseSource database) return new(connection, null, null);

        // A CTE could read tables of other connections.
        var keptBy = HasSubqueries(stmt) ? "A subquery" : stmt.Ctes is { Count: > 0 } ? "WITH" : null;
        if (keptBy == null)
        {
            try
            {
                return new(connection, await TranslateAsync(stmt, database, connection, context), null);
            }
            catch (NotSentException refused)
            {
                keptBy = refused.Part;
            }
        }
        _logger.Debug("The engine runs the query on {ConnName}. This part is not sent to the database: {Part}", connection, keptBy);
        return new(connection, null, keptBy);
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

    public async Task<DataTable> ExecutePushdown(CompiledSql compiled, string connectionName, IExecutionContext context)
    {
        _logger.Debug("Pushing down SELECT to remote connection: {ConnName}", connectionName);
        var conn = (IDatabaseSource)context.Connections[connectionName];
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

    /// <param name="compiled">The query for the database.</param>
    /// <param name="stmt">The query of the script, for the place of an error.</param>
    /// <param name="connectionName">The connection.</param>
    /// <param name="context">The run.</param>
    /// <param name="intoTarget">The table that the rows are written to. Repeated column names are then refused.</param>
    public async IAsyncEnumerable<DataTable> ExecuteStreamingPushdown(
        CompiledSql compiled, SelectStatement stmt, string connectionName, IExecutionContext context, string? intoTarget = null)
    {
        _logger.Debug("[SELECT] Pushing down query (possibly paged) to remote: {ConnName}", connectionName);
        var conn = (IDatabaseSource)context.Connections[connectionName];
        await foreach (var batch in conn.ExecuteRawSql(compiled.Sql, compiled.Parameters.Values, context.CancellationToken)
            .WithCancellation(context.CancellationToken))
        {
            if (intoTarget != null) QueryMetadataHelper.RequireUnique(batch.ColumnNames, intoTarget, stmt);
            yield return batch.WithUniqueColumnNames();
        }
    }
}

