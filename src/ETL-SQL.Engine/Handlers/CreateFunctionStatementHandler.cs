using System;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the CREATE FUNCTION statement, registering the function definition in the execution context.
/// </summary>
public class CreateFunctionStatementHandler : IStatementHandler
{
    public Type SupportedStatementType => typeof(CreateFunctionStatement);
    /// <summary>Executes the CREATE FUNCTION statement, performing existence checks and registering the definition.</summary>
    public Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (CreateFunctionStatement)statement;

        // COMPAT_BREAK: 0.24: the function was accepted, but the built-in function was called (#405).
        if (FunctionNames.IsBuiltIn(new FunctionCallExpression(stmt.FunctionName, []), context))
            throw new ExecutionException($"{stmt.FunctionName} is the name of a built-in function. Give your function another name.", null, stmt.Line, stmt.Column);

        bool exists = context.VarContext.TryGetFunction(stmt.FunctionName, out _);
        if (stmt.Mode == ObjectCreationMode.Alter && !exists)
            throw new ExecutionException($"Function {stmt.FunctionName} does not exist.");
        if (stmt.Mode == ObjectCreationMode.Create && exists)
            throw new ExecutionException($"Function {stmt.FunctionName} already exists.");

        context.VarContext.SetFunction(stmt.FunctionName, stmt);
        return Task.CompletedTask;
    }
}
