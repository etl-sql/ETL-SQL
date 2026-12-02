using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using Xunit;

namespace ETL_SQL.Tests.Core;

/// <summary>
/// The ETL-SQL parameter markers in native SQL (sequential ?, one-based ?1, ?2, and the compiler's
/// @p0) become numbered provider parameters, and nothing else in the native text changes: quoted
/// text, quoted identifiers, comments, PostgreSQL dollar quotes and question-mark operators keep
/// their meaning. The PostgreSQL probe for Academy 002 showed SELECT '?' returning '@p0'.
/// </summary>
public sealed class ParameterMarkerTranslationTests
{
    private static string Translate(string sql, SqlParameterDialect dialect = SqlParameterDialect.Generic, int? count = null, string prefix = "@")
        => ParameterUtility.ProcessParameters(sql, prefix, dialect, count);

    [Theory]
    [InlineData("SELECT ?", "SELECT @p0")]
    [InlineData("SELECT ? + ?", "SELECT @p0 + @p1")]
    [InlineData("SELECT ?1", "SELECT @p0")]
    [InlineData("SELECT ?2 - ?1", "SELECT @p1 - @p0")]
    [InlineData("WHERE a = ?1 OR b = ?1", "WHERE a = @p0 OR b = @p0")]
    [InlineData("SELECT ?12", "SELECT @p11")]
    [InlineData("SELECT ?, ?2, ?", "SELECT @p0, @p1, @p1")]
    [InlineData("WHERE id = @p0 AND x = ?", "WHERE id = @p0 AND x = @p0")]
    public void Markers_BecomeNumberedParameters(string sql, string expected)
        => Assert.Equal(expected, Translate(sql));

    [Fact]
    public void Prefix_IsAppliedToEveryMarker()
        => Assert.Equal("SELECT :p0, :p1, :p0 FROM dual", Translate("SELECT ?, ?2, @p0 FROM dual", SqlParameterDialect.Oracle, prefix: ":"));

    [Theory]
    [InlineData(SqlParameterDialect.Generic)]
    [InlineData(SqlParameterDialect.SqlServer)]
    [InlineData(SqlParameterDialect.Postgres)]
    [InlineData(SqlParameterDialect.MySql)]
    [InlineData(SqlParameterDialect.Oracle)]
    [InlineData(SqlParameterDialect.Sqlite)]
    public void QuotedTextAndComments_AreNotTranslated(SqlParameterDialect dialect)
    {
        const string sql = "SELECT '?', 'it''s ?1', \"col?\", ? -- why ?\n/* still ?2 */ FROM t WHERE x = ?1";
        Assert.Equal("SELECT '?', 'it''s ?1', \"col?\", @p0 -- why ?\n/* still ?2 */ FROM t WHERE x = @p0", Translate(sql, dialect));
    }

    [Theory]
    [InlineData(SqlParameterDialect.SqlServer, "SELECT [what?] FROM t WHERE a = ?", "SELECT [what?] FROM t WHERE a = @p0")]
    [InlineData(SqlParameterDialect.Sqlite, "SELECT [what?], `why?` FROM t WHERE a = ?", "SELECT [what?], `why?` FROM t WHERE a = @p0")]
    [InlineData(SqlParameterDialect.MySql, "SELECT `why?`, 'it\\'s ?', \"a?\" # note ?\nFROM t WHERE a = ?", "SELECT `why?`, 'it\\'s ?', \"a?\" # note ?\nFROM t WHERE a = @p0")]
    [InlineData(SqlParameterDialect.Oracle, "SELECT q'[it's ?]' FROM dual WHERE a = ?", "SELECT q'[it's ?]' FROM dual WHERE a = :p0")]
    public void DialectQuoting_IsNotTranslated(SqlParameterDialect dialect, string sql, string expected)
        => Assert.Equal(expected, Translate(sql, dialect, prefix: dialect == SqlParameterDialect.Oracle ? ":" : "@"));

    [Theory]
    [InlineData("SELECT $$ ? $$, ?", "SELECT $$ ? $$, @p0")]
    [InlineData("SELECT $body$ it's ?1 $body$, ?1", "SELECT $body$ it's ?1 $body$, @p0")]
    [InlineData("SELECT E'it\\'s ?', ?", "SELECT E'it\\'s ?', @p0")]
    [InlineData("SELECT $1, ?", "SELECT $1, @p0")]
    [InlineData("/* outer /* inner ? */ still ? */ SELECT ?", "/* outer /* inner ? */ still ? */ SELECT @p0")]
    [InlineData("SELECT doc ?| array['a'], doc ?& array['b'], doc @? '$.a', ?", "SELECT doc ?| array['a'], doc ?& array['b'], doc @? '$.a', @p0")]
    [InlineData("SELECT a ?-| b, a ?# b, ?1", "SELECT a ?-| b, a ?# b, @p0")]
    public void PostgresNativeSyntax_IsPreserved(string sql, string expected)
        => Assert.Equal(expected, Translate(sql, SqlParameterDialect.Postgres));

    [Fact]
    public void IdentifierThatStartsLikeACompilerName_IsNotTranslated()
        => Assert.Equal("SELECT @pending, @p1x, x@p0, @p0", Translate("SELECT @pending, @p1x, x@p0, @p0"));

    [Fact]
    public void ZeroIndex_IsRejected()
    {
        var ex = Assert.Throws<ExecutionException>(() => Translate("SELECT ?0"));
        Assert.Contains("?0", ex.Message);
        Assert.Contains("start at ?1", ex.Message);
    }

    [Theory]
    [InlineData("SELECT ?3", 2, "marker ?3")]
    [InlineData("SELECT ?, ?, ?", 2, "bare marker number 3")]
    [InlineData("SELECT ?1", 0, "marker ?1")]
    public void MarkerWithoutAValue_IsRejectedByName(string sql, int count, string expected)
    {
        var ex = Assert.Throws<ExecutionException>(() => Translate(sql, count: count));
        Assert.Contains(expected, ex.Message);
        Assert.Contains($"supplies {count} value", ex.Message);
    }

    [Fact]
    public void UnusedValues_AreAllowed()
        => Assert.Equal("SELECT @p1", Translate("SELECT ?2", count: 3));

    [Fact]
    public void MultiStatementBlock_NumbersAcrossStatements()
        => Assert.Equal("INSERT INTO t VALUES (@p0); SELECT * FROM t WHERE a = @p1 AND b = @p0;",
            Translate("INSERT INTO t VALUES (?); SELECT * FROM t WHERE a = ? AND b = ?1;", count: 2));

    [Fact]
    public void UnterminatedQuote_IsLeftForTheDatabase()
        => Assert.Equal("SELECT @p0, 'open ?", Translate("SELECT ?, 'open ?"));

    [Fact]
    public void OdbcBinding_TranslatesIndexedMarkersToOrderedPositions()
    {
        var (sql, values) = ETL_SQL.Connectors.Odbc.OdbcDataSource.BindPositionally(
            "SELECT ?2, ?1, ?2, '?'", ["first", "second"]);
        Assert.Equal("SELECT ?, ?, ?, '?'", sql);
        Assert.Equal(new object?[] { "second", "first", "second" }, values);
    }

    [Fact]
    public void OdbcBinding_KeepsSequentialMarkersInOrder()
    {
        var (sql, values) = ETL_SQL.Connectors.Odbc.OdbcDataSource.BindPositionally("SELECT ? + ?", [1, 2]);
        Assert.Equal("SELECT ? + ?", sql);
        Assert.Equal(new object?[] { 1, 2 }, values);
    }
}
