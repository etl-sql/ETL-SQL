using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the EXEC statement for dynamic SQL execution, either locally or on a remote connection.
/// </summary>
public class ExecStatementHandler : IStatementHandler
{
    public Type SupportedStatementType => typeof(ExecStatement);
    /// <summary>Executes the dynamic SQL statement, handling both local and remote execution paths.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (ExecStatement)statement;

        var sqlObj = await context.EvaluateValue(stmt.SqlExpression, new Row());
        if (sqlObj == null) return;
        string sql = sqlObj.ToString() ?? "";

        if (stmt.ConnectionName != null)
        {
            var connNameObj = await context.EvaluateValue(stmt.ConnectionName, new Row());
            string connName = connNameObj?.ToString() ?? "";

            if (context.Connections.TryGetValue(connName, out var source) && source is IDatabaseSource db)
            {
                var parameters = new List<object?>();
                foreach (var paramExpr in stmt.Parameters)
                {
                    var value = await context.EvaluateValue(paramExpr, new Row());
                    parameters.Add(db is INativeParameterBinding binding ? binding.ToNativeParameter(value) : value);
                }

                context.Log($"Executing remote SQL on {connName}...");
                if (context.IsWhatIf)
                {
                    context.Log($"WHAT IF: Would execute remote SQL on {connName}:\n{sql}", ConsoleColor.Yellow);
                    return;
                }

                await NativeTransaction.JoinAsync(context, db, connName, sql);

                context.LastResultSets.Clear();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var batches = db.ExecuteRawSql(sql, parameters, context.CancellationToken);

                var results = new List<DataTable>();
                await foreach (var batch in batches.WithCancellation(context.CancellationToken))
                {
                    results.Add(batch);
                }

                sw.Stop();
                if (results.Count > 0)
                {
                    // One entry per rowset, not per batch: a rowset over 10,000 rows arrives in
                    // several batches, which @@RESULTSETS counted as separate result sets and
                    // LastResult cut to the final batch.
                    var resultSets = await GroupByResultSet(results);
                    context.LastResult = resultSets[^1];
                    context.LastResultSets.Clear();
                    context.LastResultSets.AddRange(resultSets);

                    foreach (var rs in context.LastResultSets)
                    {
                        rs.ExecutionTimeMs = sw.ElapsedMilliseconds / context.LastResultSets.Count;
                        rs.TotalRowsMatched = rs.Rows.Count;
                    }

                    if (stmt.IntoTable != null)
                    {
                        // The last result-producing rowset, as in an EXECUTE block; it used to load
                        // every rowset under the first one's columns.
                        var captured = ResultCapture.Select(resultSets, stmt.IntoTable.TableName,
                            message => context.Log(message, ConsoleColor.Yellow));
                        await LoadIntoTable(stmt.IntoTable, [captured], context);
                    }
                }
            }
            else
            {
                throw new System.Exception($"Connection '{connName}' not found or does not support remote execution.");
            }
        }
        else
        {
            var parser = new Parser(new Lexer(sql).Tokenize(), sql);
            var script = parser.Parse();
            // A nested level: at depth 0 Evaluate starts a new run, re-capturing the execution
            // policy and resetting the file-operation budget and results mid-script.
            var resultBefore = context.LastResult;
            using (context.EnterRecursiveScope())
                await context.Evaluate(script);

            if (stmt.IntoTable != null)
            {
                if (context.IsWhatIf)
                {
                    context.Log($"WHAT IF: Would load EXEC result into {stmt.IntoTable.TableName}.", ConsoleColor.Yellow);
                    return;
                }

                // The local form used to ignore INTO: the result was printed and the table never loaded.
                var result = context.LastResult;
                if (result == null || ReferenceEquals(result, resultBefore))
                    throw new ExecutionException($"EXEC ... INTO {stmt.IntoTable.TableName} at Line {stmt.Line}: the SQL returned no result set to load.");
                await LoadIntoTable(stmt.IntoTable, [result], context);
            }
        }
    }

    private static async Task<List<DataTable>> GroupByResultSet(List<DataTable> batches)
    {
        if (batches.Select(b => b.ResultSetIndex).Distinct().Count() == batches.Count) return batches;
        var grouped = new List<DataTable>();
        foreach (var group in batches.GroupBy(b => b.ResultSetIndex))
        {
            var first = group.First();
            var resultSet = new DataTable { ResultSetIndex = first.ResultSetIndex, RowsAffected = first.RowsAffected };
            resultSet.SetColumns(first.ColumnNames);
            foreach (var batch in group)
                foreach (var row in batch.Rows)
                    await resultSet.AddRowAsync(row);
            grouped.Add(resultSet);
        }
        return grouped;
    }

    internal static async Task LoadIntoTable(TableReference target, List<DataTable> results, IExecutionContext context)
    {
        if (context.IsWhatIf)
            return;

        string tableName = target.TableName;

        if (tableName.StartsWith("#") && !context.Connections.ContainsKey(tableName))
        {
            var firstBatch = results.FirstOrDefault();
            if (firstBatch != null)
            {
                var mem = new InMemoryDataSource();
                mem.Validator = context as IDataValidator;
                mem.ExecutionContext = context;
                mem.MaxInMemoryBatches = context.MaxInMemoryBatches;

                var columns = firstBatch.ColumnNames.Select(c => new ColumnDefinition(c, "ANY", false));
                mem.SetSchema(columns);
                context.Connections[tableName] = mem;
            }
        }

        if (context.Connections.TryGetValue(tableName, out var targetSource))
        {
            await targetSource.TruncateAsync();

            async IAsyncEnumerable<DataTable> GetBatches()
            {
                foreach (var b in results) yield return b;
                await Task.CompletedTask;
            }

            await targetSource.WriteBatches(GetBatches(), append: false, cancellationToken: context.CancellationToken);
            int totalRows = results.Sum(r => r.Rows.Count);
            context.Log($"Loaded {totalRows} rows into {tableName}.");
        }
        else
        {
            throw new System.Exception($"Target table '{tableName}' not found for INTO clause.");
        }
    }
}
