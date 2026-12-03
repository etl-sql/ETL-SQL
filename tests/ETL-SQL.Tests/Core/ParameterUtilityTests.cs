using System;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using Xunit;

namespace ETL_SQL.Tests.Core;

/// <summary>
/// Codex's EXEC-BIND cases (9d9b4b776), kept through the merge with fix/execute-contract and
/// adapted to its translator: dialects are named, and a bare ? is always a marker (owner decision,
/// 2026-12-02), so PostgreSQL's jsonb ? operator is written jsonb_exists in a block with values.
/// </summary>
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
        // A Windows checkout gives the raw string CRLF line endings; the expected text is built for LF.
        var sql = """
            SELECT 'it''s ?7 @p6', "?8""name", [name]]?9], `name?10`, ?
            /* comment ? ?2 @p5 */ -- escaped ?1
            WHERE v = ?2;
            """.ReplaceLineEndings("\n");
        Assert.Equal(sql.Replace(", ?\n", ", @p0\n").Replace("= ?2;", "= @p1;"),
            ParameterUtility.ProcessParameters(sql, dialect: SqlParameterDialect.Sqlite, parameterCount: 2));
    }

    [Fact]
    public void LeavesPostgresOperatorsAndNativeQuotingAlone()
    {
        const string sql = """
            SELECT '?' AS "col?", E'it\'s ?', $q$?1 ' @p0$q$, $$?$$,
                /* outer ? /* inner ?2 */ outer @p5 */
                jsonb_exists(payload, ?), payload ?| ARRAY['?'], payload ?& ARRAY['k'],
                payload @? '$.key', (ARRAY[9])[?2],
                CAST(?1 AS text), ?2;
            """;
        var expected = sql.Replace("jsonb_exists(payload, ?)", "jsonb_exists(payload, @p0)")
            .Replace("[?2]", "[@p1]").Replace("CAST(?1", "CAST(@p0").Replace(", ?2;", ", @p1;");
        Assert.Equal(expected,
            ParameterUtility.ProcessParameters(sql, dialect: SqlParameterDialect.Postgres, parameterCount: 2));
    }

    [Fact]
    public void ABarePostgresQuestionMark_IsAlwaysAMarker()
    {
        Assert.Equal("SELECT payload @p0 @p1",
            ParameterUtility.ProcessParameters("SELECT payload ? ?", dialect: SqlParameterDialect.Postgres, parameterCount: 2));
    }

    [Fact]
    public void AConnectorCanWriteItsOwnMarkerForm()
    {
        // Snowflake binds :1, :2 (one-based); every ETL-SQL form maps onto it.
        Assert.Equal("SELECT :1, :1, :2, :2",
            ParameterUtility.ProcessParameters("SELECT ?, ?1, @p1, ?", i => $":{i + 1}",
                SqlParameterDialect.Snowflake, parameterCount: 2));
    }

    [Fact]
    public void LeavesSnowflakeQuotingAlone()
    {
        var sql = """
            SELECT 'it\'s ?2', "col?", $$ ? @p0 $$, $1 AS first_col, ? // line ?2
            FROM t /* ?2 */ WHERE v = ?2;
            """.ReplaceLineEndings("\n");
        var expected = sql.Replace("first_col, ?", "first_col, :1").Replace("v = ?2;", "v = :2;");
        Assert.Equal(expected,
            ParameterUtility.ProcessParameters(sql, i => $":{i + 1}", SqlParameterDialect.Snowflake, parameterCount: 2));
    }

    [Fact]
    public void LeavesBigQueryQuotingAlone()
    {
        var sql = """"
            SELECT '''it's ?2''', """a "?" b""", r'\'?', b"?", "a\"?", `proj.ds.t?`, ? # comment ?2
            FROM t -- ?2
            WHERE v = ?2 AND w = @p0;
            """".ReplaceLineEndings("\n");
        var expected = sql.Replace("`proj.ds.t?`, ?", "`proj.ds.t?`, @p0").Replace("v = ?2", "v = @p1");
        Assert.Equal(expected,
            ParameterUtility.ProcessParameters(sql, "@", SqlParameterDialect.BigQuery, parameterCount: 2));
    }

    [Theory]
    [InlineData("SELECT ?0", 2, "indexed markers start at ?1")]
    [InlineData("SELECT ?3", 2, "marker ?3 has no value")]
    [InlineData("SELECT ?, ?", 1, "bare marker number 2 has no value")]
    [InlineData("SELECT @p4", 2, "marker @p4 has no value")]
    [InlineData("SELECT ?2147483648", 2, "the index is too large")]
    [InlineData("SELECT @p99999999999", 2, "the index is too large")]
    public void RejectsInvalidOrUnboundMarkers(string sql, int count, string message)
    {
        var error = Assert.Throws<ExecutionException>(() => ParameterUtility.ProcessParameters(sql, parameterCount: count));
        Assert.Contains(message, error.Message);
    }
}
