using System;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the DECLARE statement, adding new variables to the execution context.
/// Supports INPUT, OUTPUT, and protected (ENCRYPTED, with aliases SECRET and SENSITIVE) metadata.
/// </summary>
public class DeclareStatementHandler : IStatementHandler
{
    private readonly ILogger _logger;
    public Type SupportedStatementType => typeof(DeclareStatement);

    public DeclareStatementHandler(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>Executes the DECLARE statement, initializing the variable and its metadata.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (DeclareStatement)statement;

        // System (@@) variables are reserved and read-only; a script cannot declare one and thereby
        // shadow an identity variable used for row-level security. See Docs/Design/RowLevelSecurity.md.
        if (SystemVariableProvider.IsSystemVariable(stmt.VariableName))
            throw new ExecutionException($"System variable {stmt.VariableName} is reserved and cannot be declared.");

        if (!context.VarContext.ContainsVariableInCurrentScope(stmt.VariableName))
            LiveObjectLimits.EnsureVariableCapacity(context);

        _logger.Debug("Declaring variable {VariableName} as {DataType}", stmt.VariableName, stmt.DataType);

        ETL_SQL.Core.Data.TypeConverter.RequireKnown(stmt.DataType);
        object? val = null;
        bool hasInjectedValue = context.VarContext.CurrentVariables.TryGetValue(stmt.VariableName, out var existing) &&
                                existing != null &&
                                (!context.VarContext.CurrentMetadata.TryGetValue(stmt.VariableName, out var meta) || !meta.IsDeclared);

        if (hasInjectedValue)
        {
            // Prioritize value injected by CLI or host
            val = context.EvaluationContext.CastToType(
                stmt.IsProtected ? RevealSealedValue(context, stmt.VariableName, existing) : existing,
                stmt.DataType);
        }
        else if (stmt.InitialValue is ETL_SQL.Core.SubqueryExpression listQuery &&
                 string.Equals(stmt.DataType, "LIST", StringComparison.OrdinalIgnoreCase))
        {
            val = await CollectListAsync(listQuery, context);
        }
        else if (stmt.InitialValue != null)
        {
            val = await context.EvaluationContext.EvaluateForAssignment(stmt.InitialValue, new Row(), openSealed: !stmt.IsProtected);
            if (stmt.IsProtected) val = RevealSealedValue(context, stmt.VariableName, val);
            val = context.EvaluationContext.CastToType(val, stmt.DataType);
        }
        else if ((stmt.IsInput || stmt.IsOutput || stmt.IsProtected) && context.VarContext.CurrentVariables.TryGetValue(stmt.VariableName, out existing))
        {
            // Preserve value passed from RUN SCRIPT or EXECUTE
            val = stmt.IsProtected ? RevealSealedValue(context, stmt.VariableName, existing) : existing;
        }

        if (context.VarContext.ContainsVariableInCurrentScope(stmt.VariableName))
        {
            if (context.VarContext.CurrentMetadata.TryGetValue(stmt.VariableName, out var existingMeta) && existingMeta.IsDeclared)
            {
                _logger.Debug("Variable {VariableName} already exists; overwriting as requested.", stmt.VariableName);
            }
        }

        if (stmt.IsProtected)
            val = ProtectedValue.Protect(val);
        else if (val is ProtectedValue)
            // No declaration removes protection: the variable keeps the protected value it was given.
            context.Log($"{ProtectedValueException.ConflictRetained}: {stmt.VariableName} is not declared protected but received a protected value. " +
                "The value stays protected.", ConsoleColor.Yellow);

        var metadata = new VariableMetadata
        {
            IsInput = stmt.IsInput,
            IsOutput = stmt.IsOutput,
            IsRequired = stmt.IsRequired,
            IsSensitive = stmt.IsProtected,
            IsSecret = stmt.IsSecret,
            IsDeclared = true,
            DataType = stmt.DataType
        };
        context.VarContext.DeclareVariable(stmt.VariableName, val, metadata);
    }

    /// <summary>
    /// A protected variable (<c>ENCRYPTED</c>, or its aliases <c>SECRET</c>/<c>SENSITIVE</c>, or the
    /// <c>PASSWORD</c> modifier) is encrypted in the saved script, not in memory: an <c>ENC:</c> value
    /// is decrypted when it is assigned, so every use of the variable sees the real value. Display
    /// surfaces mask it and checkpoints protect it. Used by DECLARE and SET.
    /// </summary>
    internal static object? RevealSealedValue(IExecutionContext context, string variableName, object? value)
    {
        if (ProtectedValue.Reveal(value, RevealCapability.Computation) is not string s || !ETL_SQL.Common.CryptoUtils.IsEncrypted(s)) return value;
        try
        {
            // COMPAT_BREAK: 0.24 — protected variables used to keep the ENC: text in memory and
            // decrypt only for credential consumers (connection PASSWORD, file passwords, SALT).
            return ProtectedValue.Protect(context.DecryptValue(s));
        }
        catch (ScriptPasswordUnavailableException)
        {
            throw;
        }
        catch (ExecutionException ex)
        {
            throw new ExecutionException(
                $"Cannot decrypt the value of {variableName}: {ex.Message} " +
                "Give the script password first (USE PASSWORD before this statement, or ETL_SQL_MASTER_PASSWORD).");
        }
    }

    /// <summary>
    /// <c>DECLARE @x LIST = (SELECT col FROM ...)</c> holds every row of the one-column query.
    /// Evaluated as a scalar subquery it kept only the first row, with no error, so a FOREACH over
    /// the list quietly handled one item.
    /// </summary>
    internal static async Task<List<object?>> CollectListAsync(ETL_SQL.Core.SubqueryExpression query, IExecutionContext context)
    {
        var items = new List<object?>();
        await foreach (var batch in context.ExecuteQuery(query.Query))
        {
            if (batch.ColumnNames.Count > 1)
                throw new ExecutionException(
                    $"A query that fills a LIST must return one column; this one returns {batch.ColumnNames.Count}. " +
                    "To loop over rows with several columns, use FOREACH @row IN (SELECT ...).");
            if (batch.ColumnNames.Count == 0) continue;
            var column = batch.ColumnNames[0];
            foreach (var row in batch.Rows)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                items.Add(row[column]);
            }
        }
        return new ListValue(items);
    }
}


