using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Common;

namespace ETL_SQL.Core.Formatting;

public static partial class AstSerializer
{
    /// <summary>
    /// Writes SQL for the supported routine and control-flow nodes, including their bodies.
    /// Use only with trusted ASTs. For logs and profiles use StatementDiagnosticFormatter.
    /// </summary>
    /// <exception cref="NotSupportedException">A statement has no reusable form.</exception>
    public static string FormatReusable(Statement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        StackGuard.Check();
        return statement switch
        {
            CreateProcedureStatement s => FormatCreateProcedure(s, FormatReusable(s.Body)),
            CreateFunctionStatement s => FormatCreateFunction(s, FormatReusable(s.Body)),
            BlockStatement s => $"BEGIN {Statements(s)} END;",
            IfStatement s => FormatBranches(s),
            WhileStatement s => $"WHILE {s.Condition.ToSql()} {FormatReusable(s.Body)}",
            ForStatement s => $"FOR {s.VariableName}" +
                (s.IsStartImplicit ? "" : $" = {s.StartValue.ToSql()}") + $" TO {s.EndValue.ToSql()}" +
                (s.StepValue == null ? "" : $" STEP {s.StepValue.ToSql()}") + $" {FormatReusable(s.Body)}",
            ParallelStatement s => ParallelPrefix(s.ConcurrencyLimit) + FormatReusable(s.Body),
            ParallelForStatement s => ParallelPrefix(s.ConcurrencyLimit) + FormatReusable(
                new ForStatement(s.VariableName, s.StartValue, s.EndValue, s.StepValue, s.Body)
                { IsStartImplicit = s.IsStartImplicit }),
            ForeachStatement s => $"FOREACH {s.VariableName} IN {s.ListExpression.ToSql()} {FormatReusable(s.Body)}",
            TryCatchStatement { TryBody: BlockStatement body, CatchBody: BlockStatement handler } =>
                $"BEGIN TRY {Statements(body)} END TRY BEGIN CATCH {Statements(handler)} END CATCH;",
            PrintStatement or ReturnStatement or SetVariableStatement or BreakStatement or ContinueStatement
                or ExportReportStatement or DeclareStatement { IsProtected: false } => Format(statement),
            _ => throw new NotSupportedException($"No reusable SQL serializer for {statement.GetType().Name}.")
        };
    }

    // A routine name is one identifier, even when it contains a period.
    private static string RoutineName(string name)
    {
        if (!name.Contains('"')) return $"\"{name}\"";
        if (!name.Contains(']')) return $"[{name}]";
        throw new NotSupportedException("The routine name cannot be quoted as one identifier.");
    }

    private static string ParallelPrefix(int limit) => limit > 0 ? $"PARALLEL ({limit}) " : "PARALLEL ";

    private static string Statements(BlockStatement block) =>
        string.Join(" ", block.Statements.Select(FormatReusable));

    private static string FormatBranches(IfStatement branch)
    {
        var parts = new List<string> { $"IF {branch.Condition.ToSql()} {FormatReusable(branch.IfBody)}" };
        if (branch.ElseIfClauses != null)
            foreach (var clause in branch.ElseIfClauses)
                parts.Add($"ELSE IF {clause.Condition.ToSql()} {FormatReusable(clause.Body)}");
        if (branch.ElseBody != null) parts.Add($"ELSE {FormatReusable(branch.ElseBody)}");
        return string.Join(" ", parts);
    }
}
