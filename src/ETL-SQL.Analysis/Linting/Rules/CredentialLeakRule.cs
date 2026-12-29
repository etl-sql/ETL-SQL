using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ETL_SQL.Analysis.Linting.Rules;
/// <summary>
/// SEC-4: Warns when a PRINT, SEND EMAIL, or RAISERROR statement references a variable that likely contains credentials.
/// Detection is based on variable names containing keywords (e.g. @password) or variables declared as ENCRYPTED.
/// </summary>
public class CredentialLeakRule : ILintRule
{
    private readonly string[] _sensitiveKeywords;

    // Same shape the engine's string interpolation accepts.
    private static readonly Regex InterpolationPattern = new(@"\$\{(@?[a-zA-Z_][a-zA-Z0-9_]*)\}", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly string[] DefaultKeywords = { "password", "secret", "token", "key", "pwd", "apikey", "connectionstring", "conn", "connection", "accesskey", "bearer", "auth", "cert", "privatekey", "passphrase", "pat", "credential", "auth_type", "accountkey", "sshkey", "fingerprint", "access_token", "refresh_token", "client_secret", "client_id", "credentials", "authorization", "proxy_info", "keyfile", "hostkey" };

    public CredentialLeakRule() : this(null) { }

    public CredentialLeakRule(IEnumerable<string>? customKeywords = null)
    {
        _sensitiveKeywords = customKeywords?.ToArray() ?? DefaultKeywords;
    }

    public string Name => "CredentialLeak";
    public string Description => "Detects potential credential leaks in output statements (PRINT, EMAIL, RAISERROR).";

    public Task<IEnumerable<LintResult>> AnalyzeAsync(Script script, ILintContext context)
    {
        var results = new List<LintResult>();
        var scopes = new Stack<Dictionary<string, bool>>();
        scopes.Push(new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase));

        foreach (var statement in script.Statements)
        {
            AnalyzeStatement(statement, scopes, results);
        }

        return Task.FromResult<IEnumerable<LintResult>>(results);
    }

    // Short/ambiguous abbreviations that must match a whole identifier segment (split on '_' and
    // camelCase boundaries) so unrelated names like @map_path, @pattern, or @author do not match
    // "pat" or "auth", while @pat, @github_pat, and @myPat still match.
    private static readonly HashSet<string> SegmentMatchedKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "pat", "pwd", "conn", "auth", "cert"
    };

    private static readonly Regex IdentifierSegmentPattern = new(
        @"[A-Z]+(?=[A-Z][a-z]|$)|[A-Z]?[a-z]+|\d+",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private bool IsNameSensitive(string variableName)
    {
        var trimmed = variableName.TrimStart('@');
        if (string.IsNullOrEmpty(trimmed)) return false;

        string[]? segments = null;
        foreach (var keyword in _sensitiveKeywords)
        {
            if (SegmentMatchedKeywords.Contains(keyword))
            {
                segments ??= IdentifierSegmentPattern.Matches(trimmed)
                    .Select(m => m.Value)
                    .ToArray();
                if (segments.Any(s => string.Equals(s, keyword, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            else if (trimmed.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private void AnalyzeStatement(Statement statement, Stack<Dictionary<string, bool>> scopes, List<LintResult> results)
    {
        if (statement is DeclareStatement declare)
        {
            bool isSensitive = declare.IsProtected || IsNameSensitive(declare.VariableName);
            var scope = scopes.Peek();
            scope[declare.VariableName] = isSensitive;
            if (declare.IsProtected) scope[DeclaredProtectedKey(declare.VariableName)] = true;
            else scope.Remove(DeclaredProtectedKey(declare.VariableName));
        }
        else if (statement is PrintStatement print)
        {
            foreach (var expr in print.Arguments) CheckLeak(expr, print, scopes, results, "PRINT");
            if (print.ShowTimestamp != null) CheckLeak(print.ShowTimestamp, print, scopes, results, "PRINT");
            if (print.TimestampFormat != null) CheckLeak(print.TimestampFormat, print, scopes, results, "PRINT");
        }
        else if (statement is EmailStatement email)
        {
            CheckLeak(email.Body, email, scopes, results, "SEND EMAIL body");
            CheckLeak(email.Subject, email, scopes, results, "SEND EMAIL subject");
        }
        else if (statement is RaiseErrorStatement raise)
        {
            CheckLeak(raise.Message, raise, scopes, results, "RAISERROR message");
            foreach (var p in raise.Parameters)
            {
                CheckLeak(p, raise, scopes, results, "RAISERROR parameter");
            }
        }
        else if (statement is ExecStatement exec)
        {
            CheckLeak(exec.SqlExpression, exec, scopes, results, "EXECUTE/dynamic SQL");
            foreach (var p in exec.Parameters)
            {
                CheckLeak(p, exec, scopes, results, "EXEC parameter");
            }
            foreach (var p in exec.NamedParameters)
            {
                CheckLeak(p.Value, exec, scopes, results, $"EXEC parameter '{p.Name}'");
            }
        }
        else if (statement is ExecutePushdownStatement pushdown)
        {
            // Pushdown SQL text is often a string literal, but we should check it for sensitive variables
            CheckSqlTextLeak(pushdown.SqlText, pushdown, scopes, results, "EXECUTE pushdown SQL text");

            foreach (var p in pushdown.Parameters)
            {
                CheckLeak(p, pushdown, scopes, results, "EXECUTE pushdown parameter");
            }
            foreach (var p in pushdown.NamedParameters)
            {
                CheckLeak(p.Value, pushdown, scopes, results, $"EXECUTE pushdown parameter '{p.Name}'");
            }
        }
        else if (statement is SetVariableStatement setStmt)
        {
            // SEC-4: Taint tracking - if RHS has sensitive variables, LHS becomes sensitive
            string? targetVarName = null;
            if (setStmt.Target is VariableExpression v) targetVarName = v.Name;
            else if (setStmt.Target is MemberAccessExpression ma && ma.Expression is VariableExpression bv) targetVarName = bv.Name;

            if (targetVarName != null)
            {
                bool rhsSensitive = FindSensitiveVariables(setStmt.Value, scopes).Any();
                bool nameSensitive = IsNameSensitive(targetVarName);
                // A variable declared protected stays protected whatever it is assigned; only a
                // variable that is sensitive by taint loses it when assigned a clean value.
                scopes.Peek()[targetVarName] = IsDeclaredProtected(targetVarName, scopes) || rhsSensitive || nameSensitive;
            }
        }
        else if (statement is BlockStatement block)
        {
            scopes.Push(new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase));
            foreach (var s in block.Statements) AnalyzeStatement(s, scopes, results);
            scopes.Pop();
        }
        else if (statement is IfStatement ifStmt)
        {
            AnalyzeStatement(ifStmt.IfBody, scopes, results);
            if (ifStmt.ElseIfClauses != null)
            {
                foreach (var ei in ifStmt.ElseIfClauses) AnalyzeStatement(ei.Body, scopes, results);
            }
            if (ifStmt.ElseBody != null) AnalyzeStatement(ifStmt.ElseBody, scopes, results);
        }
        else if (statement is WhileStatement whileStmt)
        {
            AnalyzeStatement(whileStmt.Body, scopes, results);
        }
        else if (statement is ForStatement forStmt)
        {
            scopes.Peek()[forStmt.VariableName] = IsNameSensitive(forStmt.VariableName);
            AnalyzeStatement(forStmt.Body, scopes, results);
        }
        else if (statement is ForeachStatement foreachStmt)
        {
            scopes.Peek()[foreachStmt.VariableName] = IsNameSensitive(foreachStmt.VariableName);
            AnalyzeStatement(foreachStmt.Body, scopes, results);
        }
        else if (statement is TryCatchStatement tryCatch)
        {
            AnalyzeStatement(tryCatch.TryBody, scopes, results);
            AnalyzeStatement(tryCatch.CatchBody, scopes, results);
        }
        else if (statement is ParallelStatement parallel)
        {
            AnalyzeStatement(parallel.Body, scopes, results);
        }
        else if (statement is ParallelForStatement parallelFor)
        {
            scopes.Peek()[parallelFor.VariableName] = IsNameSensitive(parallelFor.VariableName);
            AnalyzeStatement(parallelFor.Body, scopes, results);
        }
    }

    private void CheckLeak(Expression expr, AstNode node, Stack<Dictionary<string, bool>> scopes, List<LintResult> results, string sinkName)
    {
        var sensitiveVars = FindSensitiveVariables(expr, scopes);
        ReportLeaks(sensitiveVars, node, results, sinkName);
    }

    private void CheckSqlTextLeak(string sql, AstNode node, Stack<Dictionary<string, bool>> scopes, List<LintResult> results, string sinkName)
    {
        var detected = new List<string>();
        // Use regex to find potential internal variable mentions in the raw SQL text
        var matches = Regex.Matches(sql, @"@\w+", RegexOptions.None, TimeSpan.FromSeconds(1));
        foreach (Match match in matches)
        {
            if (IsVariableSensitive(match.Value, scopes))
            {
                detected.Add(match.Value);
            }
        }
        ReportLeaks(detected.Distinct().ToList(), node, results, sinkName);
    }

    private void ReportLeaks(List<string> sensitiveVars, AstNode node, List<LintResult> results, string sinkName)
    {
        if (sensitiveVars.Any())
        {
            string varList = string.Join(", ", sensitiveVars);
            results.Add(new LintResult
            {
                RuleName = Name,
                Severity = LintSeverity.Warning,
                Message = $"Potential credential leak: {sinkName} references sensitive variable(s) ({varList}).",
                LineNumber = node.Line,
                ColumnNumber = node.Column
            });
        }
    }

    private List<string> FindSensitiveVariables(Expression expr, Stack<Dictionary<string, bool>> scopes)
    {
        var detected = new List<string>();
        FindSensitiveVariablesRecursive(expr, scopes, detected);
        return detected.Distinct().ToList();
    }

    private void FindSensitiveVariablesRecursive(Expression expr, Stack<Dictionary<string, bool>> scopes, List<string> detected)
    {
        if (expr is VariableExpression varExpr)
        {
            if (IsVariableSensitive(varExpr.Name, scopes))
            {
                detected.Add(varExpr.Name);
            }
        }
        else if (expr is BinaryExpression binary)
        {
            FindSensitiveVariablesRecursive(binary.Left, scopes, detected);
            FindSensitiveVariablesRecursive(binary.Right, scopes, detected);
        }
        else if (expr is UnaryExpression unary)
        {
            FindSensitiveVariablesRecursive(unary.Expression, scopes, detected);
        }
        else if (expr is FunctionCallExpression call)
        {
            foreach (var arg in call.Arguments) FindSensitiveVariablesRecursive(arg, scopes, detected);
        }
        else if (expr is CaseExpression @case)
        {
            foreach (var when in @case.WhenClauses)
            {
                FindSensitiveVariablesRecursive(when.Condition, scopes, detected);
                FindSensitiveVariablesRecursive(when.Result, scopes, detected);
            }
            if (@case.ElseResult != null) FindSensitiveVariablesRecursive(@case.ElseResult, scopes, detected);
        }
        else if (expr is LiteralExpression literal && literal.Value is string s)
        {
            if (s.StartsWith("ENC:", StringComparison.OrdinalIgnoreCase))
                detected.Add("hardcoded 'ENC:' string");
            // The engine interpolates ${@var} / ${var} inside string literals, so the literal
            // carries the variable's value into the sink just as a bare @var would.
            if (s.Contains("${", StringComparison.Ordinal))
            {
                foreach (Match match in InterpolationPattern.Matches(s))
                {
                    var name = match.Groups[1].Value;
                    if (!name.StartsWith('@')) name = "@" + name;
                    if (IsVariableSensitive(name, scopes)) detected.Add(name);
                }
            }
        }
        else if (expr is ListExpression list)
        {
            foreach (var item in list.Items) FindSensitiveVariablesRecursive(item, scopes, detected);
        }
        else if (expr is MemberAccessExpression member)
        {
            FindSensitiveVariablesRecursive(member.Expression, scopes, detected);
        }
        // Add other expression types as needed (Subquery, etc.)
    }

    /// <summary>
    /// The scope entry recording that a variable was declared protected (<c>ENCRYPTED</c>, <c>SECRET</c>,
    /// <c>SENSITIVE</c>, <c>PASSWORD</c>). The control character keeps it apart from variable names.
    /// </summary>
    private static string DeclaredProtectedKey(string name) => "\u0001protected:" + name;

    /// <summary>
    /// True when an enclosing scope declared <paramref name="name"/> protected. A SET inside a nested
    /// block records the variable in that block, so the search does not stop at the first scope that
    /// knows the name; a plain redeclaration that shadows a protected one still counts as protected,
    /// which can only add a warning.
    /// </summary>
    private static bool IsDeclaredProtected(string name, Stack<Dictionary<string, bool>> scopes)
    {
        var key = DeclaredProtectedKey(name);
        return scopes.Any(scope => scope.ContainsKey(key));
    }

    private bool IsVariableSensitive(string name, Stack<Dictionary<string, bool>> scopes)
    {
        foreach (var scope in scopes)
        {
            if (scope.TryGetValue(name, out bool isSensitive))
            {
                return isSensitive;
            }
        }
        // Fallback: keywords check if declaration was missed (though linter usually walks in order)
        return IsNameSensitive(name);
    }
}
