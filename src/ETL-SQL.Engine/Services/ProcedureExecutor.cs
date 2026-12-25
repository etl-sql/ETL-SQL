using System.Collections.Generic;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using ETL_SQL.Engine.Handlers;

namespace ETL_SQL.Engine.Services;
/// <summary>
/// Encapsulates the execution of user-defined functions and stored procedures.
/// Handles scope isolation, parameter binding, and return value extraction.
/// </summary>
public sealed class ProcedureExecutor(VariableScopeManager scopeManager, IExecutionContext context)
{
    private readonly VariableScopeManager _scopeManager = scopeManager;
    private readonly IExecutionContext _context = context;

    /// <summary>
    /// Evaluates a user-defined function call by binding arguments, executing the body,
    /// and capturing the RETURN value.
    /// </summary>
    public async ValueTask<object?> EvaluateUserDefinedFunction(
        FunctionCallExpression f, System.Collections.Generic.List<object?> args, Row row)
    {
        _context.CurrentRecursiveDepth++;
        var scopePushed = false;
        try
        {
            _context.IncrementOperationCount(OperationType.EngineInternal); // Trigger check against limits

            if (!_scopeManager.TryGetFunction(f.FunctionName, out var funcStmt) || funcStmt == null)
            {
                throw FunctionNames.Unknown(f);
            }

            var localVars = BuildParameterDictionary($"Function {funcStmt.FunctionName}", funcStmt.Parameters, args.Select(v => ((string?)null, v, (string?)null)).ToList());
            _context.VarContext.PushScope(localVars, TypesOf(funcStmt.Parameters));
            scopePushed = true;
            object? result = null;
            try
            {
                await _context.EvaluateStatement(funcStmt.Body);
            }
            catch (ReturnException ex)
            {
                result = ex.Value;
            }
            return _context.EvaluationContext.CastToType(result, funcStmt.ReturnType);
        }
        finally
        {
            if (scopePushed)
                _context.VarContext.PopScope();
            _context.CurrentRecursiveDepth--;
        }
    }

    /// <summary>
    /// Executes a stored procedure by binding arguments and running its body in an isolated scope.
    /// </summary>
    public async Task EvaluateProcedure(string name, List<(string? Name, object? Value, string? OutputVariable)> args)
    {
        _context.CurrentRecursiveDepth++;
        var scopePushed = false;
        try
        {
            _context.IncrementOperationCount(OperationType.EngineInternal); // Trigger check against limits

            if (!_scopeManager.TryGetProcedure(name, out var procStmt) || procStmt == null)
            {
                throw new ExecutionException($"Procedure not found: {name}");
            }

            var localVars = BuildParameterDictionary($"Procedure {procStmt.ProcedureName}", procStmt.Parameters, args);
            var outputs = OutputBindings(procStmt.Parameters, args);
            _context.VarContext.PushScope(localVars, TypesOf(procStmt.Parameters));
            scopePushed = true;
            try
            {
                await _context.EvaluateStatement(procStmt.Body);
            }
            catch (ReturnException)
            {
                // RETURN ends the procedure; OUTPUT parameters are still written back below.
            }

            // The pushed scope is localVars itself, so it holds each parameter's final value.
            _context.VarContext.PopScope();
            scopePushed = false;
            // All values are converted first, so that an error changes no variable.
            var values = outputs.Select(o => (o.CallerVariable,
                Value: SetVariableStatementHandler.ToDeclaredType(_context, o.CallerVariable, localVars.GetValueOrDefault(o.Parameter)))).ToList();
            foreach (var (callerVariable, value) in values) _context.VarContext.SetVariable(callerVariable, value);
        }
        finally
        {
            if (scopePushed)
                _context.VarContext.PopScope();
            _context.CurrentRecursiveDepth--;
        }
    }

    /// <summary>Pairs each OUTPUT argument's procedure parameter with the caller variable it writes back to.</summary>
    private static List<(string Parameter, string CallerVariable)> OutputBindings(
        IReadOnlyList<ParameterDefinition> parameters, IReadOnlyList<(string? Name, object? Value, string? OutputVariable)> args)
    {
        var bindings = new List<(string, string)>();
        var position = 0;
        foreach (var arg in args)
        {
            string? parameter = arg.Name;
            if (parameter is null)
            {
                parameter = position < parameters.Count ? parameters[position].Name : null;
                position++;
            }
            if (arg.OutputVariable is not null && parameter is not null)
                bindings.Add((parameter, arg.OutputVariable));
        }
        return bindings;
    }

    /// <summary>
    /// Builds a name-to-value dictionary from a parameter list and argument values (positional or named).
    /// </summary>
    private Dictionary<string, object?> BuildParameterDictionary(
        string routine, IReadOnlyList<ParameterDefinition> parameters, IReadOnlyList<(string? Name, object? Value, string? OutputVariable)> args)
    {
        var vars = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        // COMPAT_BREAK: 0.24 — a wrong number of arguments and unknown names were ignored, and a missing one was NULL (#421).
        if (args.Count(a => a.Name == null) > parameters.Count)
            throw new ExecutionException($"{routine} has {parameters.Count} parameters, but the call has {args.Count} arguments.");
        if (args.FirstOrDefault(a => a.Name != null && !parameters.Any(p => p.Name.Equals(a.Name, StringComparison.OrdinalIgnoreCase))).Name is { } unknown)
            throw new ExecutionException($"{routine} has no parameter {unknown}.");

        // 1. First, apply positional arguments
        int pos = 0;
        foreach (var arg in args.Where(a => a.Name == null))
        {
            if (pos < parameters.Count)
            {
                vars[parameters[pos].Name] = arg.Value;
                pos++;
            }
        }

        // 2. Then, apply named arguments (overwriting any positional ones if they clash, though usually they won't in valid SQL)
        foreach (var arg in args.Where(a => a.Name != null))
        {
            vars[arg.Name!] = arg.Value;
        }

        if (parameters.FirstOrDefault(p => !vars.ContainsKey(p.Name)) is { } missing)
            throw new ExecutionException($"{routine} needs a value for the parameter {missing.Name}. Pass NULL if there is none.");

        // COMPAT_BREAK: 0.24 — a parameter, a function result and an OUTPUT value kept the type of the value (#426).
        foreach (var parameter in parameters)
            vars[parameter.Name] = _context.EvaluationContext.CastToType(vars[parameter.Name], parameter.DataType);
        return vars;
    }

    /// <summary>The types of the parameters, so that SET in the body converts to them.</summary>
    private static Dictionary<string, VariableMetadata> TypesOf(IReadOnlyList<ParameterDefinition> parameters)
    {
        var types = new Dictionary<string, VariableMetadata>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parameters) types[parameter.Name] = new VariableMetadata { DataType = parameter.DataType };
        return types;
    }
}

