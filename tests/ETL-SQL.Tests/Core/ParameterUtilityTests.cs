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

    [Fact]
    public void ResolveNamedParameters_RewritesMarkersCaseInsensitivelyAndAllowsReuse()
    {
        var sql = "INSERT INTO t VALUES (?MinId, ?_flag); SELECT * FROM t WHERE id >= ?minid AND flag = ?_FLAG;";
        var rewritten = ParameterUtility.ResolveNamedParameters(sql, ["minId", "_flag"]);
        Assert.Equal(
            "INSERT INTO t VALUES (?1, ?2); SELECT * FROM t WHERE id >= ?1 AND flag = ?2;",
            rewritten);
    }

    [Theory]
    [InlineData(SqlParameterDialect.SqlServer, "SELECT '?a', [?a], ?a -- ?b\n/* ?c */")]
    [InlineData(SqlParameterDialect.MySql, "SELECT '?a', `?a`, 'it\\'?b', ?a # ?c\n")]
    [InlineData(SqlParameterDialect.Oracle, "SELECT q'[?a]', '?b', ?a FROM dual")]
    [InlineData(SqlParameterDialect.Postgres, "SELECT $$?a$$, $tag$?b$tag$, E'it\\'?c', /* outer /* ?d */ */ ?a")]
    [InlineData(SqlParameterDialect.Snowflake, "SELECT $$?a$$, ?a // ?b\n")]
    [InlineData(SqlParameterDialect.BigQuery, "SELECT '''?a''', `?b`, ?a # ?c\n")]
    public void ResolveNamedParameters_SkipsStringsIdentifiersAndComments(SqlParameterDialect dialect, string sql)
    {
        var rewritten = ParameterUtility.ResolveNamedParameters(sql, ["a"], dialect);
        Assert.EndsWith(
            dialect switch
            {
                SqlParameterDialect.SqlServer => "?1 -- ?b\n/* ?c */",
                SqlParameterDialect.MySql => "?1 # ?c\n",
                SqlParameterDialect.Oracle => "?1 FROM dual",
                SqlParameterDialect.Postgres => "?1",
                SqlParameterDialect.Snowflake => "?1 // ?b\n",
                SqlParameterDialect.BigQuery => "?1 # ?c\n",
                _ => throw new InvalidOperationException()
            },
            rewritten);
        // The quoted/commented ?a stays untouched (only the code ?a became ?1).
        Assert.Contains("?a", rewritten);
    }

    [Fact]
    public void ResolveNamedParameters_PostgresPassesBareQuestionMarkThrough()
    {
        var sql = "SELECT doc ? ?key, doc ?| array['a'], doc ?& array['b'], doc @? '$.a'";
        var rewritten = ParameterUtility.ResolveNamedParameters(sql, ["key"], SqlParameterDialect.Postgres);
        Assert.Equal("SELECT doc ? ?1, doc ?| array['a'], doc ?& array['b'], doc @? '$.a'", rewritten);

        // And ProcessParameters with allowBareQuestionMark: false keeps bare ? as the jsonb operator.
        var finalSql = ParameterUtility.ProcessParameters(
            rewritten, "@", SqlParameterDialect.Postgres, parameterCount: 1, allowBareQuestionMark: false);
        Assert.Equal("SELECT doc ? @p0, doc ?| array['a'], doc ?& array['b'], doc @? '$.a'", finalSql);
    }

    [Theory]
    [InlineData(SqlParameterDialect.Generic)]
    [InlineData(SqlParameterDialect.SqlServer)]
    [InlineData(SqlParameterDialect.MySql)]
    [InlineData(SqlParameterDialect.Oracle)]
    [InlineData(SqlParameterDialect.Sqlite)]
    [InlineData(SqlParameterDialect.Snowflake)]
    [InlineData(SqlParameterDialect.BigQuery)]
    public void ResolveNamedParameters_RejectsBareQuestionMarkOutsidePostgres(SqlParameterDialect dialect)
    {
        var ex = Assert.Throws<ExecutionException>(() =>
            ParameterUtility.ResolveNamedParameters("SELECT ?, ?a", ["a"], dialect));
        Assert.Contains("'?'", ex.Message);
    }

    [Theory]
    [InlineData("SELECT ?missing, ?a", new[] { "a" }, "Unknown named parameter '?missing'")]
    [InlineData("SELECT ?a", new[] { "a", "unused" }, "'unused'")]
    [InlineData("SELECT ?1, ?a", new[] { "a" }, "Positional parameter marker '?1'")]
    [InlineData("SELECT @p0, ?a", new[] { "a" }, "Positional parameter marker '@p0'")]
    public void ResolveNamedParameters_RejectsInvalidOrUnusedMarkers(string sql, string[] names, string expectedMessage)
    {
        var ex = Assert.Throws<ExecutionException>(() =>
            ParameterUtility.ResolveNamedParameters(sql, names, SqlParameterDialect.Postgres));
        Assert.Contains(expectedMessage, ex.Message);
    }

    [Fact]
    public void ANestedSqlServerComment_IsSkippedWhole()
    {
        const string sql = "SELECT /* outer ? /* inner */ still ?2 @p5 db.t ?name */ ";
        Assert.Equal(sql + "@p0", ParameterUtility.ProcessParameters(sql + "?", dialect: SqlParameterDialect.SqlServer, parameterCount: 1));
        Assert.Equal(sql + "?1", ParameterUtility.ResolveNamedParameters(sql + "?id", ["id"], SqlParameterDialect.SqlServer));
        Assert.Equal(sql + "t.x", ParameterUtility.StripQualifier(sql + "db.t.x", "db", SqlParameterDialect.SqlServer));
        Assert.Equal(["id"], ParameterUtility.FindNamedParameterMarkers(sql + "?id", SqlParameterDialect.SqlServer));
    }

    [Theory]
    [InlineData(SqlParameterDialect.Generic)]
    [InlineData(SqlParameterDialect.MySql)]
    [InlineData(SqlParameterDialect.Oracle)]
    [InlineData(SqlParameterDialect.Sqlite)]
    public void ADatabaseWithoutNestedComments_EndsACommentAtTheFirstClose(SqlParameterDialect dialect)
    {
        Assert.Equal("SELECT /* a /* b */ @p0", ParameterUtility.ProcessParameters("SELECT /* a /* b */ ?", dialect: dialect, parameterCount: 1));
    }

    [Theory]
    [InlineData("nq'[it's ? @p7 db.t ?name]'")]
    [InlineData("NQ'{it's ? @p7 db.t ?name}'")]
    [InlineData("Nq'!it's ? @p7 db.t ?name!'")]
    [InlineData("q'[it's ? @p7 db.t ?name]'")]
    public void AnOracleAlternativeQuote_IsTextWithAndWithoutTheNationalPrefix(string text)
    {
        var sql = $"SELECT {text}, ";
        Assert.Equal(sql + ":p0", ParameterUtility.ProcessParameters(sql + "?", ":", SqlParameterDialect.Oracle, 1));
        Assert.Equal(sql + "?1", ParameterUtility.ResolveNamedParameters(sql + "?id", ["id"], SqlParameterDialect.Oracle));
        Assert.Equal(sql + "t.x", ParameterUtility.StripQualifier(sql + "db.t.x", "db", SqlParameterDialect.Oracle));
    }

    [Theory]
    [InlineData("SELECT seq'[a]', ?", "SELECT seq'[a]', :p0")]
    [InlineData("SELECT unq'[a]', ?", "SELECT unq'[a]', :p0")]
    [InlineData("SELECT nq, n, q, ?", "SELECT nq, n, q, :p0")]
    [InlineData("SELECT N'q', ?", "SELECT N'q', :p0")]
    public void ANameThatEndsInQ_DoesNotStartAnOracleAlternativeQuote(string sql, string expected)
    {
        Assert.Equal(expected, ParameterUtility.ProcessParameters(sql, ":", SqlParameterDialect.Oracle, 1));
    }

    [Theory]
    [InlineData("SELECT q'[it's]', :p0", "SELECT 'it''s', :p0")]
    [InlineData("SELECT NQ'{a 'b' ]' }' || Q'!x!'", "SELECT N'a ''b'' ]'' ' || 'x'")]
    [InlineData("SELECT q'[]', nq'(a)b)'", "SELECT '', N'a)b'")]
    [InlineData("SELECT 'q''[a]', \"q'[a]\", seq'[a]' -- q'[it's]'\n/* q'[it's]' */", "SELECT 'q''[a]', \"q'[a]\", seq'[a]' -- q'[it's]'\n/* q'[it's]' */")]
    [InlineData("SELECT q'[abc'", "SELECT q'[abc'")]
    [InlineData("SELECT q'['", "SELECT q'['")]
    [InlineData("SELECT q'''", "SELECT q'''")]
    [InlineData("SELECT nq'", "SELECT nq'")]
    public void AnOracleAlternativeQuote_CanBeWrittenAsAnOrdinaryString(string sql, string expected)
    {
        Assert.Equal(expected, ParameterUtility.OrdinaryOracleQuotes(sql));
    }

    [Fact]
    public void ACypherRelationshipWithoutADirection_IsNotAComment()
    {
        const string cypher = "MATCH (a)--(b {id: ?id}) WHERE a.name <> 'it\\'s ?id' RETURN `?id` // ?id";
        Assert.Equal(cypher.Replace("{id: ?id}", "{id: ?1}"),
            ParameterUtility.ResolveNamedParameters(cypher, ["id"], ParameterUtility.DialectOf("NEO4J")));
    }
}
