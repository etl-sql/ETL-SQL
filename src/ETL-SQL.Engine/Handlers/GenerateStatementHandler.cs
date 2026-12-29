using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;
using ETL_SQL.Engine.Storage;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the GENERATE statement, producing mock data based on rules and writing it to a target table or variable.
/// </summary>
public class GenerateStatementHandler(ILogger logger) : IStatementHandler
{
    private readonly ILogger _logger = logger;

    public Type SupportedStatementType => typeof(GenerateStatement);

    /// <summary>Executes the GENERATE statement, creating the target data and writing it in batches.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (GenerateStatement)statement;
        _logger.Debug("Executing GENERATE for target {Target}", stmt.Target.TableName);

        // 1. Evaluate Row Count
        var rowCountObj = await context.EvaluationContext.EvaluateOperand(stmt.RowCount, new Row());
        if (rowCountObj == null || !NumberText.TryToWhole(rowCountObj, out int rowCount) || rowCount < 0)
        {
            throw new ExecutionException($"Invalid or negative row count for GENERATE: {TypeConverter.MessageText(rowCountObj)}");
        }

        if (context.MaxGenerateRows > 0 && rowCount > context.MaxGenerateRows)
        {
            throw new ExecutionException($"GENERATE row count {rowCount} exceeds the current limit of {context.MaxGenerateRows}. Use 'SET MAX_GENERATE_ROWS = {rowCount};' to override if allowed.");
        }

        // 2. Evaluate Seed from Options
        int? seed = null;
        if (stmt.Options != null && stmt.Options.TryGetValue("SEED", out var seedExpr))
        {
            var seedVal = await context.EvaluationContext.EvaluateOperand(seedExpr, new Row());
            seed = NumberText.TryToWhole(seedVal, out int s) ? s : throw new ExecutionException($"GENERATE: SEED must be a whole number, not '{TypeConverter.MessageText(seedVal)}'.");
        }

        // 3. Generate Data
        var generator = new DataGenerator(seed);
        var generatedRows = generator.GenerateRows(rowCount, stmt.Rules, length =>
            context.SecurityService.ValidateStringSize(length, context.MaxStringResultSize, context.AllowLargeStringResults, context.CurrentScriptPath));

        // 4. Resolve Target DataSource
        // For GENERATE, we always overwrite the target (like SELECT INTO)
        IDataSource destination;
        var createdHere = false;
        if (stmt.Target.TableName.StartsWith("@"))
        {
            // Ensure variable exists as a table if it doesn't already
            destination = new VariableDataSource(stmt.Target.TableName, context);
        }
        else
        {
            createdHere = !context.Connections.ContainsKey(stmt.Target.TableName);
            // Ensure temp table exists if it starts with #
            if (stmt.Target.TableName.StartsWith("#") && !context.Connections.ContainsKey(stmt.Target.TableName))
            {
                context.Connections[stmt.Target.TableName] = new InMemoryDataSource
                {
                    Validator = context as IDataValidator,
                    ExecutionContext = context,
                    MaxInMemoryBatches = context.MaxInMemoryBatches
                };
            }
            destination = await DestinationReplacement.ResolveTargetAsync(context, stmt.Target);
        }

        if (destination == null)
        {
            throw new ExecutionException($"Could not resolve target data source: {stmt.Target.TableName}");
        }

        // PD-9 (#188): a persistent SQLite destination is refused before it is emptied.
        ETL_SQL.Engine.Services.SqliteExecutionProfile.EnsureNotReplaced("GENERATE", stmt.Target, destination, context);

        // #234 C-5: a preview stops here, before the destination is emptied or written.
        if (await DestinationReplacement.StopForWhatIfAsync(context, stmt.Target.TableName, createdHere))
        {
            WriteOutcomeTracker.RecordDryRun(context, stmt.Target, rowCount, statement: stmt);
            _logger.WriteLine($"WHAT IF: Would replace {stmt.Target.TableName} with the generated rows.", ConsoleColor.Yellow);
            return;
        }

        // 5-6. Replace the target in batches (#234 C-1: a staged file destination keeps its old contents until the
        // whole result is written).
        var colNames = stmt.Rules.Select(r => r.ColumnName).ToList();
        int totalWritten = 0;

        async IAsyncEnumerable<DataTable> Batches()
        {
            var batch = new DataTable();
            batch.SetColumns(colNames);
            var yielded = false;
            foreach (var rowDict in generatedRows)
            {
                var row = batch.NewRow();
                foreach (var kvp in rowDict)
                {
                    row[kvp.Key] = kvp.Value;
                }
                await batch.AddRowAsync(row);
                totalWritten++;

                if (batch.Rows.Count >= context.EffectiveBatchSize)
                {
                    yield return batch;
                    yielded = true;
                    batch = new DataTable();
                    batch.SetColumns(colNames);
                }
            }

            // A staged replacement with no rows still publishes the columns.
            if (batch.Rows.Count > 0 || (!yielded && DestinationReplacement.IsStaged(destination)))
                yield return batch;
        }

        using var writeScope = WriteOutcomeTracker.BeginTargetWrite(context, stmt.Target, destination, stmt);
        try
        {
            await DestinationReplacement.ReplaceAsync(context, stmt.Target.TableName, destination, createdHere, Batches(), context.CancellationToken);
            WriteOutcomeTracker.Complete(writeScope, totalWritten, destination, context);
        }
        catch (Exception ex)
        {
            writeScope.Fail(totalWritten, ex.Message);
            throw;
        }

        context.Telemetry.RowsProcessed += totalWritten;
        context.IncrementOperationCount(OperationType.MockData, count: totalWritten);

        _logger.Info("Generated {RowCount} rows into {Target}", totalWritten, stmt.Target.TableName);
    }
}

