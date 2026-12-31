using ETL_SQL.Tests.Integration;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>#619: an error of the engine says what was wrong and where, and never shows a value from the data.</summary>
[Trait("CompatBreak", "0.25")]
public sealed class ErrorDetailTests
{
    private const string Data = "CREATE TABLE #d (a VARCHAR(40), n BIGINT); INSERT INTO #d VALUES ('1', 1), ('Zq7Secret', 987654321);\n";

    [Theory]
    [InlineData("SELECT CAST(a AS INT) AS r FROM #d;", "Failed to cast a VARCHAR value to type 'INT': ")]
    [InlineData("SELECT CAST(a AS FLOAT) AS r FROM #d;", "Failed to cast a VARCHAR value to type 'FLOAT': ")]
    [InlineData("SELECT CAST(a AS BIT) AS r FROM #d;", "Failed to cast a VARCHAR value to type 'BIT': ")]
    [InlineData("SELECT CAST(a AS DATE) AS r FROM #d;", "The value is not a date.")]
    [InlineData("SELECT CAST(a AS TIME) AS r FROM #d;", "The value is not a time.")]
    [InlineData("SELECT CAST(a AS UNIQUEIDENTIFIER) AS r FROM #d;", "Failed to cast a VARCHAR value to type 'UNIQUEIDENTIFIER': ")]
    [InlineData("SELECT CAST(a AS VARBINARY) AS r FROM #d;", "Failed to cast a VARCHAR value to type 'VARBINARY': ")]
    [InlineData("SELECT CAST(n AS SMALLINT) AS r FROM #d;", "Failed to cast a BIGINT value to type 'SMALLINT': The value is outside the SMALLINT range")]
    [InlineData("SELECT a * 2 AS r FROM #d;", "both operands must be numbers")]
    [InlineData("SELECT SUM(a) AS r FROM #d;", "a VARCHAR value")]
    [InlineData("SELECT EXTRACT(YEAR FROM a) AS r FROM #d WHERE n > 1;", "EXTRACT cannot read a VARCHAR value as a date")]
    [InlineData("SELECT TO_TIMESTAMP(a) AS r FROM #d;", "TO_TIMESTAMP needs a number of seconds")]
    [InlineData("CREATE TABLE #t (x INT); INSERT INTO #t SELECT a FROM #d;", "Column 'x' cannot be converted to target type INT")]
    [InlineData("CREATE TABLE #t (x VARCHAR(3)); INSERT INTO #t SELECT a FROM #d;", "string with length 9 into a 3 character column (row 2)")]
    [InlineData("CREATE TABLE #t (x BIGINT(5)); INSERT INTO #t SELECT n FROM #d;", "exceeds declared digit limit of 5")]
    [InlineData("CREATE TABLE #t (x VARCHAR(40) UNIQUE); INSERT INTO #t SELECT a FROM #d; INSERT INTO #t SELECT a FROM #d WHERE n > 1;", "Unique constraint violation on column x")]
    [InlineData("CREATE TABLE #t (x VARCHAR(40), y BIGINT, PRIMARY KEY (x, y)); INSERT INTO #t SELECT a, n FROM #d; INSERT INTO #t SELECT a, n FROM #d;", "Primary key violation")]
    [InlineData("CREATE TABLE #p (x VARCHAR(40) PRIMARY KEY); CREATE TABLE #t (x VARCHAR(40) REFERENCES #p(x)); INSERT INTO #t SELECT a FROM #d WHERE n > 1;", "Foreign key violation")]
    [InlineData("CREATE UNIQUE INDEX i ON #d (a); INSERT INTO #d SELECT a, n FROM #d;", "")]
    [InlineData("UPDATE #d SET n = a;", "")]
    [InlineData("DECLARE @x INT; SET @x = (SELECT a FROM #d WHERE n > 1);", "")]
    public async Task AnError_ShowsThePlaceAndNotTheValue(string script, string expected)
    {
        await using var ev = ReplaceTestRun.Evaluator(null);
        var error = await ReplaceTestRun.RunAsync(ev, Data + script);
        Assert.True(error != null, "The statement was expected to fail.");
        Assert.DoesNotContain("Zq7", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("987654321", error.ToString());
        Assert.Contains(expected, error.Message);
    }

    /// <summary>A temp table is stored by row or by column. Both refuse a value with the same text.</summary>
    [Theory]
    [InlineData("CREATE TABLE #t (x VARCHAR(3)); INSERT INTO #t VALUES ('Zq7Secret');", "Column 'x' is trying to insert a string with length 9 into a 3 character column")]
    [InlineData("CREATE TABLE #t (x INT(6)); INSERT INTO #t VALUES (987654321);", "Column 'x' exceeds declared digit limit of 6 (max 6 digits, range -999999 to 999999).")]
    [InlineData("CREATE TABLE #t (x INT(9,-)); INSERT INTO #t VALUES (987654321);", "Column 'x' violates negative-only constraint INT(9,-).")]
    public async Task ARefusedValue_HasTheSameTextInEveryStorage(string script, string expected)
    {
        foreach (var savedSession in new[] { true, false })
        {
            await using var ev = ReplaceTestRun.Evaluator(null);
            ev.IsPersistentSession = savedSession;
            var error = await ReplaceTestRun.RunAsync(ev, script);
            Assert.True(error != null, "The statement was expected to fail.");
            Assert.DoesNotContain("Zq7", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("987654321", error.ToString());
            Assert.Contains(expected, error.Message);
        }
    }

    /// <summary>What the author typed as an option is not data, and it is what they have to correct.</summary>
    [Fact]
    public async Task AnOption_IsStillShown()
    {
        await using var ev = ReplaceTestRun.Evaluator(null);
        var error = await ReplaceTestRun.RunAsync(ev, "SELECT REGEXP_INSTR('abc', 'b', 1, 1, 7) AS r;");
        Assert.Contains("the option is '7'", error!.Message);
    }
}
