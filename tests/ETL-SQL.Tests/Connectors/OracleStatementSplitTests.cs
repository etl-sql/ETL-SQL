using ETL_SQL.Connectors.Oracle;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// ODP.NET runs one statement at a time, so an Oracle EXECUTE block is split on ';'. A PL/SQL unit
/// has semicolons of its own and used to be cut into broken pieces; it now runs whole, up to a line
/// holding only '/' (the SQL*Plus terminator) or the end of the block.
/// </summary>
public sealed class OracleStatementSplitTests
{
    [Fact]
    public void PlainStatements_SplitOnSemicolons()
    {
        Assert.Equal(["SELECT 1 FROM dual", "SELECT 'a;b' FROM dual"],
            OracleDataSource.SplitOracleStatements("SELECT 1 FROM dual; SELECT 'a;b' FROM dual;"));
    }

    [Fact]
    public void AnonymousBlock_RunsWholeToTheSlash()
    {
        const string sql = "BEGIN\n  INSERT INTO t VALUES (1);\n  UPDATE t SET x = 2;\nEND;\n/\nSELECT * FROM t;";
        Assert.Equal(["BEGIN\n  INSERT INTO t VALUES (1);\n  UPDATE t SET x = 2;\nEND;", "SELECT * FROM t"],
            OracleDataSource.SplitOracleStatements(sql));
    }

    [Theory]
    [InlineData("CREATE OR REPLACE PROCEDURE p(a IN NUMBER) AS BEGIN NULL; END;")]
    [InlineData("CREATE PROCEDURE p AS BEGIN NULL; END;")]
    [InlineData("create or replace editionable function f return number as begin return 1; end;")]
    [InlineData("CREATE OR REPLACE PACKAGE BODY k AS PROCEDURE p IS BEGIN NULL; END; END;")]
    [InlineData("DECLARE n NUMBER; BEGIN n := 1; END;")]
    public void ProgramUnit_WithoutASlash_RunsToTheEnd(string unit)
    {
        Assert.Equal([unit], OracleDataSource.SplitOracleStatements(unit));
    }

    [Fact]
    public void StatementsAroundAUnit_StillSplit()
    {
        const string sql = "CREATE TABLE t (x NUMBER);\nCREATE OR REPLACE PROCEDURE p AS BEGIN INSERT INTO t VALUES (1); END;\n/\nINSERT INTO t VALUES (2); COMMIT";
        Assert.Equal(["CREATE TABLE t (x NUMBER)", "CREATE OR REPLACE PROCEDURE p AS BEGIN INSERT INTO t VALUES (1); END;",
                      "INSERT INTO t VALUES (2)", "COMMIT"],
            OracleDataSource.SplitOracleStatements(sql));
    }

    [Fact]
    public void BeginInsideAString_IsNotAUnit()
    {
        Assert.Equal(["SELECT 'BEGIN; x' FROM dual", "SELECT 2 FROM dual"],
            OracleDataSource.SplitOracleStatements("SELECT 'BEGIN; x' FROM dual; SELECT 2 FROM dual"));
    }

    // ── #495: comments, alternative quotes and quoted names ──

    [Theory]
    [InlineData("SELECT 1 -- first; it's one\nFROM dual")]
    [InlineData("SELECT 1 /* a; b's */ FROM dual")]
    [InlineData("SELECT q'[it's; here]' FROM dual")]
    [InlineData("SELECT nq'{it's; here}' FROM dual")]
    [InlineData("SELECT NQ'!it's; here!' FROM dual")]
    [InlineData("SELECT x AS \"a;b's\" FROM t")]
    public void ASemicolonOrApostropheOutsideTheCode_DoesNotSplit(string statement)
    {
        Assert.Equal([statement, "SELECT 2 FROM dual"],
            OracleDataSource.SplitOracleStatements(statement + ";\nSELECT 2 FROM dual;"));
    }

    [Fact]
    public void AComment_IsNotAStatementOfItsOwn()
    {
        Assert.Equal(["SELECT 1 FROM dual", "-- second\nSELECT 2 FROM dual"],
            OracleDataSource.SplitOracleStatements("SELECT 1 FROM dual;\n-- second\nSELECT 2 FROM dual;\n/* done; */ -- end"));
    }

    [Theory]
    [InlineData("-- load; then count\n")]
    [InlineData("/* it's a block; */ ")]
    public void ACommentBeforeAProgramUnit_KeepsTheUnitWhole(string comment)
    {
        var unit = comment + "BEGIN\n  INSERT INTO t VALUES (1);\n  UPDATE t SET x = 2;\nEND;";
        Assert.Equal(["SELECT 1 FROM dual", unit, "SELECT 2 FROM dual"],
            OracleDataSource.SplitOracleStatements("SELECT 1 FROM dual;" + unit + "\n/\nSELECT 2 FROM dual"));
    }

    [Theory]
    [InlineData("SELECT ':p0' FROM t WHERE a = :p1")]
    [InlineData("SELECT 'it''s :p0' FROM t WHERE a = :p1")]
    [InlineData("SELECT q'[it's :p0]' FROM t WHERE a = :p1")]
    [InlineData("SELECT nq'(it's :p0)' FROM t WHERE a = :p1")]
    [InlineData("SELECT x AS \"it's :p0\" FROM t WHERE a = :p1")]
    [InlineData("SELECT 1 -- it's :p0\nFROM t WHERE a = :p1")]
    [InlineData("SELECT 1 /* it's :p0 */ FROM t WHERE a = :p1")]
    public void AParameterNameOutsideTheCode_IsNotBound(string statement)
    {
        Assert.Equal([1], OracleDataSource.ReferencedParameterIndexes(statement, 2));
    }

    [Fact]
    public void ReferencedParameters_AreEachBoundOnceInOrderOfUse()
    {
        Assert.Equal([2, 0, 10], OracleDataSource.ReferencedParameterIndexes(
            "SELECT :p2, :p0, :p2, :p10, :p11, :p1x, t:p1 FROM t", 11));
        Assert.Empty(OracleDataSource.ReferencedParameterIndexes("SELECT :p0 FROM dual", 0));
    }
}
