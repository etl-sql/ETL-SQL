using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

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
        // PD-9 (#188): INTO a persistent SQLite table is refused before the native statement is sent.
        ETL_SQL.Engine.Services.SqliteExecutionProfile.EnsureIntoAllowed("EXEC", stmt.IntoTable, context);
        ETL_SQL.Engine.Services.DestinationReplacement.EnsureIntoAllowed(stmt.IntoTable, context);

        var sqlObj = ProtectionBoundary.ForCode(await context.EvaluateValue(stmt.SqlExpression, new Row()));
        if (sqlObj == null) return;
        string sql = sqlObj.ToString() ?? "";

        if (stmt.ConnectionName != null)
        {
            var connNameObj = await context.EvaluateOperand(stmt.ConnectionName, new Row());
            string connName = connNameObj?.ToString() ?? "";

            if (context.Connections.TryGetValue(connName, out var source) && source is IDatabaseSource db)
            {
                NativeCapture.Validate(stmt.IntoTables, source, context);
                var dialect = ParameterUtility.DialectOf(db.Dialect);
                bool hasNamed = stmt.NamedParameters.Count > 0;
                string displaySql = sql;
                string sqlToExecute = sql;
                var parameters = new List<object?>();
                if (hasNamed)
                {
                    var paramNames = stmt.NamedParameters.Select(p => p.Name).ToList();
                    sqlToExecute = ParameterUtility.ResolveNamedParameters(sqlToExecute, paramNames, dialect);
                    foreach (var namedParam in stmt.NamedParameters)
                    {
                        var value = ProtectionBoundary.ForNative(await context.EvaluateValue(namedParam.Value, new Row()));
                        parameters.Add(db is INativeParameterBinding binding ? binding.ToNativeParameter(value) : value);
                    }
                }
                else
                {
                    foreach (var paramExpr in stmt.Parameters)
                    {
                        var value = ProtectionBoundary.ForNative(await context.EvaluateValue(paramExpr, new Row()));
                        parameters.Add(db is INativeParameterBinding binding ? binding.ToNativeParameter(value) : value);
                    }
                }

                var resolvedOptions = await NativeBlockOptionResolver.ResolveAsync(
                    stmt.Options,
                    allowBareQuestionMark: !hasNamed,
                    context);

                string paramSummary = hasNamed
                    ? $" with parameters ({string.Join(", ", stmt.NamedParameters.Select(p => p.Name))})"
                    : "";

                context.Log($"Executing remote SQL on {connName}{paramSummary}...");
                if (context.IsWhatIf)
                {
                    if (stmt.IntoTable != null)
                        WriteOutcomeTracker.RecordDryRun(context, stmt.IntoTable, null, "dry-run row count not computed for EXEC INTO", stmt);
                    context.Log($"WHAT IF: Would execute remote SQL on {connName}{paramSummary}:\n{displaySql}", ConsoleColor.Yellow);
                    return;
                }

                await NativeTransaction.JoinAsync(context, db, connName, sqlToExecute);

                context.LastResultSets.Clear();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var results = await NativeBlockOptionResolver.ExecuteWithRetryAsync(
                    resolvedOptions.RetryCount,
                    connName,
                    context,
                    async markRowReceived =>
                    {
                        var attemptResults = new List<DataTable>();
                        var batches = MutationGuard.Statement(db, () => db.ExecuteRawSql(
                            sqlToExecute, parameters, resolvedOptions.RawOptions, context.CancellationToken));
                        await foreach (var batch in batches.WithCancellation(context.CancellationToken))
                        {
                            if (batch.Rows.Count > 0) markRowReceived();
                            attemptResults.Add(batch);
                        }
                        return attemptResults;
                    });

                sw.Stop();
                // @@ROWCOUNT: the rows loaded INTO the target, otherwise the rows the database changed.
                if (stmt.IntoTable == null && stmt.IntoTables.Count == 0) context.Telemetry.RowsProcessed += ResultCapture.AffectedRows(results);
                if (results.Count == 0 && stmt.IntoTables.Count > 0)
                    await NativeCapture.LoadAsync(stmt.IntoTables, results, context, stmt);
                if (results.Count > 0)
                {
                    // One entry per rowset, not per batch: a rowset over 10,000 rows arrives in
                    // several batches, which @@RESULTSETS counted as separate result sets and
                    // LastResult cut to the final batch.
                    var resultSets = await GroupByResultSet(results);
                    await NativeCapture.LoadAsync(stmt.IntoTables, resultSets, context, stmt);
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
                        await LoadIntoTable(stmt.IntoTable, [captured], context, stmt);
                        context.Telemetry.RowsProcessed += captured.Rows.Count;
                    }
                    ResultCapture.GiveUniqueNames(context);
                }
            }
            else
            {
                throw new System.Exception($"Connection '{connName}' not found or does not support remote execution.");
            }
        }
        else
        {
            // COMPAT_BREAK: 0.24.0 — positional values were left out without a message (#497).
            if (stmt.NamedParameters.Count > 0 || stmt.Parameters.Count > 0)
                throw new ExecutionException("WITH parameters on EXEC require an AT <connection> target. A local EXEC can use the variables of the script in its text.");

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
                    WriteOutcomeTracker.RecordDryRun(context, stmt.IntoTable, null, "dry-run row count not computed for EXEC INTO", stmt);
                    context.Log($"WHAT IF: Would load EXEC result into {stmt.IntoTable.TableName}.", ConsoleColor.Yellow);
                    return;
                }

                // The local form used to ignore INTO: the result was printed and the table never loaded.
                var result = context.LastResult;
                if (result == null || ReferenceEquals(result, resultBefore))
                    throw new ExecutionException($"EXEC ... INTO {stmt.IntoTable.TableName} at Line {stmt.Line}: the SQL returned no result set to load.");
                await LoadIntoTable(stmt.IntoTable, [result], context, stmt);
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
            var resultSet = new DataTable { ResultSetIndex = first.ResultSetIndex, RowsAffected = first.RowsAffected, IsRowCount = first.IsRowCount };
            resultSet.SetColumns(first.ColumnNames);
            foreach (var batch in group)
                foreach (var row in batch.Rows)
                    await resultSet.AddRowAsync(row);
            grouped.Add(resultSet);
        }
        return grouped;
    }

    internal static async Task LoadIntoTable(TableReference target, List<DataTable> results, IExecutionContext context, AstNode? statement = null)
    {
        if (context.IsWhatIf)
            return;

        string tableName = target.TableName;
        bool createdHere = false;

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
                createdHere = true;
            }
        }

        if (context.Connections.TryGetValue(tableName, out var targetSource))
        {
            async IAsyncEnumerable<DataTable> GetBatches()
            {
                foreach (var b in results) yield return b;
                await Task.CompletedTask;
            }

            int totalRows = results.Sum(r => r.Rows.Count);
            using var writeScope = WriteOutcomeTracker.BeginTargetWrite(context, target, targetSource, statement);
            try
            {
                await DestinationReplacement.ReplaceAsync(context, tableName, targetSource, createdHere, GetBatches(), context.CancellationToken);
                WriteOutcomeTracker.Complete(writeScope, totalRows, targetSource, context);
            }
            catch (Exception ex)
            {
                writeScope.Fail(totalRows, ex.Message);
                throw;
            }
            context.Log($"Loaded {totalRows} rows into {tableName}.");
        }
        else
        {
            throw new System.Exception($"Target table '{tableName}' not found for INTO clause.");
        }
    }
}
