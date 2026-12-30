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
/// Handles native SQL pushdown execution.
/// Captures raw SQL between BEGIN and END and executes it directly on the remote system.
/// </summary>
public class ExecutePushdownStatementHandler(ILogger logger) : IStatementHandler
{
    private readonly ILogger _logger = logger;
    public Type SupportedStatementType => typeof(ExecutePushdownStatement);


    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (ExecutePushdownStatement)statement;
        // PD-9 (#188): INTO a persistent SQLite table is refused before the native statement is sent.
        ETL_SQL.Engine.Services.SqliteExecutionProfile.EnsureIntoAllowed("EXECUTE", stmt.IntoTable, context);
        ETL_SQL.Engine.Services.DestinationReplacement.EnsureIntoAllowed(stmt.IntoTable, context);
        var evaluator = (Evaluator)context;

        if (string.IsNullOrWhiteSpace(stmt.SqlText))
        {
            _logger.WriteLine("Pushdown SQL text is empty, skipping execution.", ConsoleColor.Yellow);
            evaluator.LastResult = null;
            evaluator.LastResultSets.Clear();
            return;
        }

        var connectionNameObj = await context.EvaluateOperand(stmt.ConnectionName, new Row());
        string connectionName = connectionNameObj?.ToString() ?? throw new ExecutionException("Connection name evaluated to null.");

        if (!evaluator.Connections.TryGetValue(connectionName, out var dataSource))
            throw new ExecutionException($"Connection not found: {connectionName}");

        NativeCapture.Validate(stmt.IntoTables, dataSource, context);
        if (dataSource is IPortalAdminConnection adminConn)
        {
            if (stmt.IntoTables.Count > 0) throw new ExecutionException("Admin blocks do not support native result lists.");
            await ExecuteAdminBlockAsync(stmt, adminConn, connectionName, context);
            return;
        }

        if (dataSource is not IDatabaseSource databaseSource)
            throw new ExecutionException($"Connection '{connectionName}' does not support native SQL pushdown.");

        var dialect = ParameterUtility.DialectOf(databaseSource.Dialect);
        string sqlToExecute = stmt.SqlText;

        // Strip the ETL-SQL connection prefix where it qualifies a name in SQL code
        // (e.g. "FROM m.dbo.Employee" → "FROM dbo.Employee"): the remote database does not
        // know the connection alias. Strings, quoted identifiers and comments are left as written.
        var rewritten = ParameterUtility.StripQualifier(sqlToExecute, connectionName, dialect);
        if (rewritten != sqlToExecute)
        {
            _logger.Debug("Pushdown SQL prefix stripped for connection {ConnectionName}.\nOriginal: {Original}\nRewritten: {Rewritten}", connectionName, sqlToExecute, rewritten);
            sqlToExecute = rewritten;
        }

        string displaySql = sqlToExecute;
        bool hasNamed = stmt.NamedParameters.Count > 0;
        var parameters = new List<object?>();
        if (hasNamed)
        {
            var paramNames = stmt.NamedParameters.Select(p => p.Name).ToList();
            sqlToExecute = ParameterUtility.ResolveNamedParameters(sqlToExecute, paramNames, dialect);
            foreach (var namedParam in stmt.NamedParameters)
            {
                var value = ProtectionBoundary.ForNative(await context.EvaluateValue(namedParam.Value, new Row()));
                parameters.Add(databaseSource is INativeParameterBinding binding ? binding.ToNativeParameter(value) : value);
            }
        }
        else if (stmt.Parameters != null && stmt.Parameters.Count > 0)
        {
            foreach (var paramExpr in stmt.Parameters)
            {
                var value = ProtectionBoundary.ForNative(await context.EvaluateValue(paramExpr, new Row()));
                parameters.Add(databaseSource is INativeParameterBinding binding ? binding.ToNativeParameter(value) : value);
            }
        }

        var resolvedOptions = await NativeBlockOptionResolver.ResolveAsync(
            stmt.Options,
            allowBareQuestionMark: !hasNamed,
            context);

        string paramSummary = hasNamed
            ? $" with parameters ({string.Join(", ", stmt.NamedParameters.Select(p => p.Name))})"
            : "";

        _logger.WriteLine($"Pushing down native SQL to {connectionName}{paramSummary}...", ConsoleColor.Cyan);

        if (context.IsWhatIf)
        {
            _logger.WriteLine($"WHAT IF: Would execute native SQL on {connectionName}{paramSummary}:\n{displaySql}", ConsoleColor.Yellow);
            return;
        }

        await NativeTransaction.JoinAsync(context, databaseSource, connectionName, sqlToExecute);

        Dictionary<int, DataTable> resultMap;
        long affectedRows;
        try
        {
            (resultMap, affectedRows) = await NativeBlockOptionResolver.ExecuteWithRetryAsync(
                resolvedOptions.RetryCount,
                connectionName,
                context,
                async markRowReceived =>
                {
                    var attemptResults = new Dictionary<int, DataTable>();
                    long attemptAffected = 0;
                    var rawBatches = MutationGuard.Statement(databaseSource, () => databaseSource.ExecuteRawSql(
                        sqlToExecute, parameters, resolvedOptions.RawOptions, context.CancellationToken));
                    await foreach (var batch in rawBatches.WithCancellation(context.CancellationToken))
                    {
                        if (batch.Rows.Count > 0) markRowReceived();
                        attemptAffected = Math.Max(attemptAffected, ResultCapture.AffectedRows([batch]));
                        if (!attemptResults.TryGetValue(batch.ResultSetIndex, out var resultTable))
                        {
                            resultTable = new DataTable { ResultSetIndex = batch.ResultSetIndex, IsRowCount = batch.IsRowCount, RowsAffected = batch.RowsAffected };
                            resultTable.SetColumns(batch.ColumnNames);
                            attemptResults[batch.ResultSetIndex] = resultTable;
                        }

                        foreach (var row in batch.Rows)
                        {
                            await resultTable.AddRowAsync(row);
                        }
                    }
                    return (attemptResults, attemptAffected);
                });
        }
        // COMPAT_BREAK: 0.25
        catch (ExecutionException ex) when (dialect == SqlParameterDialect.Sqlite &&
            ex.GetType() == typeof(ExecutionException) && ex.Line == 0 && ex.Column == 0 &&
            stmt.Line > 0 && stmt.Column > 0)
        {
            throw new ExecutionException(ex.Message, ex, ex.StatementContext, stmt.Line, stmt.Column,
                ex.ErrorNumber, ex.Severity, ex.State)
            { TransientKind = ex.TransientKind };
        }

        // @@ROWCOUNT: with INTO, LoadIntoTable counts the rows it loads; without, the rows the
        // database changed.
        if (stmt.IntoTable == null && stmt.IntoTables.Count == 0) evaluator.Telemetry.RowsProcessed += affectedRows;

        var allResultSets = resultMap.Values.OrderBy(r => r.ResultSetIndex).ToList();
        await NativeCapture.LoadAsync(stmt.IntoTables, allResultSets, context, stmt);
        if (allResultSets.Count > 0)
        {
            evaluator.LastResult = allResultSets.Last();
            evaluator.LastResultSets.Clear();
            evaluator.LastResultSets.AddRange(allResultSets);

            if (stmt.IntoTable != null)
            {
                var lastResult = ResultCapture.Select(allResultSets, stmt.IntoTable.TableName,
                    message => _logger.WriteLine(message, ConsoleColor.Yellow));

                await LoadIntoTable(stmt.IntoTable, new List<DataTable> { lastResult }, evaluator, stmt);
                RecordLineage(stmt, new List<DataTable> { lastResult }, evaluator);
            }
            ResultCapture.GiveUniqueNames(evaluator);
        }
        else
        {
            evaluator.LastResult = null;
            evaluator.LastResultSets.Clear();
        }
    }

    private async Task ExecuteAdminBlockAsync(ExecutePushdownStatement stmt, IPortalAdminConnection adminConn, string connectionName, IExecutionContext context)
    {
        if (string.IsNullOrWhiteSpace(stmt.SqlText))
        {
            _logger.WriteLine("Admin block is empty, skipping.", ConsoleColor.Yellow);
            return;
        }

        Script parsed;
        try
        {
            var tokens = new Lexer(stmt.SqlText).Tokenize();
            parsed = new Parser(tokens, stmt.SqlText).Parse();
        }
        catch (Exception)
        {
            // Like the message below, this one does not quote text from the block.
            throw new ExecutionException(
                $"The block for '{connectionName}' could not be read, for example because a quote is not closed. None of it ran.",
                null, stmt.Line, stmt.Column);
        }

        // COMPAT_BREAK: 0.24 — a statement with a syntax error was left out, and the others ran (#418).
        // The parser's message can quote a password from the block, so only the place is given.
        if (parsed.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } error)
            throw new ExecutionException(
                $"The block for '{connectionName}' has a syntax error in line {error.Line}, column {error.Column} of the block. None of it ran.",
                null, stmt.Line, stmt.Column);

        context.Log($"Executing admin block on {connectionName}...");
        foreach (var innerStmt in parsed.Statements)
        {
            if (context.IsWhatIf)
            {
                // Read-only validating dry-run (see ExecuteRemoteBlockStatementHandler).
                var plan = await adminConn.PlanAdminStatementAsync(innerStmt, context, context.CancellationToken);
                _logger.WriteLine(
                    plan ?? $"WHAT IF: Would execute portal admin statement {innerStmt.GetType().Name} on {connectionName}",
                    ConsoleColor.Yellow);
                continue;
            }
            await adminConn.ExecuteAdminStatementAsync(innerStmt, context, context.CancellationToken);
        }
    }

    private async Task LoadIntoTable(TableReference target, List<DataTable> results, Evaluator context, AstNode? statement = null)
    {
        string tableName = target.TableName;
        bool createdHere = false;

        // If it's a temp table and doesn't exist, create it from the first batch's schema
        if (tableName.StartsWith("#") && !context.Connections.ContainsKey(tableName))
        {
            var firstBatch = results.FirstOrDefault();
            if (firstBatch != null)
            {
                var mem = new InMemoryDataSource();
                mem.Validator = context;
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

            _logger.WriteLine($"Loaded {totalRows} rows into {tableName}.", ConsoleColor.Green);
            context.Telemetry.RowsProcessed += totalRows;
        }
        else
        {
            throw new ExecutionException($"Target table '{tableName}' not found for INTO clause.");
        }
    }

    private void RecordLineage(ExecutePushdownStatement stmt, List<DataTable> results, Evaluator context)
    {
        if (stmt.IntoTable == null || results.Count == 0) return;

        string target = (stmt.IntoTable.ConnectionName != null ? stmt.IntoTable.ConnectionName + "." + stmt.IntoTable.TableName : stmt.IntoTable.TableName);
        var sources = stmt.GetSourceTables().ToList();
        var lastBatch = results.Last();

        // Record table-level lineage
        context.LineageTracker.Record(target, sources, "EXECUTE PUSHDOWN (ACTUAL)", line: stmt.Line, column: stmt.Column);

        // Record column-level lineage from the actual result set
        foreach (var colName in lastBatch.ColumnNames)
        {
            context.LineageTracker.Record(target, sources, "EXECUTE PUSHDOWN COLUMN (ACTUAL)", targetColumn: colName, line: stmt.Line, column: stmt.Column);
        }
    }
}

