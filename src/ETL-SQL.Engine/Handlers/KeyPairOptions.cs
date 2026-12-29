using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;

/// <summary>Shared option reading for CREATE SSH_KEY_PAIR and CREATE PGP_KEY_PAIR.</summary>
internal static class KeyPairOptions
{
    public static async Task<bool> EvaluateOnOffAsync(Expression expression, IExecutionContext context)
    {
        var value = await context.EvaluateOperand(expression, new Row());
        return value switch
        {
            bool b => b,
            null => false,
            _ when value.ToString()!.Trim().ToUpperInvariant() is "ON" or "TRUE" => true,
            _ when value.ToString()!.Trim().ToUpperInvariant() is "OFF" or "FALSE" => false,
            _ => throw new ExecutionException($"OVERWRITE must be ON or OFF, not '{value}'."),
        };
    }
}
