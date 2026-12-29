using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ETL_SQL.Analysis.Linting.Rules;

/// <summary>
/// Flags connections whose transport settings can expose credentials or skip the server check
/// (TODO CR02, CR04):
/// <list type="bullet">
/// <item>An <c>SSL_MODE</c> the driver does not know is an error; the run refuses it.</item>
/// <item>An <c>SSL_MODE</c> that does not verify the server (Postgres Disable, Allow, Prefer; MySQL
/// None, Disabled, Preferred) is noted.</item>
/// <item>FTP with a login and no TLS is an error unless <c>ALLOW_PLAINTEXT_AUTH = ON</c>, which is a
/// warning. SMTP with a login and <c>ALLOW_PLAINTEXT_AUTH = ON</c> is a warning.</item>
/// </list>
/// </summary>
public class ConnectionTransportSecurityRule : ILintRule
{
    public string Name => "ConnectionTransportSecurity";
    public string Description =>
        "Flags unknown or unverified SSL_MODE values, and SMTP or FTP logins that may be sent in clear text.";

    private static readonly string[] PostgresModes = ["Disable", "Allow", "Prefer", "Require", "VerifyCA", "VerifyFull"];
    private static readonly string[] PostgresUnverified = ["Disable", "Allow", "Prefer"];
    private static readonly string[] MySqlModes = ["None", "Disabled", "Preferred", "Required", "VerifyCA", "VerifyFull"];
    private static readonly string[] MySqlUnverified = ["None", "Disabled", "Preferred"];

    public Task<IEnumerable<LintResult>> AnalyzeAsync(Script script, ILintContext context)
    {
        var results = new List<LintResult>();
        foreach (var conn in script.Statements.SelectMany(Flatten).OfType<CreateConnectionStatement>())
            Check(conn, results);
        return Task.FromResult<IEnumerable<LintResult>>(results);
    }

    /// <summary>The statement and every statement in its blocks.</summary>
    internal static IEnumerable<Statement> Flatten(Statement statement)
    {
        yield return statement;
        IEnumerable<Statement?> children = statement switch
        {
            BlockStatement block => block.Statements,
            IfStatement s => new[] { s.IfBody, s.ElseBody }.Concat(s.ElseIfClauses?.Select(c => c.Body) ?? []),
            WhileStatement s => [s.Body],
            ForStatement s => [s.Body],
            ForeachStatement s => [s.Body],
            TryCatchStatement s => [s.TryBody, s.CatchBody],
            _ => [],
        };
        foreach (var child in children)
            if (child != null)
                foreach (var nested in Flatten(child)) yield return nested;
    }

    private void Check(CreateConnectionStatement conn, List<LintResult> results)
    {
        if (conn.ConnectionType == null || conn.Options == null) return;
        var options = new Dictionary<string, Expression>(conn.Options, StringComparer.OrdinalIgnoreCase);
        string? Literal(string key) =>
            options.TryGetValue(key, out var expr) && expr is LiteralExpression lit ? lit.Value?.ToString() : null;
        bool Present(string key) => options.ContainsKey(key);
        bool IsOn(string key) => Literal(key)?.Trim().ToUpperInvariant() is "ON" or "TRUE" or "1" or "YES";

        switch (conn.ConnectionType.ToUpperInvariant())
        {
            case "POSTGRES" or "POSTGRESQL" or "NPSQL":
                CheckSslMode(conn, Literal("SSL_MODE"), PostgresModes, PostgresUnverified, results);
                break;
            case "MYSQL" or "MARIADB":
                CheckSslMode(conn, Literal("SSL_MODE"), MySqlModes, MySqlUnverified, results);
                break;
            case "SMTP":
                if ((Present("USERNAME") || Present("USER")) && Present("PASSWORD") && IsOn("ALLOW_PLAINTEXT_AUTH"))
                    Add(conn, results, LintSeverity.Warning,
                        "ALLOW_PLAINTEXT_AUTH = ON lets the SMTP login travel in clear text when the server offers no STARTTLS. " +
                        "Remove it once the server supports TLS.");
                break;
            case "FTP":
                var user = Literal("USER") ?? Literal("USERNAME");
                var anonymous = string.IsNullOrWhiteSpace(user) && !Present("USER") && !Present("USERNAME")
                    || user?.Trim().ToUpperInvariant() is "" or "ANONYMOUS" or "FTP";
                var tls = Literal("USE_SSL")?.Trim().ToUpperInvariant() is "ON" or "TRUE" or "EXPLICIT" or "IMPLICIT";
                if (anonymous || tls) break;
                if (IsOn("ALLOW_PLAINTEXT_AUTH"))
                    Add(conn, results, LintSeverity.Warning,
                        "ALLOW_PLAINTEXT_AUTH = ON sends the FTP USER and PASSWORD in clear text. Use USE_SSL = 'EXPLICIT' when the server supports FTPS.");
                else
                    Add(conn, results, LintSeverity.Error,
                        "FTP with USER and PASSWORD needs TLS: set USE_SSL = 'EXPLICIT' (or 'IMPLICIT'). " +
                        "If the server cannot do TLS, ALLOW_PLAINTEXT_AUTH = ON sends the login in clear text.");
                break;
        }
    }

    private void CheckSslMode(CreateConnectionStatement conn, string? value, string[] modes, string[] unverified,
        List<LintResult> results)
    {
        if (value == null) return;
        var wanted = value.Replace("-", "").Replace("_", "").Trim();
        var mode = modes.FirstOrDefault(m => string.Equals(m, wanted, StringComparison.OrdinalIgnoreCase));
        if (mode == null)
            Add(conn, results, LintSeverity.Error,
                $"SSL_MODE '{value}' is not a known mode, so the connection will fail. Use one of: {string.Join(", ", modes)}.");
        else if (unverified.Contains(mode))
            Add(conn, results, LintSeverity.Info,
                $"SSL_MODE '{mode}' does not check the server's certificate, and may not use TLS at all. " +
                "Use VerifyFull (or Require at least) for connections that cross a network you do not control.");
    }

    private void Add(CreateConnectionStatement conn, List<LintResult> results, LintSeverity severity, string message) =>
        results.Add(new LintResult
        {
            RuleName = Name,
            Severity = severity,
            Message = $"Connection '{conn.ConnectionName}': {message}",
            LineNumber = conn.Line,
            ColumnNumber = conn.Column,
        });
}
