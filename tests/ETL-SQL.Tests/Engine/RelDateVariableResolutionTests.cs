using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// RD01: a <c>DECLARE @x RELDATE = 'M-1'</c> variable is stored as its expression and resolved when
/// read. Only <c>ExpressionEvaluator.EvaluateVariable</c> resolved it, so a pushed-down or compiled
/// query bound the text <c>'M-1'</c>, and <c>'${@x}'</c> printed it.
/// </summary>
public sealed class RelDateVariableResolutionTests
{
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static async Task<Evaluator> EvaluatorWith(string script)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var evaluator = provider.GetRequiredService<Evaluator>();
        await evaluator.Evaluate(Parse(script));
        return evaluator;
    }

    [Theory]
    [InlineData("MSSQL")]
    [InlineData("POSTGRES")]
    [InlineData("ORACLE")]
    public async Task CompiledQuery_BindsTheResolvedDate(string dialect)
    {
        var evaluator = await EvaluatorWith("DECLARE @start RELDATE = 'M-1';");

        var compiled = new QueryCompiler(evaluator).CompileQuery(
            Parse("SELECT id FROM db.Orders WHERE date_order >= @start;").Statements[0], TestDialects.Of(dialect));

        var bound = Assert.Single(compiled.Parameters).Value;
        Assert.IsType<DateTime>(bound);
    }

    [Fact]
    public async Task Interpolation_PrintsTheResolvedDate()
    {
        var evaluator = await EvaluatorWith(
            "DECLARE @start RELDATE = 'D-1';\nDECLARE @text VARCHAR(100) ='from ${@start}';");

        var text = Assert.IsType<string>(evaluator.GetVariable("@text"));
        Assert.DoesNotContain("D-1", text);
        Assert.Contains(DateTime.Today.AddDays(-1).Year.ToString(), text);
    }

    [Fact]
    public async Task TheVariable_AndTheFunction_GiveTheSameDate()
    {
        // The old reldate.md example wrapped the variable in RELDATE(@window); keep that working.
        var evaluator = await EvaluatorWith(
            "DECLARE @window RELDATE = 'M-1';\n" +
            "SELECT @window AS v, RELDATE('M-1') AS f, RELDATE(@window) AS wrapped;");

        var row = Assert.Single(evaluator.LastResult!.Rows);
        Assert.IsType<DateTime>(row["v"]);
        Assert.Equal(row["f"], row["v"]);
        Assert.Equal(row["f"], row["wrapped"]);
    }

    [Fact]
    public async Task SqlitePushdown_FiltersByTheResolvedDate()
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-reldate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var dir = directory.Replace('\\', '/');
            var recent = DateTime.Today.AddDays(-2).ToString("yyyy-MM-dd HH:mm:ss");
            var old = DateTime.Today.AddYears(-2).ToString("yyyy-MM-dd HH:mm:ss");
            var evaluator = await EvaluatorWith(
                $"CREATE CONNECTION db AS SQLITE(DATABASE = '{dir}/r.db');\n" +
                "EXECUTE db BEGIN\n" +
                "    CREATE TABLE Orders (id INTEGER, date_order TEXT);\n" +
                $"    INSERT INTO Orders VALUES (1, '{recent}'), (2, '{old}');\n" +
                "END\n" +
                "DECLARE @start RELDATE = 'D-7';\n" +
                "SELECT id FROM db.Orders WHERE date_order >= @start;");

            var row = Assert.Single(evaluator.LastResult!.Rows);
            Assert.Equal(1L, Convert.ToInt64(row["id"]));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }
}
