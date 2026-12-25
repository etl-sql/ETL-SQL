using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the RUN SCRIPT statement, executing external .etlsql files within a nested scope.
/// </summary>
public class RunScriptStatementHandler : IStatementHandler
{
    private readonly ILogger _logger;
    public Type SupportedStatementType => typeof(RunScriptStatement);

    public RunScriptStatementHandler(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>Executes the specified script, resolving parameters and managing the script's scope.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        // A run that records its effects includes only scripts bound into its authorization:
        // without a manifest nothing is bound, so the include is refused before it is resolved.
        MutationGuard.RefuseUnsupportedRoute(UnsupportedRoute.IncludedScript);
        context.CurrentRecursiveDepth++;
        string? oldPath = context.CurrentScriptPath;
        try
        {
            context.IncrementOperationCount(); // Trigger check against limits

            var stmt = (RunScriptStatement)statement;

            var pathObj = await context.EvaluateOperand(stmt.PathExpression, new Row());
            if (pathObj == null)
                throw new ExecutionException("Script path expression evaluated to null.");

            string scriptPath = pathObj.ToString()!;

            var loaded = await ScriptSource.LoadAsync(context, scriptPath);
            _logger.Debug("Running sub-script: {ScriptPath}", loaded.Path);

            // B-3: a bound run verifies the exact text it is about to run; a changed or unlisted script fails here.
            // The parse cache is then keyed on that verified text, so the statements that run are parsed from it.
            ArtifactBinding.VerifyIncluded(loaded.Path, loaded.Text);

            var localVars = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var localMetadata = new Dictionary<string, VariableMetadata>(StringComparer.OrdinalIgnoreCase);

            // Pass parameters from calling script
            foreach (var param in stmt.Parameters)
            {
                var val = ScriptSource.OpenArgument(context, param.Name, await context.EvaluateValue(param.Value, new Row()));
                localVars[param.Name] = val;
                localMetadata[param.Name] = new VariableMetadata
                {
                    // The caller's value says whether it is protected, so a child that does not declare
                    // the parameter sees a public value as public.
                    IsSensitive = val is ProtectedValue,
                    IsClassifiedNonSensitive = val is not ProtectedValue,
                    IsInput = true,
                    IsOutput = param.IsOutput
                };
            }

            // Before the child's first statement: what it protects may not come from a public value.
            var script = await context.EnterChildScriptAsync(stmt, loaded.Path, loaded.Text, loaded.Parse,
                stmt.Parameters.ToDictionary(p => p.Name, p => (p.Value, localVars[p.Name]), StringComparer.OrdinalIgnoreCase));
            context.CurrentScriptPath = loaded.Path;

            context.VarContext.PushScope(localVars, localMetadata);
            // COMPAT_BREAK: 0.24 — a child used its caller's script password, and its own USE PASSWORD replaced
            // the caller's. Each script now has its own; pass one with a protected parameter and USE PASSWORD @p.
            var callerPassword = context.ScriptPassword;
            context.ScriptPassword = null;
            ExecutionException? conversionError = null;
            try
            {
                await context.Evaluate(script);
            }
            catch (ReturnException)
            {
                // Scripts can return early
            }
            finally
            {
                context.ScriptPassword = callerPassword;
                // Capture all variables from the nested scope BEFORE popping
                var allVars = context.VarContext.GetVariablesWithMetadata(v => true);
                var allMetadata = context.VarContext.CurrentMetadata;
                context.VarContext.PopScope();

                // 1. Map back variables passed as parameters (by identifier)
                foreach (var param in stmt.Parameters)
                {
                    if (allVars.TryGetValue(param.Name, out var result))
                    {
                        string? targetVar = null;
                        if (param.Value is IdentifierExpression id)
                        {
                            targetVar = id.Name;
                        }
                        else if (param.Value is VariableExpression varExpr)
                        {
                            targetVar = varExpr.Name;
                        }

                        if (targetVar != null)
                            CopyBack(context, targetVar, result.Value, result.Metadata, ref conversionError);
                    }
                }

                // 2. Map back any variables explicitly marked as IsOutput
                foreach (var kvp in allMetadata)
                {
                    if (kvp.Value.IsOutput)
                    {
                        if (allVars.TryGetValue(kvp.Key, out var val))
                            CopyBack(context, kvp.Key, val.Value, kvp.Value, ref conversionError);
                    }
                }

                // 3. A run input the child declared protected without taking it from WITH is the same input
                // in the caller. Any other variable of that name is the caller's own and keeps its class.
                foreach (var kvp in allMetadata)
                {
                    if (kvp.Value.IsDeclared && kvp.Value.IsProtected && kvp.Value.IsInput && !stmt.Parameters.Any(p => p.Name.Equals(kvp.Key, StringComparison.OrdinalIgnoreCase))
                        && context.VarContext.TryGetVariableMetadata(kvp.Key, out var input) && input.IsInput
                        && !input.IsProtected)
                    {
                        context.VarContext.MarkProtected(kvp.Key);
                    }
                }
            }

            // Not in the finally block: if the child failed, its own error says more.
            if (conversionError != null) throw conversionError;
        }
        finally
        {
            context.CurrentRecursiveDepth--;
            context.CurrentScriptPath = oldPath;
        }
    }

    /// <summary>
    /// Writes a child variable back to the caller, for both <c>WITH (@child = @caller OUTPUT)</c> and an
    /// implicit <c>OUTPUT</c> declared by the child. A value the child declared protected
    /// (<c>ENCRYPTED</c>, <c>SECRET</c>, <c>SENSITIVE</c>, <c>PASSWORD</c>) stays protected in the caller:
    /// a new caller variable is declared protected with the child's type, and an existing one is made
    /// protected and keeps its own type. A parameter the child did not declare carries the caller's own
    /// value back, so it changes no protection. The value gets the type of the caller's variable. If that is not possible the
    /// variable does not change, and <paramref name="error"/> keeps the first error.
    /// </summary>
    private static void CopyBack(IExecutionContext context, string target, object? value, VariableMetadata childMetadata,
        ref ExecutionException? error)
    {
        // COMPAT_BREAK: 0.24 — explicit OUTPUT mappings declared the caller variable unprotected.
        bool isProtected = childMetadata.IsDeclared && childMetadata.IsProtected;
        if (!context.VarContext.ContainsVariable(target))
        {
            context.VarContext.DeclareVariable(target, value, new VariableMetadata
            {
                IsDeclared = true,
                IsSensitive = isProtected,
                IsSecret = isProtected && childMetadata.IsSecret,
                DataType = isProtected ? childMetadata.DataType : null
            });
            return;
        }

        try
        {
            value = SetVariableStatementHandler.ToDeclaredType(context, target, isProtected ? ProtectedValue.Protect(value) : value);
        }
        catch (ExecutionException ex)
        {
            error ??= ex;
            return;
        }
        context.VarContext.SetVariable(target, value);
        if (isProtected
            && !(context.VarContext.TryGetVariableMetadata(target, out var existing) && existing.IsProtected))
            context.VarContext.MarkProtected(target);
    }
}
