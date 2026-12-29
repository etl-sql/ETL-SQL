using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>Spaces at the end of a text don't count when it is compared (#463); spaces at the start and tabs do (#465).</summary>
[Trait("CompatBreak", "0.24")]
public sealed class TextSpacesTests
{
    [Theory]
    [InlineData("ab", "ab  ", true)]
    [InlineData("", "   ", true)]
    [InlineData("AB ", "ab", true)]
    [InlineData("ab", " ab", false)]
    [InlineData("ab", "ab\t", false)]
    [InlineData("ab", "ab\n", false)]
    [InlineData("ab", "ab\u00a0", false)]
    [InlineData("on ", "ON", true)]
    [InlineData("é ", "é", true)]
    public void EveryKindOfComparison_Agrees(string left, string right, bool same)
    {
        Assert.Equal(same, EvaluationUtils.IsSoftEqual(left, right));
        Assert.Equal(same, EvaluationUtils.CompareConstants(left, right) == 0);
        Assert.Equal(Math.Sign(EvaluationUtils.CompareConstants(left, right)), -Math.Sign(EvaluationUtils.CompareConstants(right, left)));
        Assert.Equal(same, CompoundKey.CreateJoinKey(false, [left]).Equals(CompoundKey.CreateJoinKey(false, [right])));
        var set = new HashSet<object?>(CanonicalEqualityComparer.Instance) { left };
        Assert.Equal(same, set.Contains(right));
    }

    [Theory]
    [InlineData("ab", "CHAR(4)", "ab  ")]
    [InlineData("ab", "nchar(3)", "ab ")]
    [InlineData("😀", "CHAR(3)", "😀  ")]
    [InlineData("ab    ", "CHAR(4)", "ab  ")]
    [InlineData("abcde", "CHAR(4)", "abcde")]
    [InlineData("ab", "CHAR", "ab")]
    [InlineData("ab", "VARCHAR(4)", "ab")]
    public void AColumnOfTypeChar_HasAFixedLength(string value, string type, string expected) =>
        Assert.Equal(expected, TypeConverter.Cast(value, type));

    /// <summary>The spaces take memory, and a schema from a connector does not go through the check of a script.</summary>
    [Fact]
    public void AColumnOfTypeChar_HasAMaximumLength()
    {
        Assert.Equal(8000, Assert.IsType<string>(TypeConverter.Cast("a", "CHAR(8000)")).Length);
        Assert.Contains("at most 8000", Assert.ThrowsAny<Exception>(() => TypeConverter.Cast("a", "CHAR(8001)")).Message);
    }

    [Fact]
    public void ABit_StillEqualsItsText_WithSpaces()
    {
        Assert.True(EvaluationUtils.IsSoftEqual(true, "ON  "));
        Assert.Contains("ON  ", new HashSet<object?>(CanonicalEqualityComparer.Instance) { true });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompareDatasets_StillReportsLostSpaces(bool rowStorage)
    {
        await using var evaluator = await RunAsync(rowStorage, """
            CREATE TABLE #x (k VARCHAR(5), v VARCHAR(9)); INSERT INTO #x VALUES ('a', 'one'), ('b', 'two');
            CREATE TABLE #y (k VARCHAR(5), v VARCHAR(9)); INSERT INTO #y VALUES ('a ', 'one '), ('b', 'two');
            COMPARE DATASETS #x WITH #y KEY (k) INTO #diff;
            SELECT COUNT(*) AS n FROM #diff;
            """);
        Assert.Equal(1, Convert.ToInt32(evaluator.LastResult!.Rows[0]["n"]));
    }

    [Theory]
    [InlineData(true, "TRANSFORM #out FROM #x USING SHARE_OF_TOTAL (VALUE_COL = 'n', BY_GROUP = 'v'); SELECT COUNT(DISTINCT n) AS n FROM #out;", 3)]
    [InlineData(true, "SELECT COUNT(*) AS n FROM #x MATCH_RECOGNIZE (PARTITION BY v ORDER BY n MEASURES COUNT(*) AS c ONE ROW PER MATCH PATTERN (A B) DEFINE B AS n > PREV(n));", 1)]
    [InlineData(true, "SELECT v EXPECT IN ('a') ON FAILURE QUARANTINE INTO #g FROM #x ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT); SELECT COUNT(*) AS n FROM #g;", 2)]
    [InlineData(true, "SELECT v EXPECT EXISTS IN #k(k) ON FAILURE QUARANTINE INTO #g FROM #x ON FAILURE QUARANTINE TO #q WITH (HANDLING = SCRIPT); SELECT COUNT(*) AS n FROM #g;", 2)]
    [InlineData(true, "CREATE INDEX i ON #x (v); SELECT COUNT(*) AS n FROM #x WHERE v = 'a  ';", 2)]
    [InlineData(false, "CREATE INDEX i ON #x (v); SELECT COUNT(*) AS n FROM #x WHERE v = 'a  ';", 2)]
    [InlineData(true, "SET CASE_SENSITIVE ON; SELECT COUNT(*) AS n FROM #x WHERE v = 'a  ';", 2)]
    [InlineData(false, "SET CASE_SENSITIVE ON; SELECT COUNT(*) AS n FROM #x WHERE v = 'a  ';", 2)]
    [InlineData(false, "SELECT COUNT(*) AS n FROM #x WHERE v ILIKE 'A';", 2)]
    [InlineData(true, "SELECT COUNT(*) AS n FROM #x x JOIN #k k ON x.v = k.k;", 2)]
    [InlineData(false, "SELECT COUNT(*) AS n FROM #x x JOIN #k k ON x.v = k.k;", 2)]
    [InlineData(false, "SELECT COUNT(*) AS n FROM (SELECT v, COUNT(*) AS c FROM #x GROUP BY v) q;", 2)]
    public async Task EveryStatement_FollowsTheRule(bool rowStorage, string sql, int expected)
    {
        await using var evaluator = await RunAsync(rowStorage, """
            CREATE TABLE #x (n INT, v VARCHAR(9)); INSERT INTO #x VALUES (1, 'a'), (2, 'a  '), (3, ' a');
            CREATE TABLE #k (k VARCHAR(9)); INSERT INTO #k VALUES ('a ');
            """ + sql);
        Assert.Equal(expected, Convert.ToInt32(evaluator.LastResult!.Rows[0]["n"]));
    }

    private static async Task<Evaluator> RunAsync(bool rowStorage, string sql)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.IsPersistentSession = rowStorage;
        await evaluator.Evaluate(new Lexer(sql).TokenizeToScript());
        return evaluator;
    }
}
