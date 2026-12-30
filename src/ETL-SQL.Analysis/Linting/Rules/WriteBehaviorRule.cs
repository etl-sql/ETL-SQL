using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Services;
using ETL_SQL.Data;

namespace ETL_SQL.Analysis.Linting.Rules;

/// <summary>
/// #343: says what a statement that replaces or changes data will do to its destination. The answer comes from the
/// connector's <see cref="WriteContract"/>, so this rule names no connector and a new one needs no change here.
/// </summary>
public class WriteBehaviorRule : ILintRule
{
    public const string FullRewrite = "FULL_REWRITE";
    public const string NotSupported = "WRITE_NOT_SUPPORTED";
    public const string PartialReplace = "PARTIAL_REPLACE";

    public string Name => "WriteBehavior";
    public string Description => "Reports an error for a statement that its destination never runs, and warns when a write can be costly or lose data.";

    public Task<IEnumerable<LintResult>> AnalyzeAsync(Script script, ILintContext context)
    {
        var results = new List<LintResult>();
        var statements = ScriptTextEditing.Flatten(script.Statements).ToList();
        // The body of EXECUTE ... BEGIN ... END runs in the other system, not through the connector's writes.
        var remote = new HashSet<object>(
            statements.OfType<ExecuteRemoteBlockStatement>().SelectMany(block => ScriptTextEditing.Flatten([block.Body])),
            ReferenceEqualityComparer.Instance);
        var connections = new Dictionary<string, CreateConnectionStatement>(StringComparer.OrdinalIgnoreCase);
        // Which of several definitions applies is known only when the script runs.
        var definedTwice = statements.Where(statement => !remote.Contains(statement))
            .Select(statement => (statement as CreateConnectionStatement)?.ConnectionName ?? (statement as AlterConnectionStatement)?.ConnectionName)
            .OfType<string>().GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var statement in statements)
        {
            if (remote.Contains(statement)) continue;
            switch (statement)
            {
                case CreateConnectionStatement connection:
                    connections[connection.ConnectionName] = connection;
                    break;
                case MergeStatement merge:
                    CheckChange(merge, "MERGE", merge.TargetTable, WriteAction.Merge, NativeChanges.Merge,
                        [merge.SourceTable.ConnectionName ?? merge.SourceTable.TableName]);
                    break;
                case UpdateStatement update:
                    CheckChange(update, "UPDATE", update.TargetTable, WriteAction.UpdateAndDelete, NativeChanges.UpdateAndDelete,
                        OtherConnections(update.Joins?.Select(join => join.Table).Append(update.FromTable) ?? [update.FromTable],
                            update.Assignments.Select(assignment => assignment.Value).Append(update.WhereClause)));
                    break;
                case DeleteStatement delete:
                    CheckChange(delete, "DELETE", delete.TargetTable, WriteAction.UpdateAndDelete, NativeChanges.UpdateAndDelete,
                        OtherConnections([], [delete.WhereClause]));
                    break;
                case TransformStatement transform:
                    CheckReplace(transform, "TRANSFORM", transform.TargetTable);
                    break;
                default:
                    if (IntoTable(statement) is { } into) CheckReplace(statement, "SELECT INTO", into);
                    break;
            }
        }
        return Task.FromResult<IEnumerable<LintResult>>(results);

        void CheckChange(Statement statement, string verb, TableReference target, WriteAction action, NativeChanges native, IEnumerable<string> reads)
        {
            var connection = target.ConnectionName ?? target.TableName;
            var contract = ContractOf(connection);
            // The database does the work itself when it holds everything that the statement reads.
            var runsThere = contract?.Native.HasFlag(native) == true && reads.All(name => name.Equals(connection, StringComparison.OrdinalIgnoreCase));
            if (runsThere && contract!.Change == ChangeMethod.NotSupported) return;
            if (contract?.Change == ChangeMethod.NotSupported && contract.RefusalOf("", action) == null)
            {
                Add(statement, NotSupported, $"{verb} on '{target}' will fail: this type of connection cannot change data that it holds.", NeverWorks(target));
                return;
            }
            var notices = contract?.Notices.Where(notice => notice.Action.HasFlag(action)).ToList() ?? [];
            AddNotices(statement, verb, target, notices);
            if (notices.Any(notice => notice.Level == NoticeLevel.Refused)) return;

            // MERGE still holds both sides in memory to match them.
            if (runsThere || contract?.Change == ChangeMethod.ByRow && action != WriteAction.Merge) return;
            Add(statement, FullRewrite,
                $"{verb} on '{target}' currently fully materializes the match set and is not certified as a bounded large-data operation. "
                + "Use selective predicates, batch the mutation, or stage candidate rows before running at large scale."
                + contract?.Change switch
                {
                    ChangeMethod.CheckedRewrite => " All rows are written back, and the run stops if someone else changed them meanwhile.",
                    ChangeMethod.Rewrite => " All rows are written back, and a change that someone else makes meanwhile is lost.",
                    _ => ""
                });
        }

        void CheckReplace(Statement statement, string verb, TableReference target)
        {
            if (ContractOf(target.ConnectionName ?? target.TableName) is not { } contract) return;
            if (contract.Replace == ReplaceMethod.NotSupported && contract.RefusalOf("", WriteAction.Replace) == null)
                Add(statement, NotSupported, $"{verb} '{target}' will fail: ETL-SQL cannot replace what this type of connection holds. INSERT adds rows, where the connection accepts them.", NeverWorks(target));
            else if (contract.Replace == ReplaceMethod.EmptyThenFill)
                Add(statement, PartialReplace, $"{verb} empties '{target}' before it writes the new rows. If the run fails part way, the old rows are gone. Write to a new table first if you need to keep them.");
            AddNotices(statement, verb, target, contract.Notices.Where(notice => notice.Action.HasFlag(WriteAction.Replace)));
        }

        WriteContract? ContractOf(string name)
        {
            if (name.StartsWith('#')) return null;
            connections.TryGetValue(name, out var created);
            var type = created?.ConnectionType ?? context.Metadata?.GetConnectionType(name);
            if (string.IsNullOrEmpty(type) || context.Connectors?.GetConnector(type) is not { } connector) return null;
            var contract = connector.DescribeWrites(KnownOptions(created));
            return contract.Replace == ReplaceMethod.Undeclared || contract.Change == ChangeMethod.Undeclared ? null : contract;
        }

        void AddNotices(Statement statement, string verb, TableReference target, IEnumerable<WriteNotice> notices)
        {
            foreach (var notice in notices)
                Add(statement, notice.Code, $"{verb} on '{target}': {notice.Text}{(notice.Instead == null ? "" : " " + notice.Instead)}",
                    notice.Level == NoticeLevel.Refused ? NeverWorks(target) : LintSeverity.Warning);
        }

        // COMPAT_BREAK: 0.25 — such a statement was a warning, so the run started and failed there (#633).
        LintSeverity NeverWorks(TableReference target) =>
            definedTwice.Contains(target.ConnectionName ?? target.TableName) ? LintSeverity.Warning : LintSeverity.Error;

        void Add(Statement statement, string code, string message, LintSeverity severity = LintSeverity.Warning) => results.Add(new LintResult
        {
            RuleName = Name,
            Code = code,
            Severity = severity,
            Message = message,
            LineNumber = statement.Line,
            ColumnNumber = statement.Column
        });
    }

    private static TableReference? IntoTable(Statement statement) => statement switch
    {
        SelectStatement select => select.IntoTable,
        SetOperationStatement set => IntoTable(set.Left),
        _ => null
    };

    /// <summary>The connections that a statement reads besides its target.</summary>
    private static IEnumerable<string> OtherConnections(IEnumerable<TableReference?> tables, IEnumerable<Expression?> expressions)
    {
        foreach (var table in tables)
        {
            if (table == null) continue;
            if (table.Subquery == null) yield return table.ConnectionName ?? table.TableName;
            else foreach (var name in table.Subquery.GetSourceTables()) yield return name.Split('.')[0];
        }
        foreach (var query in expressions.SelectMany(ScriptTextEditing.EnumerateSubqueries))
            foreach (var name in query.GetSourceTables()) yield return name.Split('.')[0];
    }

    /// <summary>The options whose value is written in the script. One that is computed at run time is left out.</summary>
    private static Dictionary<string, string> KnownOptions(CreateConnectionStatement? connection)
    {
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in connection?.Options ?? [])
        {
            if (value is LiteralExpression { Value: { } literal }) known[name] = Convert.ToString(literal, System.Globalization.CultureInfo.InvariantCulture) ?? "";
            else if (value is IdentifierExpression identifier && !identifier.Name.StartsWith('@')) known[name] = identifier.Name;
        }
        return known;
    }
}
