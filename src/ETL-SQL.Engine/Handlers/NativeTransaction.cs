using System;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;

/// <summary>
/// How native SQL takes part in an open ETL-SQL <c>BEGIN TRANSACTION</c>, for an <c>EXECUTE</c>
/// block, <c>EXEC (...) AT</c> and a remote procedure call alike: the connection joins the
/// transaction before the SQL runs, so <c>COMMIT</c> keeps and <c>ROLLBACK</c> undoes it, as for
/// an ETL-SQL write through that connection.
/// </summary>
internal static class NativeTransaction
{
    /// <summary>
    /// Joins <paramref name="source"/> to the open transaction. Outside a transaction it does
    /// nothing. <paramref name="sql"/> may not end the transaction itself, since the script's
    /// own <c>COMMIT</c> or <c>ROLLBACK</c> would then act on a transaction that is gone.
    /// </summary>
    public static async Task JoinAsync(IExecutionContext context, IDataSource source, string connectionName, string? sql)
    {
        if (context.TranCount == 0) return;

        if (source is not ITransactionalDataSource)
        {
            context.Log($"Connection {connectionName} does not take part in transactions: the open " +
                        "BEGIN TRANSACTION will not undo the native SQL sent to it.", ConsoleColor.Yellow);
            return;
        }

        // COMPAT_BREAK: 0.24.0 — native SQL used to join only a transaction that an earlier ETL-SQL
        // write had enlisted its connection in; on its own it committed as it ran, and ROLLBACK
        // left it. It now always joins, and a native COMMIT or ROLLBACK inside it is refused.
        if (sql is not null && NativeBlockScanner.FindTransactionControl(sql) is { } word)
            throw new ExecutionException(
                $"The native SQL for {connectionName} runs {word} while an ETL-SQL transaction is open. " +
                "End the transaction with the script's own COMMIT or ROLLBACK, or run this SQL " +
                "before BEGIN TRANSACTION or after it ends.");

        await context.EnlistInTransaction(source);
    }
}
