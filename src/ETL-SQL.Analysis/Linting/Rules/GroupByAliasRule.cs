using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Services;
using ETL_SQL.Core.Functions;

namespace ETL_SQL.Analysis.Linting.Rules;

/// <summary>
/// #396: points out <c>SELECT a % 2 AS a ... GROUP BY a</c>. The query groups by the column, and before 0.24.0 it grouped
/// by the select item.
/// </summary>
public class GroupByAliasRule : ILintRule
{
    public string Name => "GroupByAlias";
    public string Description => "Points out a GROUP BY name that is a column and also the alias of another expression.";

    public Task<IEnumerable<LintResult>> AnalyzeAsync(Script script, ILintContext context)
    {
        var results = new List<LintResult>();
        var statements = ScriptTextEditing.Flatten(script.Statements).ToList();
        foreach (var statement in statements)
            foreach (var select in new FunctionCalls(statement, statements).Selects)
            {
                var keys = (select.GroupBy ?? []).Concat(select.GroupingSet?.GroupSets.SelectMany(set => set) ?? []).OfType<IdentifierExpression>();
                foreach (var key in keys.DistinctBy(key => key.Name, StringComparer.OrdinalIgnoreCase))
                {
                    // An item that reads the name shows that the source has a column with it.
                    var item = select.Columns.FirstOrDefault(column => Same(column.Alias, key.Name)
                        && column.Expression is not IdentifierExpression && column.Expression.GetSourceColumns().Any(name => Same(name, key.Name)));
                    if (item == null) continue;
                    results.Add(new LintResult
                    {
                        RuleName = Name,
                        Message = $"GROUP BY {key.Name} uses the column '{key.Name}', and not the select item {item.Expression.ToSql()}. To group by the item, repeat it in GROUP BY or give it another alias.",
                        Severity = LintSeverity.Info,
                        LineNumber = key.Line > 0 ? key.Line : select.Line,
                        ColumnNumber = key.Line > 0 ? key.Column : select.Column,
                    });
                }
            }
        return Task.FromResult<IEnumerable<LintResult>>(results);
    }

    private static bool Same(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
