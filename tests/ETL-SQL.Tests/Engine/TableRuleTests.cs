using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>The rules of a table of the session (#430), AT TIME ZONE (#431) and EXPECT (#432).</summary>
public class TableRuleTests
{
    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("INSERT INTO #t VALUES (3), (3)")]
    [InlineData("INSERT INTO #t SELECT value FROM GENERATE_SERIES(3, 40) UNION ALL SELECT 1")]
    public async Task AnInsertThatFailsAddsNothing(string insert) =>
        await QueryResultText.AssertEverywhereAsync(
            "CREATE TABLE #t (id INT PRIMARY KEY); INSERT INTO #t VALUES (1), (2);"
            + $"BEGIN TRY {insert}; END TRY BEGIN CATCH PRINT 'refused'; END CATCH;"
            + "INSERT INTO #t VALUES (3); SELECT id FROM #t;", "id: 1 | 2 | 3");

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task ATableCanBeRolledBackAfterAFailedInsert() =>
        await QueryResultText.AssertEverywhereAsync(
            "CREATE TABLE #t (id INT PRIMARY KEY); INSERT INTO #t VALUES (1);"
            + "BEGIN TRY INSERT INTO #t VALUES (3), (3); END TRY BEGIN CATCH PRINT 'refused'; END CATCH;"
            + "BEGIN TRANSACTION; INSERT INTO #t VALUES (4); ROLLBACK; SELECT id FROM #t;", "id: 1");

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task NullPassesCheckAndOneNullPassesAForeignKey() =>
        await QueryResultText.AssertEverywhereAsync(
            "CREATE TABLE #p (a INT, b INT, PRIMARY KEY (b, a)); INSERT INTO #p VALUES (1, 2);"
            + "CREATE TABLE #t (a INT CHECK (a > 0), b INT, FOREIGN KEY (a, b) REFERENCES #p (a, b));"
            + "INSERT INTO #t VALUES (NULL, 5), (1, 2); SELECT * FROM #t;", "a,b: 1,2 | null,5");

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task AUniqueIndexIsOnAllItsColumnsUntilItIsDropped()
    {
        const string start = "CREATE TABLE #t (a INT, b INT); INSERT INTO #t VALUES (1, 1); CREATE UNIQUE INDEX ix ON #t (a, b);";
        await QueryResultText.AssertEverywhereAsync(start + "INSERT INTO #t VALUES (1, 2); SELECT * FROM #t;", "a,b: 1,1 | 1,2");
        Assert.Contains("Unique index violation", await QueryResultText.ErrorAsync(start + "INSERT INTO #t VALUES (1, 1);"));
        await QueryResultText.AssertEverywhereAsync(start + "DROP INDEX ix; INSERT INTO #t VALUES (1, 1); SELECT * FROM #t;", "a,b: 1,1 | 1,1");
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task ANewColumnFillsTheRowsWithItsDefaultAlsoInATransaction()
    {
        const string start = "CREATE TABLE #t (a INT); INSERT INTO #t VALUES (1), (2);";
        await QueryResultText.AssertEverywhereAsync(start + "ALTER TABLE #t ADD b INT DEFAULT 5; SELECT * FROM #t;", "a,b: 1,5 | 2,5");
        await QueryResultText.AssertEverywhereAsync(
            start + "BEGIN TRANSACTION; ALTER TABLE #t ADD b INT DEFAULT 5; ROLLBACK; SELECT * FROM #t;", "a: 1 | 2");
    }

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("CREATE TABLE #c (p INT REFERENCES #nope (id)); INSERT INTO #c VALUES (1);", "no such table")]
    [InlineData("SELECT 'not a date' AT TIME ZONE 'UTC' AS x;", "needs a date and time")]
    [InlineData("SELECT 1 AS a INTO #x ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);", "No column uses the clause")]
    public async Task AStatementThatWasIgnoredIsAnError(string script, string message) =>
        Assert.Contains(message, await QueryResultText.ErrorAsync(script));

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task AnUnknownExpressionRuleSkipsTheRow() =>
        await QueryResultText.AssertEverywhereAsync(
            "CREATE TABLE #s (a INT, b INT); INSERT INTO #s VALUES (1, NULL), (2, 1), (1, 2);"
            + "SELECT a EXPECT EXPR a < b ON FAILURE QUARANTINE, b INTO #g FROM #s ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT);"
            + "SELECT * FROM #g;", "a,b: 1,2 | 1,null");

    [Theory]
    [InlineData("Arrow")]
    [InlineData("Json")]
    public async Task RulesReadTheColumnsInBothSpillFormats(string format)
    {
        await using var evaluator = QueryResultText.Services.Value.GetRequiredService<Evaluator>();
        evaluator.SpillFormat = format;
        const string script = "CREATE TABLE #s (a INT, b INT); INSERT INTO #s VALUES (1, 1), (1, 2), (2, NULL), (3, 3);"
            + "SELECT a EXPECT UNIQUE ON FAILURE QUARANTINE, b EXPECT NOT NULL ON FAILURE QUARANTINE INTO #g FROM #s "
            + "ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT); SELECT a FROM #g;";
        await evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());
        Assert.Equal([3], evaluator.LastResult!.Rows.Select(row => row["a"]));
    }
}
