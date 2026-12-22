using System;
using System.Threading.Tasks;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// #324: EXPECT rules must run whichever physical plan reads the rows. Columnar #temp tables exist only
/// when the session isn't persistent, so each shape runs both ways.
/// </summary>
public sealed class ColumnarQualityRuleTests
{
    private const string Setup = @"
        CREATE TABLE #src (Id INT, Name VARCHAR(100));
        INSERT INTO #src VALUES (1, 'missing');
        INSERT INTO #src VALUES (2, 'ok');
        INSERT INTO #src VALUES (3, NULL);
        CREATE TABLE #dim (Name VARCHAR(100), Region VARCHAR(10));
        INSERT INTO #dim VALUES ('ok', 'EU');";

    [Theory]
    [InlineData("SELECT #src.Id, #dim.Region EXPECT NOT NULL ON FAILURE THROW INTO #out FROM #src LEFT JOIN #dim ON #src.Name = #dim.Name;")]
    [InlineData("SELECT #src.Id, #dim.Region EXPECT NOT NULL ON FAILURE THROW INTO #out FROM #src LEFT HASH JOIN #dim ON #src.Name = #dim.Name;")]
    [InlineData("SELECT #src.Id, #dim.Region EXPECT IN ('US') ON FAILURE THROW INTO #out FROM #src JOIN #dim ON #src.Name = #dim.Name;")]
    [InlineData("SELECT #src.Id, #dim.Region EXPECT NOT NULL ON FAILURE THROW FROM #src LEFT JOIN #dim ON #src.Name = #dim.Name;")]
    [InlineData("SELECT Id, Name EXPECT NOT NULL ON FAILURE THROW INTO #out FROM #src;")]
    [InlineData("SELECT Id, Name EXPECT NOT NULL ON FAILURE THROW INTO #out FROM #src WHERE Id > 0;")]
    [InlineData("SELECT Id, Name EXPECT NOT NULL ON FAILURE THROW INTO #out FROM #src ORDER BY Id;")]
    [InlineData("SELECT TOP 3 Id, Name EXPECT NOT NULL ON FAILURE THROW INTO #out FROM #src ORDER BY Id;")]
    [InlineData("SELECT DISTINCT Name EXPECT NOT NULL ON FAILURE THROW INTO #out FROM #src;")]
    [InlineData("SELECT Name EXPECT NOT NULL ON FAILURE THROW, COUNT(*) AS n INTO #out FROM #src GROUP BY Name;")]
    [InlineData("SELECT Id, Name, COUNT(*) AS n EXPECT IN (99) ON FAILURE THROW INTO #out FROM #src GROUP BY Id, Name;")]
    [InlineData("SELECT COUNT(*) AS n EXPECT IN (99) ON FAILURE THROW INTO #out FROM #src;")]
    [InlineData("SELECT Name, COUNT(*) AS n EXPECT IN (99) ON FAILURE THROW INTO #out FROM #src GROUP BY Name;")]
    [InlineData("SELECT Id, Name EXPECT NOT NULL ON FAILURE THROW FROM #src ORDER BY Id;")]
    [InlineData("SELECT SUM(Id) AS total EXPECT IN (99) ON FAILURE THROW INTO #out FROM #src;")]
    public async Task FailingRule_StopsTheStatement(string select)
    {
        foreach (var persistent in new[] { true, false })
        {
            var evaluator = await SeededAsync(persistent);
            var error = await Record.ExceptionAsync(() => Run(evaluator, select));
            Assert.True(error?.Message.Contains("Data quality rule failed", StringComparison.Ordinal) == true,
                $"Persistent session {persistent}, {select} Got: {error?.Message ?? "no error, the rule was skipped"}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuarantineRule_DivertsUnmatchedJoinRows(bool persistent)
    {
        var evaluator = await SeededAsync(persistent);
        await Run(evaluator, @"
            load_rows:
            SELECT #src.Id, #src.Name, #dim.Region EXPECT NOT NULL ON FAILURE QUARANTINE
            INTO #clean FROM #src LEFT JOIN #dim ON #src.Name = #dim.Name
            ON FAILURE QUARANTINE TO #q;");

        await Run(evaluator, "SELECT Id FROM #clean;");
        Assert.Equal(2, Assert.Single(evaluator.LastResult!.Rows)["Id"]);
        await Run(evaluator, "SELECT Id FROM #q ORDER BY Id;");
        Assert.Equal(2, evaluator.LastResult!.Rows.Count);
    }

    private static async Task<Evaluator> SeededAsync(bool persistent)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.IsPersistentSession = persistent;
        await Run(evaluator, Setup);
        return evaluator;
    }

    private static Task Run(Evaluator evaluator, string sql) =>
        evaluator.Evaluate(new Lexer(sql).TokenizeToScript());
}
