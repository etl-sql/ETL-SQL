using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core;

namespace ETL_SQL.Analysis.Linting.Rules;

/// <summary>
/// Reports an <c>ASSERT JOB</c> with <c>ROWS_WRITTEN</c> or <c>ROWS_QUARANTINED</c> placed
/// lexically inside a <c>BEGIN TRANSACTION ... COMMIT</c> block (issue #166 / DESIGN-166a D-2, V-38).
/// Those metrics are committed-only, so inside an open transaction they always evaluate as
/// <c>unevaluated: pending</c>.
/// </summary>
public sealed class AssertJobWriteMetricInTransactionRule : ILintRule
{
    public string Name => "AssertJobWriteMetricInTransaction";

    public string Description =>
        "Warns when ASSERT JOB ROWS_WRITTEN/ROWS_QUARANTINED sits lexically inside an open BEGIN TRANSACTION block.";

    public Task<IEnumerable<LintResult>> AnalyzeAsync(Script script, ILintContext context)
    {
        var results = new List<LintResult>();
        int depth = 0;
        Walk(script.Statements, ref depth, results);
        return Task.FromResult<IEnumerable<LintResult>>(results);
    }

    private void Walk(IEnumerable<Statement?>? statements, ref int depth, List<LintResult> results)
    {
        if (statements == null) return;
        foreach (var stmt in statements)
        {
            switch (stmt)
            {
                case null:
                    break;
                case BeginTransactionStatement:
                    depth++;
                    break;
                case CommitTransactionStatement:
                    if (depth > 0) depth--;
                    break;
                case RollbackTransactionStatement:
                    depth = 0;
                    break;
                case AssertJobStatement assert when depth > 0:
                    foreach (var predicate in assert.Predicates.Where(p =>
                        p.Metric is JobMetricKind.RowsWritten or JobMetricKind.RowsQuarantined))
                    {
                        results.Add(new LintResult
                        {
                            RuleName = Name,
                            Severity = LintSeverity.Warning,
                            Message = $"ASSERT JOB {assert.JobName}: '{predicate.Describe()}' is inside an open transaction. "
                                + "Write metrics are committed-only and will evaluate as pending here. "
                                + "Use ASSERT / @@ROWCOUNT for pre-commit checks, and place ASSERT JOB after COMMIT.",
                            LineNumber = assert.Line,
                            ColumnNumber = assert.Column,
                        });
                    }
                    break;
                case BlockStatement block:
                    Walk(block.Statements, ref depth, results);
                    break;
                case IfStatement ifStmt:
                    var ifDepth = depth;
                    Walk([ifStmt.IfBody], ref ifDepth, results);
                    foreach (var ei in ifStmt.ElseIfClauses ?? [])
                    {
                        var eiDepth = depth;
                        Walk([ei.Body], ref eiDepth, results);
                    }
                    var elseDepth = depth;
                    Walk([ifStmt.ElseBody], ref elseDepth, results);
                    break;
                case WhileStatement w:
                    var wDepth = depth;
                    Walk([w.Body], ref wDepth, results);
                    break;
                case ForStatement f:
                    var fDepth = depth;
                    Walk([f.Body], ref fDepth, results);
                    break;
                case ForeachStatement fe:
                    var feDepth = depth;
                    Walk([fe.Body], ref feDepth, results);
                    break;
                case TryCatchStatement tc:
                    var tryDepth = depth;
                    Walk([tc.TryBody], ref tryDepth, results);
                    var catchDepth = depth;
                    Walk([tc.CatchBody], ref catchDepth, results);
                    break;
            }
        }
    }
}
