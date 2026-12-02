using System;
using ETL_SQL.Core.Common;
using Xunit;

namespace ETL_SQL.Tests.Core;

public class ParameterUtilityTests
{
    [Fact]
    public void NormalizesSequentialIndexedAndCompilerMarkers()
    {
        Assert.Equal("SELECT @p0, @p2, @p1, @p2, @p11, @p4, @p5_suffix;",
            ParameterUtility.ProcessParameters("SELECT ?, ?3, ?, ?3, ?12, @p4, @p5_suffix;", parameterCount: 12));
        Assert.Equal("SELECT :p1, :p0, :p2",
            ParameterUtility.ProcessParameters("SELECT @p1, ?, ?3", ":"));
    }

    [Fact]
    public void LeavesSqlStringsIdentifiersAndCommentsAlone()
    {
        const string sql = """
            SELECT 'it''s ?7 @p6', "?8""name", [name?9]]here], `name?10`, ?
            /* outer ? /* inner ?2 */ outer @p5 */ -- escaped ?1
            WHERE v = ?2;
            """;
        Assert.Equal(sql.Replace(", ?\n", ", @p0\n").Replace("= ?2;", "= @p1;"),
            ParameterUtility.ProcessParameters(sql, parameterCount: 2));
    }

    [Fact]
    public void LeavesPostgresOperatorsAndNativeQuotingAlone()
    {
        const string sql = """
            SELECT '?' AS "col?", E'it\'s ?', $q$?1 ' @p0$q$, $$?$$,
                payload ? ?, payload ?| ARRAY['?'], payload ?& ARRAY['k'],
                payload @? '$.key', payload OPERATOR(pg_catalog.?) 'k', (ARRAY[9])[?2],
                CAST(?1 AS text), ?2;
            """;
        var expected = sql.Replace("payload ? ?,", "payload ? @p0,").Replace("[?2]", "[@p1]")
            .Replace("CAST(?1", "CAST(@p0").Replace(", ?2;", ", @p1;");
        Assert.Equal(expected, ParameterUtility.ProcessParameters(sql, parameterCount: 2, postgresSyntax: true));
    }

    [Theory]
    [InlineData("SELECT ?0", 2, "greater than 0")]
    [InlineData("SELECT ?2147483648", 2, "supported integer range")]
    [InlineData("SELECT ?3", 2, "no matching WITH argument")]
    [InlineData("SELECT ?, ?", 1, "no matching WITH argument")]
    [InlineData("SELECT @p4", 2, "no matching WITH argument")]
    public void RejectsInvalidOrUnboundMarkers(string sql, int count, string message)
    {
        var error = Assert.Throws<ArgumentException>(() => ParameterUtility.ProcessParameters(sql, parameterCount: count));
        Assert.Contains(message, error.Message);
    }
}
