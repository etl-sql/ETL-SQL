using System;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

public class AssertTableStatementTests
{
    private static Evaluator NewEvaluator() =>
        DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

    private static async Task ExecuteAsync(string sql)
    {
        var eval = NewEvaluator();
        await eval.Evaluate(new Lexer(sql).TokenizeToScript());
    }

    [Fact]
    public async Task AssertTable_MatchingTables_Passes()
    {
        var script = @"
            CREATE TABLE #actual (Id INT, Name VARCHAR(50), Amount DECIMAL(10,2));
            INSERT INTO #actual VALUES (1, 'Alice', 100.50), (2, 'Bob', 200.00);

            CREATE TABLE #expected (Id INT, Name VARCHAR(50), Amount DECIMAL(10,2));
            INSERT INTO #expected VALUES (1, 'Alice', 100.50), (2, 'Bob', 200.00);

            ASSERT TABLE #actual MATCHES #expected;
        ";

        await ExecuteAsync(script);
    }

    [Fact]
    public async Task AssertTable_ValueMismatch_ThrowsExecutionExceptionWithDiff()
    {
        var script = @"
            CREATE TABLE #actual (Id INT, Status VARCHAR(20));
            INSERT INTO #actual VALUES (1, 'ACTIVE'), (2, 'PENDING');

            CREATE TABLE #expected (Id INT, Status VARCHAR(20));
            INSERT INTO #expected VALUES (1, 'ACTIVE'), (2, 'COMPLETED');

            ASSERT TABLE #actual MATCHES #expected;
        ";

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => ExecuteAsync(script));
        Assert.Contains("Status: actual='PENDING', expected='COMPLETED'", ex.Message);
    }

    [Fact]
    public async Task AssertTable_RowCountMismatch_ThrowsExecutionException()
    {
        var script = @"
            CREATE TABLE #actual (Id INT);
            INSERT INTO #actual VALUES (1), (2), (3);

            CREATE TABLE #expected (Id INT);
            INSERT INTO #expected VALUES (1), (2);

            ASSERT TABLE #actual MATCHES #expected;
        ";

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => ExecuteAsync(script));
        Assert.Contains("Row count mismatch", ex.Message);
        Assert.Contains("actual has 3, expected has 2", ex.Message);
    }

    [Fact]
    public async Task AssertTable_SchemaMismatch_ThrowsExecutionException()
    {
        var script = @"
            CREATE TABLE #actual (Id INT, ExtraCol VARCHAR(10));
            INSERT INTO #actual VALUES (1, 'extra');

            CREATE TABLE #expected (Id INT, MissingCol VARCHAR(10));
            INSERT INTO #expected VALUES (1, 'missing');

            ASSERT TABLE #actual MATCHES #expected;
        ";

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => ExecuteAsync(script));
        Assert.Contains("schema mismatch", ex.Message);
        Assert.Contains("Missing in actual: MissingCol", ex.Message);
        Assert.Contains("Extra in actual:   ExtraCol", ex.Message);
    }

    [Fact]
    public async Task AssertTable_WithIgnoreOrder_PassesWhenUnordered()
    {
        var script = @"
            CREATE TABLE #actual (Id INT, Tag VARCHAR(20));
            INSERT INTO #actual VALUES (1, 'ALPHA'), (2, 'BETA'), (3, 'GAMMA');

            CREATE TABLE #expected (Id INT, Tag VARCHAR(20));
            INSERT INTO #expected VALUES (3, 'GAMMA'), (1, 'ALPHA'), (2, 'BETA');

            ASSERT TABLE #actual MATCHES #expected WITH (IGNORE_ORDER = TRUE);
        ";

        await ExecuteAsync(script);
    }

    [Fact]
    public async Task AssertTable_WithTolerance_PassesWithinBound()
    {
        var script = @"
            CREATE TABLE #actual (MetricName VARCHAR(50), Value DECIMAL(10,4));
            INSERT INTO #actual VALUES ('score', 98.452);

            CREATE TABLE #expected (MetricName VARCHAR(50), Value DECIMAL(10,4));
            INSERT INTO #expected VALUES ('score', 98.459);

            ASSERT TABLE #actual MATCHES #expected WITH (TOLERANCE = 0.01);
        ";

        await ExecuteAsync(script);
    }

    [Fact]
    public async Task AssertTable_WithTolerance_FailsBeyondBound()
    {
        var script = @"
            CREATE TABLE #actual (MetricName VARCHAR(50), Value DECIMAL(10,4));
            INSERT INTO #actual VALUES ('score', 98.400);

            CREATE TABLE #expected (MetricName VARCHAR(50), Value DECIMAL(10,4));
            INSERT INTO #expected VALUES ('score', 98.450);

            ASSERT TABLE #actual MATCHES #expected WITH (TOLERANCE = 0.01);
        ";

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => ExecuteAsync(script));
        Assert.Contains("Value: actual=98.400", ex.Message);
    }

    [Fact]
    public async Task AssertTable_WithIgnoreColumns_SkipsIgnoredColumn()
    {
        var script = @"
            CREATE TABLE #actual (Id INT, CreatedAt VARCHAR(50), Status VARCHAR(20));
            INSERT INTO #actual VALUES (1, '2026-08-14T20:00:00Z', 'OK');

            CREATE TABLE #expected (Id INT, CreatedAt VARCHAR(50), Status VARCHAR(20));
            INSERT INTO #expected VALUES (1, '2020-01-01T00:00:00Z', 'OK');

            ASSERT TABLE #actual MATCHES #expected WITH (IGNORE_COLUMNS = 'CreatedAt');
        ";

        await ExecuteAsync(script);
    }

    [Fact]
    public async Task AssertTable_WithMessage_IncludesCustomMessageInDiff()
    {
        var script = @"
            CREATE TABLE #actual (Id INT);
            INSERT INTO #actual VALUES (100);

            CREATE TABLE #expected (Id INT);
            INSERT INTO #expected VALUES (200);

            ASSERT TABLE #actual MATCHES #expected WITH (MESSAGE = 'User dimension transform verification failed');
        ";

        var ex = await Assert.ThrowsAsync<ExecutionException>(() => ExecuteAsync(script));
        Assert.Contains("User dimension transform verification failed", ex.Message);
    }

    /// <summary>These pairs used to match (#452).</summary>
    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("VARCHAR(20)", "'007'", "'7'")]
    [InlineData("VARCHAR(20)", "'1.0'", "'1'")]
    [InlineData("VARCHAR(20)", "'(5)'", "'-5'")]
    [InlineData("VARCHAR(20)", "'1,5'", "'15'")]
    [InlineData("VARBINARY(10)", "'AQI='", "'AQM='")]
    [InlineData("DATETIME2", "'2026-01-01 10:00:00.123'", "'2026-01-01 10:00:00.124'")]
    [InlineData("DATETIMEOFFSET", "'2026-01-01 10:00:00.123 +00:00'", "'2026-01-01 10:00:00.124 +00:00'")]
    public async Task ADifference_FailsTheAssertion(string type, string actual, string expected)
    {
        foreach (var options in new[] { "", " WITH (IGNORE_ORDER = TRUE)" })
            await Assert.ThrowsAsync<ExecutionException>(() => ExecuteAsync(Pair(type, actual, type, expected) + options + ";"));
    }

    [Theory]
    [InlineData("INT", "7", "VARCHAR(20)", "'7'", "")]
    [InlineData("DECIMAL(9,3)", "1.5", "FLOAT", "1.5", "")]
    [InlineData("DATE", "'2026-01-02'", "VARCHAR(20)", "'2026-01-02'", "")]
    [InlineData("VARBINARY(10)", "'AQI='", "VARBINARY(10)", "'AQI='", "")]
    [InlineData("FLOAT", "'1e300'", "FLOAT", "'1e300'", "")]
    [InlineData("VARCHAR(20)", "'1.001'", "VARCHAR(20)", "'1.002'", " WITH (TOLERANCE = 0.01)")]
    [InlineData("BIT", "1", "BIT", "1", "")]
    public async Task EqualValues_PassTheAssertion(string type, string actual, string expectedType, string expected, string options) =>
        await ExecuteAsync(Pair(type, actual, expectedType, expected) + options + ";");

    private static string Pair(string type, string actual, string expectedType, string expected) =>
        $"CREATE TABLE #a (v {type}); INSERT INTO #a VALUES ({actual}); CREATE TABLE #e (v {expectedType}); INSERT INTO #e VALUES ({expected}); ASSERT TABLE #a MATCHES #e";
}
