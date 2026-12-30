using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the EXECUTE statement for procedures or sub-scripts, supporting parameter passing and scope management.
/// </summary>
public class ExecuteStatementHandler : IStatementHandler
{
    private readonly ILogger _logger;
    public Type SupportedStatementType => typeof(ExecuteStatement);

    public ExecuteStatementHandler(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>Executes the procedure or sub-script, managing its execution scope.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (ExecuteStatement)statement;

        // Check if it's a script file
        if (ScriptSource.IsScriptFile(stmt.ProcedureName))
        {
            if (stmt.IntoTables.Count > 0) throw new ExecutionException("Script calls do not support native result lists.");
            await ExecuteScript(stmt, context);
            return;
        }

        // conn.schema.proc names a procedure on a database connection, unless the session defined
        // a procedure with exactly that name.
        int dot = stmt.ProcedureName.IndexOf('.');
        if (dot > 0 && !context.ProcedureExists(stmt.ProcedureName)
            && context.Connections.TryGetValue(stmt.ProcedureName[..dot], out var connection))
        {
            // PD-9 (#188): INTO a persistent SQLite table is refused before the native statement is sent.
            ETL_SQL.Engine.Services.SqliteExecutionProfile.EnsureIntoAllowed("EXECUTE", stmt.IntoTable, context);
            await ETL_SQL.Engine.Services.DestinationReplacement.CheckIntoAsync(stmt.IntoTable, context);
            NativeCapture.Validate(stmt.IntoTables, connection, context);
            await ExecuteRemoteProcedure(stmt, stmt.ProcedureName[..dot], stmt.ProcedureName[(dot + 1)..], connection, context);
            return;
        }
        if (stmt.IntoTable is not null || stmt.IntoTables.Count > 0)
            throw new ExecutionException(
                $"INTO takes the rowset of a database procedure (EXECUTE conn.schema.proc ... INTO #t); {stmt.ProcedureName} is not one.");
        if (!context.ProcedureExists(stmt.ProcedureName) && context.Connections.TryGetValue(stmt.ProcedureName, out var named)
            && named is IDatabaseSource)
            throw new ExecutionException(
                $"{stmt.ProcedureName} is a connection, not a procedure. Send native SQL with EXECUTE {stmt.ProcedureName} " +
                $"BEGIN ... END or EXEC ('...') AT {stmt.ProcedureName}, or call one of its procedures as " +
                $"EXECUTE {stmt.ProcedureName}.schema.procedure.");

        _logger.Debug("Executing procedure {ProcedureName}", stmt.ProcedureName);
        var args = new List<(string? Name, object? Value, string? OutputVariable)>();
        foreach (var param in stmt.Parameters)
        {
            var val = await context.EvaluateValue(param.Expression, new Row());
            // @arg OUTPUT names the caller's variable that receives the parameter's final value.
            var output = param.IsOutput && param.Expression is VariableExpression target ? target.Name : null;
            if (param.IsOutput && output is null)
                throw new ExecutionException($"An OUTPUT argument to {stmt.ProcedureName} must be a variable.");
            args.Add((param.Name, val, output));
        }

        await context.EvaluateProcedure(stmt.ProcedureName, args);
    }

    /// <summary>
    /// Calls a stored procedure on a database connection. Arguments are bound as parameters, each
    /// OUTPUT argument's variable receives the procedure's final value, the call joins an open
    /// ETL-SQL transaction, and INTO loads the last rowset the procedure returned.
    /// </summary>
    private async Task ExecuteRemoteProcedure(
        ExecuteStatement stmt, string connectionName, string procedureName, IDataSource connection, IExecutionContext context)
    {
        if (connection is not IStoredProcedureSource procedures)
            throw new ExecutionException(
                $"Connection {connectionName} cannot call stored procedures. Use EXECUTE {connectionName} BEGIN ... END " +
                "to send the call as native SQL.");

        var arguments = new List<ProcedureArgument>();
        var outputVariables = new Dictionary<int, string>();
        foreach (var param in stmt.Parameters)
        {
            var value = ProtectionBoundary.ForNative(await context.EvaluateValue(param.Expression, new Row()));
            if (connection is INativeParameterBinding binding) value = binding.ToNativeParameter(value);
            if (param.IsOutput)
            {
                if (param.Expression is not VariableExpression target)
                    throw new ExecutionException($"An OUTPUT argument to {stmt.ProcedureName} must be a variable.");
                if (stmt.IntoTables.Any(slot => slot.Variables.Contains(target.Name, StringComparer.OrdinalIgnoreCase)))
                    throw new ExecutionException($"Variable {target.Name} cannot receive both OUTPUT and INTO values.");
                outputVariables[arguments.Count] = target.Name;
            }
            arguments.Add(new ProcedureArgument(param.Name, value, param.IsOutput));
        }

        if (context.IsWhatIf)
        {
            context.Log($"WHAT IF: Would call {procedureName} on {connectionName} with {arguments.Count} argument(s).", ConsoleColor.Yellow);
            return;
        }

        await NativeTransaction.JoinAsync(context, connection, connectionName, sql: null);
        _logger.Debug("Calling procedure {ProcedureName} on {ConnectionName}", procedureName, connectionName);
        var result = await MutationGuard.ExecuteProcedureAsync(procedures, procedureName, arguments, context.CancellationToken);

        var outputValues = outputVariables.Select(o => (Variable: o.Value,
            Value: SetVariableStatementHandler.ToDeclaredType(context, o.Value, result.OutputValues.GetValueOrDefault(o.Key)))).ToList();
        await NativeCapture.LoadAsync(stmt.IntoTables, result.ResultSets, context, stmt);
        foreach (var (variable, value) in outputValues) context.VarContext.SetVariable(variable, value);

        context.LastResultSets.Clear();
        context.LastResultSets.AddRange(result.ResultSets);
        context.LastResult = result.ResultSets.Count > 0 ? result.ResultSets[^1] : null;

        if (stmt.IntoTable is not null)
        {
            if (result.ResultSets.Count == 0)
                throw new ExecutionException($"{stmt.ProcedureName} returned no rowset to load INTO {stmt.IntoTable.TableName}.");
            var captured = ResultCapture.Select(result.ResultSets, stmt.IntoTable.TableName,
                message => context.Log(message, ConsoleColor.Yellow));
            await ExecStatementHandler.LoadIntoTable(stmt.IntoTable, [captured], context, stmt);
        }
    }

    private async Task ExecuteScript(ExecuteStatement stmt, IExecutionContext context)
    {
        // With its source, a native block in the sub-script is sent as written, not rebuilt from tokens.
        var loaded = await ScriptSource.LoadFileAsync(context, stmt.ProcedureName);
        var scriptPath = loaded.Path;
        _logger.Debug("Running sub-script: {ScriptPath}", scriptPath);

        var previousScriptPath = context.CurrentScriptPath;
        var localVars = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var localMetadata = new Dictionary<string, VariableMetadata>(StringComparer.OrdinalIgnoreCase);

        // Pass parameters from calling script
        foreach (var param in stmt.Parameters)
        {
            var val = await context.EvaluateValue(param.Expression, new Row());
            string? varName = param.Name;

            if (varName == null && param.Expression is VariableExpression varExpr)
            {
                varName = varExpr.Name;
            }

            if (varName != null)
            {
                val = ScriptSource.OpenArgument(context, varName, val);
                localVars[varName] = val;
                if (param.IsOutput || param.IsInput)
                {
                    localMetadata[varName] = new VariableMetadata
                    {
                        IsOutput = param.IsOutput,
                        IsInput = param.IsInput,
                        IsSensitive = val is ProtectedValue,
                        IsClassifiedNonSensitive = val is not ProtectedValue,
                        IsDeclared = false // Marked as injected parameter, not yet declared in sub-script
                    };
                }
            }
        }

        // Before the child's first statement: what it protects may not come from a public value.
        var bindings = new Dictionary<string, (Expression, object?)>(StringComparer.OrdinalIgnoreCase);
        foreach (var param in stmt.Parameters)
            if ((param.Name ?? (param.Expression as VariableExpression)?.Name) is { } bound) bindings[bound] = (param.Expression, localVars[bound]);
        var script = await context.EnterChildScriptAsync(stmt, loaded.Path, loaded.Text, loaded.Parse, bindings);

        // A nested level, as RUN SCRIPT is: at depth 0 Evaluate starts a new run and resets the
        // file-operation budget. Reading the sub-script counts as a file operation.
        using var nested = context.EnterRecursiveScope();
        context.IncrementOperationCount(path: scriptPath);

        context.VarContext.PushScope(localVars, localMetadata);
        context.CurrentScriptPath = scriptPath;
        // The child has its own script password, as with RUN SCRIPT.
        var callerPassword = context.ScriptPassword;
        context.ScriptPassword = null;
        ExecutionException? conversionError = null;
        try
        {
            await context.Evaluate(script);
        }
        catch (ReturnException)
        {
            // Scripts can return early
        }
        finally
        {
            context.ScriptPassword = callerPassword;
            try
            {
                var outputs = context.VarContext.GetVariablesWithMetadata(v => v.IsOutput);
                context.VarContext.PopScope();

                foreach (var kvp in outputs)
                {
                    try
                    {
                        context.VarContext.SetVariable(kvp.Key, SetVariableStatementHandler.ToDeclaredType(context, kvp.Key, kvp.Value.Value));
                    }
                    catch (ExecutionException ex)
                    {
                        // Reported below, unless the child failed: its own error says more.
                        conversionError ??= ex;
                    }
                }
            }
            finally
            {
                context.CurrentScriptPath = previousScriptPath;
            }
        }

        if (conversionError != null) throw conversionError;
    }
}

