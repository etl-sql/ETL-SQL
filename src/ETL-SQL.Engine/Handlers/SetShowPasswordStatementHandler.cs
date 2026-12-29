using System;
using System.Threading.Tasks;
using ETL_SQL.Core;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles <c>SET SHOW_SECRETS OFF</c> (alias <c>SET SHOW_PASSWORD OFF</c>), a deprecated no-op.
/// The parser rejects <c>ON</c>; nothing here changes how protected values are displayed.
/// </summary>
// COMPAT_BREAK: 0.24 — the statement no longer toggles anything; masking is always on.
public class SetShowPasswordStatementHandler : IStatementHandler
{
    public Type SupportedStatementType => typeof(SetShowPasswordStatement);

    public Task Execute(Statement statement, IExecutionContext context)
    {
        context.Log(SetShowPasswordStatement.DeprecatedOffMessage, ConsoleColor.Yellow);
        return Task.CompletedTask;
    }
}
