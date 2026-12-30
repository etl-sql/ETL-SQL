using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Parser;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles REFRESH DATASET &amp;name — forces re-execution of the stored source query,
/// re-writes the Parquet file, and updates LastRefresh in the portal registry.
///
/// Requires portal mode (IDatasetRegistry available). In non-portal mode the statement
/// throws an ExecutionException since there is no persistence layer to refresh.
/// </summary>
public class RefreshDatasetStatementHandler(ILogger logger) : IStatementHandler
{
    /// <summary>What a register entry names: the statement, never a path.</summary>
    private const string OperationName = "REFRESH DATASET";

    private readonly ILogger _logger = logger;
    public Type SupportedStatementType => typeof(RefreshDatasetStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (RefreshDatasetStatement)statement;

        var registry = context is Evaluator e ? e.DatasetRegistry : null;
        if (registry == null)
            throw new ExecutionException(
                $"REFRESH DATASET '{stmt.DatasetName}' requires portal mode. " +
                "Datasets can only be refreshed when a DatasetRegistry is available.",
                null, stmt.Line, stmt.Column);

        var callerCtx = (context as Evaluator)?.DatasetCallerContext ?? "";
        var existing = await registry.Lookup(stmt.DatasetName, callerCtx);
        if (existing == null)
            throw new ExecutionException(
                $"REFRESH DATASET '{stmt.DatasetName}': dataset not found in the portal registry. " +
                "Run CREATE DATASET first.",
                null, stmt.Line, stmt.Column);

        // Refresh re-materialises the source query. It is independently delegable without granting
        // metadata/query editing; admin and trusted scheduled jobs also pass this check.
        if (!await registry.CanRefreshAsync(stmt.DatasetName, callerCtx))
            throw new ExecutionException(
                $"REFRESH DATASET '{stmt.DatasetName}' requires refresh, editor, or owner permission.",
                null, stmt.Line, stmt.Column);

        if (string.IsNullOrWhiteSpace(existing.SourceQuery))
            throw new ExecutionException(
                $"REFRESH DATASET '{stmt.DatasetName}': no source query stored in registry. " +
                "The dataset may have been created by an older version of the engine.",
                null, stmt.Line, stmt.Column);

        if (context.IsWhatIf)
        {
            context.Log($"WHAT IF: Would refresh dataset '{stmt.DatasetName}'.", ConsoleColor.Yellow);
            return;
        }

        _logger.Debug("REFRESH DATASET '{Name}': re-materialising from source query...", stmt.DatasetName);

        // ── 1. Parse and re-execute the stored source SQL ─────────────────
        var tokens = new Lexer(existing.SourceQuery).Tokenize();
        var parser = new Parser(tokens, existing.SourceQuery);
        var sourceStmt = new StatementParser(parser).ParseStatement();

        Statement selectInto;
        if (sourceStmt is SelectStatement sel)
            selectInto = sel with { IntoTable = new TableReference(stmt.DatasetName) };
        else
            selectInto = new SelectStatement(
                new List<SelectColumn> { new(new IdentifierExpression("*"), null, null) },
                new TableReference(stmt.DatasetName),
                new TableReference("SUBQUERY", null, null, null, "_src", sourceStmt),
                new List<JoinClause>(),
                null);

        await context.EvaluateStatement(selectInto);
        var rowCount = context.Telemetry.LastStatementRowsProcessed;

        // ── 2. Re-write Parquet with machine-bound encryption ─────────────
        var parquetPath = registry.NewDatasetFilePath(existing.Id, stmt.DatasetName);
        using var fileTransaction = DatasetFileTransaction.Create(parquetPath, OperationName);
        var connAlias = $"__ds_write_{Guid.NewGuid():N}__";

        var encOptions = new Dictionary<string, Expression>
        {
            ["COMPRESSION"] = new LiteralExpression("SNAPPY", TokenType.STRING_LITERAL)
        };
        using var datasetKey = await DatasetKeyResolution.ResolveAsync(context);
        DatasetAtRestOptions.Apply(encOptions, datasetKey.Password);

        var connStmt = new CreateConnectionStatement(
            connAlias, "PARQUET",
            new LiteralExpression(fileTransaction.StagingPath, TokenType.STRING_LITERAL),
            encOptions)
        { IsDatasetFile = true };

        var insertStmt = new InsertStatement(
            new TableReference("FILE", null, null, connAlias),
            new SelectStatement(
                new List<SelectColumn> { new(new IdentifierExpression("*"), null, null) },
                null,
                new TableReference(stmt.DatasetName),
                new List<JoinClause>(),
                null))
        { IsDatasetStorageWrite = true };

        await context.EvaluateStatement(connStmt);
        await context.EvaluateStatement(insertStmt);
        fileTransaction.Commit();

        // ── 3. Update registry ────────────────────────────────────────────
        existing.ParquetFilePath = parquetPath;
        existing.AtRestKeyVersion = datasetKey.Version;
        existing.LastRefresh = DateTime.UtcNow;
        existing.RowCount = rowCount;
        try
        {
            await MutationGuard.RegisterDatasetAsync(registry, existing);
        }
        catch (DatasetChangedException ex)
        {
            DatasetFileTransaction.Cleanup(parquetPath);
            throw new ExecutionException($"REFRESH DATASET: {ex.Message}", null, stmt.Line, stmt.Column);
        }
        fileTransaction.Complete();

        context.Log($"Dataset '{stmt.DatasetName}' refreshed ({rowCount:N0} rows).");
    }
}
