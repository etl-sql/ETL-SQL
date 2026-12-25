using System;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the WHILE statement, supporting iterative execution with support for BREAK and CONTINUE.
/// </summary>
public class WhileStatementHandler : IStatementHandler
{
    private readonly ILogger _logger;
    public Type SupportedStatementType => typeof(WhileStatement);

    public WhileStatementHandler(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>Executes the WHILE statement, managing loop iteration and control flow exceptions.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (WhileStatement)statement;

        _logger.Debug("Starting WHILE loop");
        while (true)
        {
            if (_logger.IsDebugEnabled)
                _logger.Debug("Evaluating WHILE condition");
            // COMPAT_BREAK: 0.24 — only a BIT was true, so WHILE 1 never ran (#441).
            if (!await context.EvaluateCondition(stmt.Condition, Row.Empty)) break;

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
