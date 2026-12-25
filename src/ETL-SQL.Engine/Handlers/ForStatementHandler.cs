using System;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the FOR loop statement, providing iterative execution with numeric ranges and steps.
/// </summary>
public class ForStatementHandler : IStatementHandler
{
    private readonly ILogger _logger;
    public Type SupportedStatementType => typeof(ForStatement);

    public ForStatementHandler(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>Executes the FOR statement, managing the loop variable and body execution.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (ForStatement)statement;

        var loop = await NumericLoop.ReadAsync(context, "FOR", stmt.StartValue, stmt.EndValue, stmt.StepValue, stmt);

        _logger.Debug("Starting FOR loop for {VariableName} from {Start} to {End} step {Step}", stmt.VariableName, loop.Start, loop.End, loop.Step);

        if (!context.VarContext.ContainsVariable(stmt.VariableName))
        {
            context.VarContext.DeclareVariable(stmt.VariableName, (decimal)loop.Start);
        }

        foreach (var i in loop.Numbers())
        {
            context.VarContext.SetVariable(stmt.VariableName, (decimal)i);
            try
            {
                await context.EvaluateStatement(stmt.Body);
            }
            catch (BreakException)
            {
                break;
            }
            catch (ContinueException)
            {
                continue;
            }
        }
    }
}

