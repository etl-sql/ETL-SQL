using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the THROW statement, explicitly failing script execution with a custom error message.
/// </summary>
public class ThrowStatementHandler : IStatementHandler
{
    private readonly ILogger _logger;
    public Type SupportedStatementType => typeof(ThrowStatement);

    public ThrowStatementHandler(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>Executes the THROW statement, evaluating the message and raising an ExecutionException.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (ThrowStatement)statement;

        _logger.Debug("Executing THROW");

        const string defaultMessage = "An explicit error was thrown.";

        if (stmt.Message == null && stmt.ErrorNumber == null && stmt.State == null)
        {
            // Bare THROW; re-raises the error the enclosing CATCH block is handling (GitHub #163).
            // LastError cannot serve: every statement clears it for @@ERROR, this THROW included,
            // so it was always empty here. TRY/CATCH keeps the handled error in ActiveException
            // and restores the outer one when the CATCH block ends.
            if (context.ActiveException is { } caught)
            {
                throw new ExecutionException(
                    caught.Message ?? defaultMessage,
                    null,
                    caught.Line,
                    0,
                    caught.Number,
                    caught.Severity,
                    caught.State);
            }
            throw new ExecutionException(defaultMessage);
        }

        int number = stmt.ErrorNumber != null ? Convert.ToInt32(await context.EvaluateOperand(stmt.ErrorNumber, new Row())) : 50000;
        string message = stmt.Message != null ? (await context.EvaluateValue(stmt.Message, new Row()))?.ToString() ?? defaultMessage : defaultMessage;
        int state = stmt.State != null ? Convert.ToInt32(await context.EvaluateOperand(stmt.State, new Row())) : 1;

        throw new ExecutionException(message, null, 0, 0, number, 16, state);
    }
}
