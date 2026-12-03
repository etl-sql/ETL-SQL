using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// EX10: a native block may name its tables with the ETL-SQL connection qualifier
/// (<c>FROM ehr.dbo.T</c>), which the database does not know, so the block removes it. It is removed
/// only from SQL code: text in a string, quoted identifier or comment reaches the database as written.
/// The old regex removed it everywhere, so <c>'see ehr.notes'</c> arrived as <c>'see notes'</c>.
/// </summary>
public sealed class NativeBlockQualifierTests
{
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    [Fact]
    public async Task ABlock_KeepsTheQualifierInsideStringsAndComments()
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-qualifier-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            var dir = directory.Replace('\\', '/');
            await evaluator.Evaluate(Parse(
                $"CREATE CONNECTION db AS SQLITE(DATABASE = '{dir}/q.db');\n" +
                "EXECUTE db BEGIN\n    CREATE TABLE notes (v TEXT);\n    INSERT INTO notes VALUES ('x');\nEND\n" +
                "EXECUTE db INTO #r\nBEGIN\n" +
                "    SELECT 'see db.notes' AS literal, db.notes.v AS qualified -- db.notes\n" +
                "    FROM db.notes;\nEND\n" +
                "SELECT * FROM #r;"));

            var row = Assert.Single(evaluator.LastResult!.Rows);
            Assert.Equal("see db.notes", row["literal"]);
            Assert.Equal("x", row["qualified"]);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("SELECT * FROM m.Employee", "SELECT * FROM Employee")]
    [InlineData("SELECT * FROM m.dbo.Employee", "SELECT * FROM dbo.Employee")]
    [InlineData("SELECT (m.Price * m.Qty) AS Total", "SELECT (Price * Qty) AS Total")]
    [InlineData("SELECT m.a FROM m.t1 JOIN m.t2 ON m.t1.Id = m.t2.Id", "SELECT a FROM t1 JOIN t2 ON t1.Id = t2.Id")]
    [InlineData("SELECT * FROM M.t1, m.t2", "SELECT * FROM t1, t2")]
    [InlineData("SELECT * FROM ARCHIVE.dbo.Orders", "SELECT * FROM ARCHIVE.dbo.Orders")]
    [InlineData("SELECT * FROM schema.m.table", "SELECT * FROM schema.m.table")]
    [InlineData("SELECT * FROM other.t", "SELECT * FROM other.t")]
    [InlineData("WHERE note = 'use m.x' AND n = 'it''s m.y'", "WHERE note = 'use m.x' AND n = 'it''s m.y'")]
    [InlineData("SELECT 1 -- m.x\nFROM m.t /* m.y */", "SELECT 1 -- m.x\nFROM t /* m.y */")]
    [InlineData("SELECT \"m.x\" FROM m.t", "SELECT \"m.x\" FROM t")]
    [InlineData("", "")]
    public void Generic_StripsOnlyInCode(string sql, string expected)
        => Assert.Equal(expected, ParameterUtility.StripQualifier(sql, "m", SqlParameterDialect.Generic));

    [Fact]
    public void AnyCaseOfTheConnectionName_IsStripped()
        => Assert.Equal(
            "SELECT * FROM table1, table2, table3",
            ParameterUtility.StripQualifier("SELECT * FROM MYCONN.table1, myconn.table2, MyConn.table3", "MyConn"));

    [Theory]
    [InlineData(SqlParameterDialect.SqlServer, "SELECT [ehr.x] FROM ehr.dbo.T", "SELECT [ehr.x] FROM dbo.T")]
    [InlineData(SqlParameterDialect.Postgres, "SELECT $$ehr.x$$, E'\\'ehr.y' FROM ehr.t", "SELECT $$ehr.x$$, E'\\'ehr.y' FROM t")]
    [InlineData(SqlParameterDialect.MySql, "SELECT `ehr.x`, 'it\\'s ehr.y' FROM ehr.t # ehr.z", "SELECT `ehr.x`, 'it\\'s ehr.y' FROM t # ehr.z")]
    [InlineData(SqlParameterDialect.Oracle, "SELECT q'[ehr.x]' FROM ehr.t", "SELECT q'[ehr.x]' FROM t")]
    public void EachDialect_KeepsItsOwnQuoting(SqlParameterDialect dialect, string sql, string expected)
        => Assert.Equal(expected, ParameterUtility.StripQualifier(sql, "ehr", dialect));

    [Theory]
    [InlineData("MSSQL", SqlParameterDialect.SqlServer)]
    [InlineData("POSTGRES", SqlParameterDialect.Postgres)]
    [InlineData("MYSQL", SqlParameterDialect.MySql)]
    [InlineData("ORACLE", SqlParameterDialect.Oracle)]
    [InlineData("SQLITE", SqlParameterDialect.Sqlite)]
    [InlineData("sqlite", SqlParameterDialect.Sqlite)]
    [InlineData("ODBC", SqlParameterDialect.Generic)]
    [InlineData("SNOWFLAKE", SqlParameterDialect.Snowflake)]
    [InlineData("BIGQUERY", SqlParameterDialect.BigQuery)]
    public void ConnectorDialects_MapToTheirScanner(string connectorDialect, SqlParameterDialect expected)
        => Assert.Equal(expected, ParameterUtility.DialectOf(connectorDialect));
}
