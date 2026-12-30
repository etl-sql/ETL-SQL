using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.App;
using ETL_SQL.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Analysis;

/// <summary>#343 part 1a: the editor says what a write will do, from what the connector declares.</summary>
public class WriteBehaviorRuleTests
{
    private const string Connections = """
        CREATE CONNECTION pg AS POSTGRES(CONNECTION_STRING = 'Host=x');
        CREATE CONNECTION ms AS MSSQL(CONNECTION_STRING = 'Server=x');
        CREATE CONNECTION my AS MYSQL(CONNECTION_STRING = 'Server=x');
        CREATE CONNECTION sf AS SNOWFLAKE(CONNECTION_STRING = 'account=x');
        CREATE CONNECTION bq AS BIGQUERY(PROJECT_ID = 'x', DATASET = 'd');
        CREATE CONNECTION mock AS MOCKDB();
        CREATE CONNECTION lite AS SQLITE(PATH = 'x.db');
        CREATE CONNECTION mongo AS MONGODB(CONNECTION_STRING = 'mongodb://x');
        CREATE CONNECTION mongojson AS MONGODB(CONNECTION_STRING = 'mongodb://x', PARSE_JSON_STRINGS = 'ON');
        CREATE CONNECTION neo AS NEO4J(CONNECTION_STRING = 'bolt://x');
        CREATE CONNECTION kafka AS KAFKA(BOOTSTRAP_SERVERS = 'x');
        CREATE CONNECTION csv AS FLATFILE(PATH = 'x.csv');

        """;

    [Theory]
    // The database runs these itself.
    [InlineData("UPDATE pg.t SET a = 1 WHERE id = 1;", "")]
    [InlineData("DELETE FROM pg.t WHERE id IN (SELECT id FROM pg.u);", "")]
    [InlineData("MERGE INTO ms.t AS T USING ms.s AS S ON T.id = S.id WHEN MATCHED THEN UPDATE SET T.a = S.a;", "")]
    // These it cannot, because the rows come from somewhere else, or it has no such statement. MERGE holds both sides in memory.
    [InlineData("DELETE FROM pg.t WHERE id IN (SELECT id FROM #u);", "")]
    [InlineData("MERGE INTO ms.t AS T USING #s AS S ON T.id = S.id WHEN MATCHED THEN UPDATE SET T.a = S.a;", "FULL_REWRITE")]
    [InlineData("MERGE INTO pg.t AS T USING pg.s AS S ON T.id = S.id WHEN MATCHED THEN UPDATE SET T.a = S.a;", "FULL_REWRITE")]
    [InlineData("DELETE FROM #t WHERE id = 1;", "FULL_REWRITE")]
    [InlineData("DELETE FROM unknown.t WHERE id = 1;", "FULL_REWRITE")]
    // What the connector itself says.
    [InlineData("UPDATE lite.t SET a = 1 WHERE id = 1;", "ETLSQL-SQLITE-PROFILE-Mutation")]
    [InlineData("MERGE INTO sf.t AS T USING #s AS S ON T.id = S.id WHEN MATCHED THEN UPDATE SET T.a = S.a;", "REPLACE_UNSAFE")]
    [InlineData("DELETE FROM sf.t WHERE id IN (SELECT id FROM #u);", "REPLACE_UNSAFE")]
    [InlineData("DELETE FROM sf.t WHERE id IN (SELECT id FROM sf.u);", "")]
    [InlineData("UPDATE mongo.t SET a = 1 WHERE id = 1;", "REWRITE_LOSES_DATA")]
    [InlineData("DELETE FROM neo.t WHERE id = 1;", "")]
    [InlineData("MERGE INTO neo.t AS T USING #s AS S ON T.id = S.id WHEN MATCHED THEN UPDATE SET T.a = S.a;", "FULL_REWRITE")] // it holds both sides in memory
    [InlineData("MERGE INTO kafka.t AS T USING #s AS S ON T.id = S.id WHEN MATCHED THEN UPDATE SET T.a = S.a;", "WRITE_NOT_SUPPORTED")]
    // Replacing everything.
    [InlineData("SELECT * INTO pg.t FROM #s;", "")]
    [InlineData("SELECT * INTO csv FROM #s;", "")]
    [InlineData("SELECT * INTO #t FROM pg.s;", "")]
    [InlineData("SELECT * INTO sf.t FROM #s;", "REPLACE_UNSAFE")]
    [InlineData("SELECT * INTO bq.t FROM #s;", "REPLACE_UNSAFE")]
    [InlineData("SELECT * INTO mock.t FROM #s;", "PARTIAL_REPLACE")]
    [InlineData("SELECT a INTO sf.t FROM #s UNION ALL SELECT a FROM #u;", "REPLACE_UNSAFE")]
    [InlineData("SELECT * INTO lite.t FROM #s;", "WRITE_NOT_SUPPORTED")]
    [InlineData("INSERT INTO kafka.t SELECT * FROM #s;", "")]
    [InlineData("IF 1 = 1 BEGIN SELECT * INTO sf.t FROM #s; END", "REPLACE_UNSAFE")]
    public async Task SaysWhatTheConnectorDeclares(string statement, string codes)
    {
        var results = await Lint(statement);
        Assert.Equal(codes, string.Join(",", results.Select(r => r.Code)));
        // An error stops the run, so only a statement that never works there gets one.
        Assert.All(results, r => Assert.Equal(NeverWorks.Contains(r.Code) ? LintSeverity.Error : LintSeverity.Warning, r.Severity));
    }

    private static readonly string[] NeverWorks = ["REPLACE_UNSAFE", "WRITE_NOT_SUPPORTED", "ETLSQL-SQLITE-PROFILE-Mutation"];

    /// <summary>#633: which definition applies is known only when the script runs, so the run may start.</summary>
    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("SELECT * INTO sf.t FROM #s;", LintSeverity.Error)]
    [InlineData("IF 1 = 1 CREATE CONNECTION sf AS POSTGRES(CONNECTION_STRING = 'Host=x'); SELECT * INTO sf.t FROM #s;", LintSeverity.Warning)]
    [InlineData("SELECT * INTO sf.t FROM #s; ALTER CONNECTION sf AS POSTGRES(CONNECTION_STRING = 'Host=x');", LintSeverity.Warning)]
    public async Task AConnectionDefinedMoreThanOnce_IsNoError(string statement, LintSeverity severity) =>
        Assert.All(await Lint(statement), r => Assert.Equal(severity, r.Severity));

    [Fact]
    public async Task ReadsTheOptionsWrittenInTheScript()
    {
        Assert.Contains("PARSE_JSON_STRINGS = ON", (await Lint("DELETE FROM mongo.t WHERE a = 1;"))[0].Message);
        Assert.DoesNotContain("PARSE_JSON_STRINGS", (await Lint("DELETE FROM mongojson.t WHERE a = 1;"))[0].Message);
    }

    private static async Task<List<LintResult>> Lint(string statement)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var linter = new Linter();
        linter.AddRule(new WriteBehaviorRule());
        var script = TestHelpers.Parse(Connections + statement);
        Assert.Empty(script.Diagnostics);
        return await linter.AnalyzeAsync(script,
            new DefaultLintContext { Connectors = services.GetRequiredService<IConnectorRegistry>() });
    }
}
