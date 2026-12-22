using ETL_SQL.Analysis.Lineage;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Services;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;

namespace ETL_SQL.Tests.Analysis;

public class NativeCaptureAnalysisTests
{
    private const string Block = "EXECUTE db INTO #a, _, #b BEGIN SELECT 1 FROM orders; SELECT 2; SELECT 3; END;";
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    [Theory]
    [InlineData(Block)]
    [InlineData("EXEC ('SELECT 1; SELECT 2; SELECT 3') AT db INTO #a, _, #b;")]
    [InlineData("EXECUTE db.dbo.GetOrders @id = 1 INTO #a, _, #b;")]
    public void RoundTripPreservesSlots(string sql)
    {
        var ast = Parse(sql);
        Assert.Empty(ast.Diagnostics);
        var emitted = Assert.Single(ast.Statements).ToSql();
        Assert.Contains("INTO #a, _, #b", emitted);
        var reparsed = Parse(emitted);
        Assert.Empty(reparsed.Diagnostics);
        Assert.Equal(["#a", "#b"], Assert.Single(reparsed.Statements).NativeDestinations().Select(t => t.TableName));
    }

    [Theory]
    [InlineData("EXECUTE db INTO #a, _ (@wm, @n) BEGIN SELECT 1; SELECT 2, 3; END;")]
    [InlineData("EXEC ('SELECT 1, 2') AT db INTO #summary (@wm, @n);")]
    [InlineData("EXECUTE db.dbo.GetRows @id = 1 INTO _ (@wm, @n);")]
    public void VariableListsRoundTrip(string sql)
    {
        var ast = Parse(sql);
        Assert.Empty(ast.Diagnostics);
        var emitted = Assert.Single(ast.Statements).ToSql();
        Assert.Contains("(@wm, @n)", emitted);
        Assert.Empty(Parse(emitted).Diagnostics);
    }

    [Fact]
    public async Task CaptureVariablesMustBeDeclared()
    {
        var linter = new Linter();
        linter.AddRule(new ETL_SQL.Analysis.Linting.Rules.UndeclaredVariableRule());
        var diagnostics = await linter.AnalyzeAsync(Parse(
            "DECLARE @a INT; EXECUTE db INTO _ (@a, @b) BEGIN SELECT 1, 2; END;"), new DefaultLintContext());
        Assert.Contains(diagnostics, d => d.Message.Contains("@b"));
        Assert.DoesNotContain(diagnostics, d => d.Message.Contains("@a"));
    }

    [Fact]
    public void DelimitedUnderscoreRemainsASingleTable()
    {
        var ast = Parse("EXECUTE db INTO [_] BEGIN SELECT 1; END;");
        var block = Assert.IsType<ExecutePushdownStatement>(Assert.Single(ast.Statements));
        Assert.Empty(block.IntoTables);
        Assert.Contains("INTO [_]", block.ToSql());
    }

    [Fact]
    public void PipelineConnectsBothConsumers()
    {
        var dag = ScriptDagBuilder.Build(Parse(Block + " SELECT * FROM #a; SELECT * FROM #b;"));
        Assert.Contains(dag.Edges, e => e.Source == dag.Nodes[0].Id && e.Label == "#a");
        Assert.Contains(dag.Edges, e => e.Source == dag.Nodes[0].Id && e.Label == "#b");
        var model = new ScriptDataModelService().Project("CREATE CONNECTION db AS MOCKDB(); " + Block);
        Assert.Contains(model.Entities, e => e.Name == "#a");
        Assert.Contains(model.Entities, e => e.Name == "#b");
        Assert.DoesNotContain(model.Entities, e => e.Name == "_");
    }

    [Fact]
    public async Task LintAndLineageKnowBothTables()
    {
        var ast = Parse(Block);
        var context = new DefaultLintContext();
        await new Linter().AnalyzeAsync(ast, context);
        var tables = await context.Metadata!.GetTablesAsync("DEFAULT");
        Assert.Contains("#a", tables);
        Assert.Contains("#b", tables);
        Assert.DoesNotContain("_", tables);
        var tracker = new LineageTracker(NullLogger.Instance);
        new LineageAnalyzer(tracker).Analyze(ast);
        var entries = tracker.GetFullLineage().ToList();
        Assert.Contains(entries, e => e.TargetTable == "#a");
        Assert.Contains(entries, e => e.TargetTable == "#b");
        Assert.DoesNotContain(entries, e => e.TargetTable == "_");
    }
}
