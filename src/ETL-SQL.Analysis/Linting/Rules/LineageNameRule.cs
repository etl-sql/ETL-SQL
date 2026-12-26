using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;

namespace ETL_SQL.Analysis.Linting.Rules;

/// <summary>Warns about a LINEAGE_NAME that shows the server of its connection or looks like a connection string.</summary>
public class LineageNameRule : ILintRule
{
    public string Name => "LineageName";
    public string Description => "Warns when a LINEAGE_NAME shows the server of its connection or looks like a connection string.";

    public Task<IEnumerable<LintResult>> AnalyzeAsync(Script script, ILintContext context)
    {
        var results = new List<LintResult>();
        foreach (var statement in script.Statements.SelectMany(ConnectionTransportSecurityRule.Flatten))
        {
            var (alias, type, target, options) = statement switch
            {
                CreateConnectionStatement s => (s.ConnectionName, s.ConnectionType, s.TargetExpression, s.Options),
                AlterConnectionStatement s => (s.ConnectionName, s.ConnectionType, s.TargetExpression, s.Options),
                _ => default
            };
            if (options == null) continue;

            var literals = options.Where(o => Text(o.Value) != null)
                .ToDictionary(o => o.Key, o => Text(o.Value)!, StringComparer.OrdinalIgnoreCase);
            if (LineageName.WarningFor(alias, literals.GetValueOrDefault(LineageName.Option), LineageName.ServersIn(type, Text(target), literals)) is not { } warning)
                continue;
            results.Add(new LintResult
            {
                RuleName = Name,
                Severity = LintSeverity.Warning,
                Message = warning,
                LineNumber = statement.Line,
                ColumnNumber = statement.Column
            });
        }
        return Task.FromResult<IEnumerable<LintResult>>(results);
    }

    private static string? Text(Expression? expression) => expression is LiteralExpression { Value: string text } && !CryptoUtils.IsEncrypted(text) ? text : null;
}
