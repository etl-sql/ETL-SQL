using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.App;
using ETL_SQL.Core.Functions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Parser = ETL_SQL.Core.Parser.Parser;

namespace ETL_SQL.Tests.Analysis;

public class FunctionArgumentCountRuleTests
{
    private static readonly IFunctionRegistry s_functions =
        DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>().FunctionRegistry;

    private static async Task<List<LintResult>> LintAsync(string sql) =>
        (await new FunctionArgumentCountRule { Functions = s_functions }
            .AnalyzeAsync(new Parser(new Lexer(sql).Tokenize(), sql).Parse(), new DefaultLintContext())).ToList();

    [Theory]
    [InlineData("SELECT UPPER('a', 'b');")]
    [InlineData("SELECT 1 AS a INTO #t; SELECT a FROM #t WHERE LTRIM(a, 'x') = 'a';")]
    [InlineData("SELECT * FROM (SELECT ABS(1, 2) AS a) AS q;")]
    [InlineData("IF 1 = 1 BEGIN DECLARE @x INT = ABS(1, 2); END")]
    [InlineData("SELECT CASE WHEN EXISTS (SELECT 1 AS a WHERE ABS(1, 2) = 1) THEN 1 ELSE 0 END AS a;")]
    public async Task A_wrong_number_is_reported_once(string sql)
    {
        var result = Assert.Single(await LintAsync(sql));
        Assert.Equal(LintSeverity.Warning, result.Severity);
        Assert.Contains("takes 1 argument, and the call has 2.", result.Message);
        Assert.True(result.LineNumber > 0);
    }

    [Theory]
    [InlineData("SELECT UPPER('a') AS a, COALESCE(NULL, 1, 2, 3) AS b, COUNT(*) AS c, GETDATE() AS d;")]
    [InlineData("SELECT LTRIM(name, 'x') AS a FROM db.dbo.people;")]
    [InlineData("SELECT NOT_A_FUNCTION(1, 2, 3) AS a;")]
    public async Task Other_calls_are_not_reported(string sql) => Assert.Empty(await LintAsync(sql));

    [Fact]
    public async Task The_samples_and_the_reference_have_no_wrong_calls()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "AGENTS.md"))) root = root.Parent;
        Assert.NotNull(root);
        var scripts = Directory.GetFiles(Path.Combine(root.FullName, "samples"), "*.etlsql", SearchOption.AllDirectories);
        Assert.NotEmpty(scripts);
        var wrong = new List<string>();
        foreach (var script in scripts)
            wrong.AddRange((await LintAsync(await File.ReadAllTextAsync(script))).Select(r => $"{Path.GetFileName(script)}:{r.LineNumber} {r.Message}"));
        foreach (var page in Directory.GetFiles(Path.Combine(root.FullName, "docs", "reference"), "*.md", SearchOption.AllDirectories))
        {
            foreach (System.Text.RegularExpressions.Match example in System.Text.RegularExpressions.Regex.Matches(await File.ReadAllTextAsync(page), @"```sql\r?\n(.*?)```", System.Text.RegularExpressions.RegexOptions.Singleline))
            {
                // The syntax section names the arguments instead of giving them.
                if (!example.Groups[1].Value.Contains(';')) continue;
                wrong.AddRange((await LintAsync(example.Groups[1].Value)).Select(r => $"{Path.GetFileName(page)} {r.Message}"));
            }
        }
        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
    }

    [Fact]
    public void The_editors_give_the_rule_its_functions()
    {
        var services = new ServiceCollection().AddSingleton(s_functions).BuildServiceProvider();
        Assert.True(LinterFactory.CreateWithAllRules(services).HasRuleOfType(typeof(FunctionArgumentCountRule)));
    }
}
