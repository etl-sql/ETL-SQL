using System.Runtime.CompilerServices;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Common;

/// <summary>
/// Stops recursion over a script before the stack runs out. A stack overflow cannot be caught and ends the whole
/// process, so a deeply nested script could stop every other job in it (#361).
/// </summary>
public static class StackGuard
{
    public const string Message = "The script is nested too deeply. Split it into smaller queries, for example with #temp tables.";

    public static void Check()
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) throw new ExecutionException(Message);
    }

    /// <summary>Reports the place in the script, for the parser.</summary>
    public static void Check(int line, int column)
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) throw new SyntaxException(Message, line, column);
    }
}
