using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine.Handlers;

public class ParallelForStatementHandler : IStatementHandler
{
    public Type SupportedStatementType => typeof(ParallelForStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (ParallelForStatement)statement;
        var loop = await NumericLoop.ReadAsync(context, "PARALLEL FOR", stmt.StartValue, stmt.EndValue, stmt.StepValue, stmt);
        BranchVariables.RequireNoSharedSum([stmt.Body], loop.RunsMoreThanOnce, context, stmt);

        int limit = stmt.ConcurrencyLimit > 0 ? stmt.ConcurrencyLimit : int.MaxValue;
        int adaptiveLimit = Math.Max(1, context.EffectiveMaxParallelDegree);
        int safetyLimit = Math.Min(limit, adaptiveLimit);

        // Use a concurrent bag to collect results in the order tasks finish,
        // then sort by index before merging so the merge order is deterministic.
        var results = new System.Collections.Concurrent.ConcurrentBag<(int idx, IExecutionContext fork)>();
        var createdForks = new System.Collections.Concurrent.ConcurrentBag<IExecutionContext>();

        try
        {
            // Parallel.ForEachAsync throttles at the dispatch level — no Task objects are
            // created for iterations that haven't started yet, avoiding the heap spike that
            // occurred when .Select(...).ToList() eagerly scheduled all tasks at once.
            await Parallel.ForEachAsync(
                loop.Numbers().Select((val, idx) => (val, idx)),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = safetyLimit,
                    CancellationToken = context.CancellationToken
                },
                async (item, ct) =>
                {
                    var fork = context.Fork();
                    createdForks.Add(fork);
                    ETL_SQL.Core.Data.DateTextOrder.Bind(fork);
                    if (!fork.VarContext.ContainsVariable(stmt.VariableName))
                        fork.VarContext.DeclareVariable(stmt.VariableName, (decimal)item.val);
                    else
                        fork.VarContext.SetVariable(stmt.VariableName, (decimal)item.val);
                    try
                    {
                        await fork.EvaluateStatement(stmt.Body, ct);
                    }
                    catch (ContinueException)
                    {
                        // CONTINUE ends this iteration only, and keeps what it did.
                        results.Add((item.idx, fork));
                        return;
                    }
                    catch (BreakException)
                    {
                        throw new ExecutionException(
                            "BREAK cannot end a PARALLEL FOR, because other iterations already run. Use CONTINUE to end one iteration.",
                            null, stmt.Line, stmt.Column);
                    }
                    results.Add((item.idx, fork));
                });

            foreach (var res in results.OrderBy(r => r.idx))
                context.Merge(res.fork);
        }
        finally
        {
            foreach (var fork in createdForks)
            {
                await fork.DisposeForkAsync();
            }
        }
    }
}
