using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Services;
using ETL_SQL.Core.Functions;

namespace ETL_SQL.Analysis.Linting.Rules;

/// <summary>
/// #376: warns about a call with too many or too few arguments, with the message that the run would give. A statement
/// that uses a connection is left out, because the function may be the database's own and take other arguments.
/// </summary>
public class FunctionArgumentCountRule : ILintRule
{
    public string Name => "FunctionArgumentCount";
    public string Description => "Warns when a function is called with too many or too few arguments.";

    /// <summary>The functions of the engine. Without them the rule reports nothing.</summary>
    public IFunctionRegistry? Functions { get; set; }

    public Task<IEnumerable<LintResult>> AnalyzeAsync(Script script, ILintContext context)
    {
        var results = new List<LintResult>();
        if (Functions is not { } functions) return Task.FromResult<IEnumerable<LintResult>>(results);

        var statements = ScriptTextEditing.Flatten(script.Statements).ToList();
        // The body of EXECUTE ... BEGIN ... END runs in the other system.
        var remote = new HashSet<object>(
            statements.OfType<ExecuteRemoteBlockStatement>().SelectMany(block => ScriptTextEditing.Flatten([block.Body])),
            ReferenceEqualityComparer.Instance);
        var own = statements.OfType<CreateFunctionStatement>().Select(function => function.FunctionName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var statement in statements.Where(statement => !remote.Contains(statement)))
        {
            var found = new FunctionCalls(statement, statements);
            if (found.Tables.Any(table => table.ConnectionName != null)) continue;
            foreach (var call in found.Calls)
            {
                if (own.Contains(call.FunctionName) || functions.GetSignature(call.FunctionName)?.Check(call.Arguments.Count) is not { } wrong) continue;
                results.Add(new LintResult
                {
                    RuleName = Name,
                    Message = wrong,
                    Severity = LintSeverity.Warning,
                    LineNumber = call.Line > 0 ? call.Line : statement.Line,
                    ColumnNumber = call.Line > 0 ? call.Column : statement.Column
                });
            }
        }
        return Task.FromResult<IEnumerable<LintResult>>(results);
    }
}
