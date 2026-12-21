using System;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the USE PASSWORD = '...' statement, setting the script-level password for encryption/decryption.
/// </summary>
public class UsePasswordStatementHandler : IStatementHandler
{
    public Type SupportedStatementType => typeof(UsePasswordStatement);

    public Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (UsePasswordStatement)statement;
        if (stmt.VariableName != null)
        {
            // The password a caller hands over. From a public variable it would already be readable.
            if (context.VarContext.GetVariable(stmt.VariableName) is not ProtectedValue password)
                throw new ExecutionException(
                    $"USE PASSWORD {stmt.VariableName} needs a variable that is declared protected and has a value, " +
                    $"for example DECLARE {stmt.VariableName} STRING PASSWORD INPUT.");
            context.ScriptPassword = ProtectedValue.Reveal(password, RevealCapability.Credential)?.ToString();
        }
        else if (stmt.Prompt)
        {
            var promptProvider = context.ServiceProvider.GetService<IPasswordPromptProvider>()
                ?? ConsolePasswordPromptProvider.Instance;
            context.ScriptPassword = !string.IsNullOrEmpty(context.MasterPassword)
                ? context.MasterPassword
                : promptProvider.ReadPassword("ETL-SQL password: ");
        }
        else
        {
            context.ScriptPassword = stmt.Password;
        }

        if (!string.IsNullOrEmpty(context.ScriptPassword))
        {
            ETL_SQL.Core.Common.SecretRedactor.RegisterRuntimeSecret(context.ScriptPassword);
        }

        if (context.IsVerbose)
        {
            var masked = stmt.ToSql(true);
            context.Log($"Script password set: {masked}");
        }

        return Task.CompletedTask;
    }
}
