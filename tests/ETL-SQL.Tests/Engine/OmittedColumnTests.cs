using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Tests.Engine;

/// <summary>IDENTITY stored NULL (#357), and other values or rules were lost without an error (#380, #381).</summary>
public class OmittedColumnTests
{
    private const string Table = "CREATE TABLE #x (id INT IDENTITY, v INT); ";

    [Theory]
    [InlineData("INSERT INTO #x (v) VALUES (8), (9); INSERT INTO #x VALUES (10); INSERT INTO #x SELECT 11; INSERT INTO #x (v) SELECT 12", "1,8 | 2,9 | 3,10 | 4,11 | 5,12")]
    [InlineData("INSERT INTO #x VALUES (8); INSERT INTO #x VALUES (20, 9); INSERT INTO #x VALUES (10)", "1,8 | 20,9 | 21,10")]
    [InlineData("INSERT INTO #x VALUES (8), (9), (10); DELETE FROM #x WHERE id = 3; INSERT INTO #x VALUES (11)", "1,8 | 2,9 | 4,11")]
    [InlineData("INSERT INTO #x VALUES (8); UPDATE #x SET v = 1 WHERE id = 1; INSERT INTO #x VALUES (9)", "1,1 | 2,9")]
    [InlineData("INSERT INTO #x VALUES (8), (9); TRUNCATE TABLE #x; INSERT INTO #x VALUES (10)", "1,10")]
    [InlineData("INSERT INTO #x VALUES (8); BEGIN TRANSACTION; INSERT INTO #x VALUES (9); ROLLBACK; INSERT INTO #x VALUES (10)", "1,8 | 3,10")]
    [InlineData("INSERT INTO #x VALUES (8), (9); BEGIN TRANSACTION; TRUNCATE TABLE #x; ROLLBACK; INSERT INTO #x VALUES (10)", "1,8 | 2,9 | 3,10")]
    [InlineData("SET WHAT_IF ON; INSERT INTO #x VALUES (8); SET WHAT_IF OFF; INSERT INTO #x VALUES (9)", "1,9")]
    [InlineData("MERGE INTO #x AS t USING (SELECT 5 AS v) AS s ON t.v = s.v WHEN NOT MATCHED THEN INSERT (v) VALUES (s.v); INSERT INTO #x VALUES (6)", "1,5 | 2,6")]
    [InlineData("MERGE INTO #x AS t USING (SELECT 5 AS v) AS s ON t.v = s.v WHEN NOT MATCHED THEN INSERT VALUES (s.v)", "1,5")]
    public async Task Identity_gives_each_row_its_own_number(string script, string expected) =>
        Assert.Equal("id,v: " + expected, await QueryResultText.RunAsync(Table + script + "; SELECT id, v FROM #x ORDER BY id;"));

    [Fact]
    public async Task Identity_uses_its_first_number_and_step() =>
        Assert.Equal("id,v: 100,1 | 90,3 | 95,2", await QueryResultText.RunAsync(
            "CREATE TABLE #x (v INT, id BIGINT IDENTITY(100, -5) PRIMARY KEY); INSERT INTO #x VALUES (1), (2), (3); SELECT id, v FROM #x ORDER BY v;"));

    [Fact]
    public async Task Identity_starts_again_when_the_statement_runs_again() =>
        Assert.Equal("id,v: 1,2", await QueryResultText.RunAsync(
            "DECLARE @i INT = 0; WHILE @i < 2 BEGIN DROP TABLE IF EXISTS #x; " + Table + "SET @i = @i + 1; INSERT INTO #x VALUES (@i); END; SELECT id, v FROM #x;"));

    [Fact]
    public async Task Output_returns_the_new_numbers() =>
        Assert.Equal("id: 1 | 2", await QueryResultText.RunAsync(
            Table + "CREATE TABLE #o (id INT); INSERT INTO #x (v) OUTPUT INSERTED.id INTO #o VALUES (8), (9); SELECT id FROM #o ORDER BY id;"));

    [Theory]
    [InlineData(Table + "INSERT INTO #x (id, v) VALUES (NULL, 8);", "Column 'id' does not allow nulls")]
    [InlineData("CREATE TABLE #y (id TINYINT IDENTITY(255), v INT); INSERT INTO #y VALUES (8), (9);", "has no more numbers for its type TINYINT")]
    [InlineData("CREATE TABLE #y (id VARCHAR(5) IDENTITY, v INT);", "needs a whole-number type")]
    [InlineData("CREATE TABLE #y (id MONEY IDENTITY, v INT);", "needs a whole-number type")]
    [InlineData("CREATE TABLE #y (id DECIMAL(9, 2) IDENTITY, v INT);", "needs a whole-number type")]
    [InlineData("CREATE TABLE #a (x INT, y INT); INSERT INTO #a VALUES (1, 2, 3);", "a row has 3 value(s), but 2 are needed")]
    [InlineData("CREATE TABLE #a (x INT, y INT); INSERT INTO #a VALUES (1, 2), (3);", "a row has 1 value(s), but 2 are needed")]
    [InlineData("CREATE TABLE #a (x INT, y INT); INSERT INTO #a (x, y) VALUES (1);", "a row has 1 value(s), but 2 are needed")]
    [InlineData("CREATE TABLE #a (x INT, y INT); INSERT INTO #a (x) VALUES (1, 2);", "a row has 2 value(s), but 1 are needed")]
    [InlineData("CREATE TABLE #a (x INT, y INT); MERGE INTO #a AS t USING (SELECT 1 AS x) AS s ON t.x = s.x WHEN NOT MATCHED THEN INSERT (x, y) VALUES (s.x);", "a row has 1 value(s), but 2 are needed")]
    [InlineData("CREATE TABLE #a (x INT, y INT DEFAULT 7 NOT NULL); INSERT INTO #a VALUES (1, NULL);", "Column 'y' does not allow nulls")]
    [InlineData("CREATE TABLE #a (x INT NOT NULL, y INT); ALTER TABLE #a RENAME COLUMN x TO z; INSERT INTO #a (y) VALUES (1);", "Column 'z' does not allow nulls")]
    public async Task A_value_that_has_no_place_is_an_error(string script, string expected) =>
        Assert.Contains(expected, await QueryResultText.ErrorAsync(script));

    [Theory]
    [InlineData("CREATE TABLE #a (x INT, y INT DEFAULT 7); MERGE INTO #a AS t USING (SELECT 1 AS x) AS s ON t.x = s.x WHEN NOT MATCHED THEN INSERT (x) VALUES (s.x); SELECT * FROM #a;", "x,y: 1,7")]
    [InlineData("CREATE TABLE #a (x INT); INSERT INTO #a VALUES (1); CREATE TABLE IF NOT EXISTS #a (x INT); SELECT * FROM #a;", "x: 1")]
    [InlineData("CREATE TABLE #a (x INT, y INT DEFAULT 7 NOT NULL, z INT DEFAULT (3 + 1) * 2 NULL); INSERT INTO #a (x) VALUES (1); SELECT * FROM #a;", "x,y,z: 1,7,8")]
    [InlineData(Table + "ALTER TABLE #x RENAME COLUMN id TO k; INSERT INTO #x VALUES (2); SELECT * FROM #x;", "k,v: 1,2")]
    public async Task A_table_keeps_its_rules_and_rows(string script, string expected) =>
        Assert.Equal(expected, await QueryResultText.RunAsync(script));

    [Theory]
    [InlineData("id INT IDENTITY(1, 0)", "cannot be 0")]
    [InlineData("id INT IDENTITY(1.5)", "whole number")]
    [InlineData("id INT IDENTITY, k INT IDENTITY", "only one IDENTITY")]
    [InlineData("id INT IDENTITY DEFAULT 5", "both IDENTITY and DEFAULT")]
    public void An_impossible_identity_is_a_syntax_error(string columns, string expected) =>
        Assert.Contains(ParseScript($"CREATE TABLE #x ({columns});").Diagnostics, diagnostic => diagnostic.Message.Contains(expected));

    [Theory]
    [InlineData("id INT IDENTITY", "IDENTITY")]
    [InlineData("id INT IDENTITY(5, -2)", "IDENTITY(5, -2)")]
    public void The_formatter_keeps_identity(string column, string expected) =>
        Assert.Contains(expected, Parse(Parse($"CREATE TABLE #x ({column});").ToSql()).ToSql());

    [Theory]
    [InlineData("MSSQL", "id INT IDENTITY(1, 1) NOT NULL PRIMARY KEY")]
    [InlineData("SNOWFLAKE", "id INT IDENTITY(1, 1) NOT NULL PRIMARY KEY")]
    [InlineData("POSTGRES", "id INT GENERATED BY DEFAULT AS IDENTITY (START WITH 1 INCREMENT BY 1) NOT NULL PRIMARY KEY")]
    [InlineData("ORACLE", "id INT GENERATED BY DEFAULT AS IDENTITY (START WITH 1 INCREMENT BY 1) NOT NULL PRIMARY KEY")]
    [InlineData("MYSQL", "id INT AUTO_INCREMENT NOT NULL PRIMARY KEY")]
    public void A_database_gets_every_rule(string dialect, string identity)
    {
        var sql = Compile("CREATE TABLE d.p (id INT NOT NULL IDENTITY PRIMARY KEY, v INT DEFAULT 3 NOT NULL UNIQUE CHECK (v > 0), "
            + "o INT REFERENCES d.q (k), CONSTRAINT u UNIQUE (id, v), CHECK (v < 9));", dialect);
        Assert.Contains(identity, sql);
        Assert.Matches(@"v INT DEFAULT 3 NOT NULL UNIQUE CHECK \(\(?.?v.? > 0\)?\)", sql);
        Assert.Matches(@"FOREIGN KEY \(o\) REFERENCES .+ \(k\)", sql);
        Assert.Contains("CONSTRAINT u UNIQUE (id, v)", sql);
        Assert.Matches(@"CHECK \(\(?.?v.? < 9\)?\)", sql);
    }

    [Theory]
    [InlineData("SQLITE", "CREATE TABLE d.p (id INT IDENTITY);", "INTEGER PRIMARY KEY")]
    [InlineData("MYSQL", "CREATE TABLE d.p (id INT IDENTITY(5, 1));", "only as IDENTITY(1, 1)")]
    [InlineData("BIGQUERY", "CREATE TABLE d.p (id INT IDENTITY);", "does not support IDENTITY")]
    [InlineData("ORACLE", "CREATE TABLE IF NOT EXISTS d.p (id INT);", "not supported for ORACLE")]
    public void A_rule_that_cannot_be_sent_is_refused(string dialect, string script, string expected) =>
        Assert.Contains(expected, Assert.Throws<ExecutionException>(() => Compile(script, dialect)).Message);

    [Theory]
    [InlineData("MSSQL", "IF OBJECT_ID(N'")]
    [InlineData("POSTGRES", "CREATE TABLE IF NOT EXISTS ")]
    public void A_database_gets_if_not_exists(string dialect, string expected) =>
        Assert.StartsWith(expected, Compile("CREATE TABLE IF NOT EXISTS d.p (id INT);", dialect));

    private static Script ParseScript(string script) => new Parser(new Lexer(script).Tokenize(), script).Parse();

    private static Statement Parse(string script) => ParseScript(script).Statements.Single();

    private static string Compile(string script, string dialect) =>
        DatabaseTableDefinition.Compile((CreateTableStatement)Parse(script), dialect,
            DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<ETL_SQL.Engine.Evaluator>());
}
