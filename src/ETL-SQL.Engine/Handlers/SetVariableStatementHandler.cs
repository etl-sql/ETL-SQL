using System;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the SET @variable statement, assigning new values to existing variables.
/// </summary>
public class SetVariableStatementHandler : IStatementHandler
{
    private readonly ILogger _logger;
    public Type SupportedStatementType => typeof(SetVariableStatement);

    public SetVariableStatementHandler(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>Sets a declared variable and converts the value to its type, as DECLARE does.</summary>
    internal static void Assign(IExecutionContext context, string name, object? value)
    {
        if (SystemVariableProvider.IsSystemVariable(name))
            throw new ExecutionException($"System variable {name} is read-only and cannot be assigned.");
        if (!context.VarContext.ContainsVariable(name))
            throw new ExecutionException($"Variable {name} must be declared before it can be assigned.");

        context.VarContext.TryGetVariableMetadata(name, out var metadata);
        if (metadata?.IsProtected == true) value = ProtectedValue.Protect(DeclareStatementHandler.RevealSealedValue(context, name, value));
        context.VarContext.SetVariable(name, ToDeclaredType(context, name, value));
    }

    /// <summary>Converts a value to the declared type of a variable, if it has one. The value of a protected variable is protected, also in the error.</summary>
    internal static object? ToDeclaredType(IExecutionContext context, string name, object? value)
    {
        if (!context.VarContext.TryGetVariableMetadata(name, out var metadata)) return value;

        // Before the conversion: its error shows a value that is not protected.
        if (metadata.IsProtected) value = ProtectedValue.Protect(value);
        return metadata.DataType is { Length: > 0 } type ? context.EvaluationContext.CastToType(value, type) : value;
    }

    /// <summary>Executes the SET statement, evaluating the expression and updating the variable value.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (SetVariableStatement)statement;

        if (stmt.Target is VariableExpression vExpr)
        {
            var varName = vExpr.Name;
            _logger.Debug("Setting variable {VariableName}", varName);

            // System (@@) variables are read-only. This is a security invariant: identity
            // variables (@@CURRENT_USER, @@IS_ADMIN, …) back row-level security and must not be
            // reassignable from a script. See Docs/Design/RowLevelSecurity.md.
            if (SystemVariableProvider.IsSystemVariable(varName))
                throw new ExecutionException($"System variable {varName} is read-only and cannot be assigned.");

            if (!context.VarContext.ContainsVariable(varName))
                throw new ExecutionException($"Variable {varName} must be declared before it can be assigned.");

            context.VarContext.TryGetVariableMetadata(varName, out var targetMeta);
            bool isProtected = targetMeta?.IsProtected ?? false;
            var val = stmt.Value is SubqueryExpression list && string.Equals(targetMeta?.DataType, "LIST", StringComparison.OrdinalIgnoreCase)
                ? await DeclareStatementHandler.CollectListAsync(list, context)
                : await context.EvaluationContext.EvaluateForAssignment(stmt.Value, new Row(), openSealed: !isProtected);
            // COMPAT_BREAK: 0.24 — SET kept the type of the value and not the type of the variable (#425).
            Assign(context, varName, val);
        }
        else if (stmt.Target is MemberAccessExpression ma)
        {
            if (ma.Expression is not VariableExpression baseVarExpr)
                throw new ExecutionException("Only variable properties can be assigned in SET statements.");

            var baseVarName = baseVarExpr.Name;
            _logger.Debug("Setting property {MemberName} on variable {VariableName}", ma.MemberName, baseVarName);

            if (!context.VarContext.ContainsVariable(baseVarName))
                throw new ExecutionException($"Variable {baseVarName} must be declared before it can be assigned.");

            var scope = new ProtectionScope();
            var baseVal = scope.Open(context.VarContext.GetVariable(baseVarName));
            var newVal = scope.Open(await context.EvaluationContext.EvaluateValue(stmt.Value, new Row()));

            if (baseVal is MinMaxValue mm)
            {
                if (ma.MemberName.Equals("MIN", StringComparison.OrdinalIgnoreCase))
                    context.VarContext.SetVariable(baseVarName, scope.Close(mm with { Min = newVal }));
                else if (ma.MemberName.Equals("MAX", StringComparison.OrdinalIgnoreCase))
                    context.VarContext.SetVariable(baseVarName, scope.Close(mm with { Max = newVal }));
                else
                    throw new ExecutionException($"Property '{ma.MemberName}' is not valid for MINMAX type.");
            }
            else
            {
                throw new ExecutionException($"Variable '{baseVarName}' of type {baseVal?.GetType()?.Name ?? "NULL"} does not support property assignment.");
            }
        }
        else
        {
            throw new ExecutionException("Invalid assignment target in SET statement.");
        }
    }
}


