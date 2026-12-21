using System;
using System.Linq;
using System.Text.RegularExpressions;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Parser;

namespace ETL_SQL.Core.Formatting;
/// <summary>
/// Statement text for diagnostics: profile metrics (<c>SHOW PROFILE</c>, <c>eng.profile</c>, the CLI
/// <c>--json</c>/<c>--perf</c> packets, the REPL and TUI performance views) and verbose execution logs.
/// </summary>
/// <remarks>
/// A protected value (<c>ENCRYPTED</c>, its aliases <c>SECRET</c> and <c>SENSITIVE</c>, or the
/// <c>PASSWORD</c> modifier) must not reach these surfaces through the statement that assigns it,
/// whatever the variable is called. The AST says which statements those are, so this masks the value
/// written by a protected <c>DECLARE</c>, a <c>SET</c> to a protected variable,
/// <c>USE PASSWORD</c>, the values passed to <c>RUN SCRIPT</c>, and <c>EXEC</c> text that declares protection, then applies <see cref="SecretRedactor.Redact"/> to the result. It does not
/// follow a protected value through expressions: a statement the developer writes to show a value
/// (<c>SELECT @v</c>, <c>PRINT 'x' + @v</c>) keeps its own text and its results.
/// </remarks>
public static partial class StatementDiagnosticFormatter
{
    /// <summary>The literal written in place of a protected value.</summary>
    public const string MaskedLiteral = "'" + SecretRedactor.Mask + "'";

    /// <param name="statement">The statement to describe.</param>
    /// <param name="isProtectedVariable">True for a variable declared protected; decides whether a
    /// <c>SET</c> assigns a protected value. Without it, a <c>SET</c> is masked only by
    /// <see cref="SecretRedactor.Redact"/>.</param>
    public static string Format(Statement statement, Func<string, bool>? isProtectedVariable = null)
    {
        ArgumentNullException.ThrowIfNull(statement);
        var text = statement switch
        {
            DeclareStatement d when d.IsProtected && d.InitialValue != null
                => AstSerializer.FormatDeclare(d, maskInitialValue: true),
            SetVariableStatement s when isProtectedVariable != null && isProtectedVariable(RootVariable(s))
                => $"SET {s.Target.ToSql()} = {MaskedLiteral};",
            UsePasswordStatement u => u.ToSql(mask: true),
            // The callee decides whether a parameter is protected, and may not have been read yet.
            RunScriptStatement r when r.Parameters.Any(p => HoldsValue(p.Value)) => new RunScriptStatement(r.PathExpression,
                [.. r.Parameters.Select(p => HoldsValue(p.Value) ? p with { Value = Masked } : p)]).ToSql(),
            ExecStatement e when MayDeclareProtected(e.SqlExpression) => $"EXEC ({MaskedLiteral});",
            CreateSetsStatement c when isProtectedVariable != null => new CreateSetsStatement(c.Name,
                [.. c.Assignments.Select(a => isProtectedVariable("@" + a.VariableName) ? new SetsAssignment(a.VariableName, Masked) : a)],
                c.WithPrompt).ToSql(),
            _ => statement.ToSql()
        };
        return SecretRedactor.Redact(text) ?? string.Empty;
    }

    private static readonly LiteralExpression Masked = new(SecretRedactor.Mask, TokenType.STRING_LITERAL);

    /// <summary>True unless the expression only names a variable or column, which shows no value.</summary>
    private static bool HoldsValue(Expression expression) => expression is not (VariableExpression or IdentifierExpression);

    /// <summary>True for code text that declares or sets protection, so it can contain the value too.</summary>
    private static bool MayDeclareProtected(Expression code) => ProtectionWord().IsMatch(code.ToSql());

    [GeneratedRegex(@"\b(SECRET|SENSITIVE|ENCRYPTED|PASSWORD)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProtectionWord();

    /// <summary>The variable a SET writes: <c>@v</c> for both <c>SET @v = ...</c> and <c>SET @v.key = ...</c>.</summary>
    private static string RootVariable(SetVariableStatement s)
    {
        var name = s.VariableName;
        var dot = name.IndexOf('.');
        return dot > 0 ? name[..dot] : name;
    }
}
