using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ETL_SQL.Analysis.Linting.Rules;

/// <summary>
/// Points out an unprotected variable passed to a script chosen at run time. If that script declares the
/// parameter protected, the engine ends the run; the engine decides that itself, with or without this rule.
/// </summary>
public sealed partial class DynamicScriptProtectionRule : ILintRule
{
    public const string DiagnosticCode = "SEC-DYNAMIC-SCRIPT-PROTECTION";

    public string Name => "DynamicScriptProtection";
    public string Description => "Suggests protecting a variable before it is passed to a script chosen at run time.";

    public Task<IEnumerable<LintResult>> AnalyzeAsync(Script script, ILintContext context)
    {
        var isProtected = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var declare in script.Statements.OfType<DeclareStatement>())
            isProtected[declare.VariableName] = declare.IsProtected;

        var results = new List<LintResult>();
        foreach (var run in RunScriptDependencyPreflightRule.FindRunScripts(script.Statements))
        {
            if (run.PathExpression is LiteralExpression) continue;
            var names = run.Parameters
                .SelectMany(p => VariableName().Matches(p.Value.ToSql()).Select(m => m.Value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(name => isProtected.TryGetValue(name, out var known) && !known)
                .ToList();
            if (names.Count == 0) continue;
            results.Add(new LintResult
            {
                RuleName = Name,
                Code = DiagnosticCode,
                Severity = LintSeverity.Info,
                Message = $"{string.Join(", ", names)} is passed to a script chosen at run time. If that script declares the parameter " +
                    "protected, the run is stopped. For a value that must stay hidden, do this: " +
                    "Declare the source protected in the caller before passing it to a dynamically selected script.",
                LineNumber = run.Line,
                ColumnNumber = run.Column
            });
        }
        return Task.FromResult<IEnumerable<LintResult>>(results);
    }

    [GeneratedRegex(@"(?<!@)@\w+", RegexOptions.CultureInvariant)]
    private static partial Regex VariableName();
}
