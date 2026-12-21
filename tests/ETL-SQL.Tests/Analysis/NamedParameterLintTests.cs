using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.Core.Parser;
using Xunit;

namespace ETL_SQL.Tests.Analysis;

public sealed class NamedParameterLintTests
{
    private static async Task<LintResult[]> LintAsync(string sql)
    {
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        var rule = new PushdownValidationRule();
        var results = await rule.AnalyzeAsync(script, new DefaultLintContext());
        return results.ToArray();
    }

    [Fact]
    public async Task FlagsUnknownAndUnusedNamedParametersInLiteralBlock()
    {
        const string sql = """
            CREATE CONNECTION db AS POSTGRES('Host=localhost');
            DECLARE @minId INT = 10;
            EXECUTE db WITH (minId = @minId, unusedParam = 'x')
            BEGIN
                SELECT * FROM items WHERE id > ?minId AND tag = ?missing;
            END
            """;

        var results = await LintAsync(sql);

        Assert.Contains(results, r =>
            r.Severity == LintSeverity.Error &&
            r.Message.Contains("Unknown named parameter '?missing'"));
        Assert.Contains(results, r =>
            r.Severity == LintSeverity.Error &&
            r.Message.Contains("Unused named parameter 'unusedParam'"));
    }

    [Fact]
    public async Task ValidNamedParameters_ProduceNoNamedParameterErrors_AndIgnoreQuotedText()
    {
        const string sql = """
            CREATE CONNECTION db AS POSTGRES('Host=localhost');
            DECLARE @minId INT = 10;
            EXECUTE db WITH (minId = @minId)
            BEGIN
                -- ?commentedOut
                SELECT '?inString', $$?inDollarQuote$$ FROM items WHERE id > ?MINID;
            END
            """;

        var results = await LintAsync(sql);

        Assert.DoesNotContain(results, r =>
            r.Severity == LintSeverity.Error &&
            (r.Message.Contains("Unknown named parameter") || r.Message.Contains("Unused named parameter")));
    }

    [Fact]
    public async Task FlagsUnknownAndUnusedNamedParametersInLiteralExecAt()
    {
        const string sql = """
            CREATE CONNECTION db AS SQLITE('Data Source=:memory:');
            EXEC ('SELECT ?missing') AT db WITH (a = 1);
            """;

        var results = await LintAsync(sql);

        Assert.Contains(results, r =>
            r.Severity == LintSeverity.Error &&
            r.Message.Contains("Unknown named parameter '?missing'"));
        Assert.Contains(results, r =>
            r.Severity == LintSeverity.Error &&
            r.Message.Contains("Unused named parameter 'a'"));
    }
}
