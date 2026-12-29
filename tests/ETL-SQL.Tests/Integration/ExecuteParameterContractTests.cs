using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>
/// EXECUTE ... WITH on real PostgreSQL, SQL Server and Oracle: sequential ?, indexed ?1, ?2, and
/// native text that only looks like a marker. Before the fix PostgreSQL returned SELECT '?' as
/// '@p0' whenever WITH supplied a value, and Oracle restarted bare markers in every statement.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Database collection")]
public sealed class ExecuteParameterContractTests(DatabaseFixture fixture)
{
    internal static async Task<Evaluator> Connect(string connection)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var evaluator = provider.GetRequiredService<Evaluator>();
        await Run(evaluator, connection);
        return evaluator;
    }

    internal static Task Run(Evaluator evaluator, string script)
        => evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());

    internal static async Task<Dictionary<string, object?>> Row(Evaluator evaluator, string script)
    {
        await Run(evaluator, "DROP TABLE IF EXISTS #out;\n" + script + "\nSELECT * FROM #out;");
        var row = Assert.Single(evaluator.LastResult!.Rows);
        return new Dictionary<string, object?>(row.Columns, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Postgres_MarkersBindAndNativeQuestionMarksStay()
    {
        var ev = await Connect($"CREATE CONNECTION db AS POSTGRES('{fixture.PostgresConnectionString}');");

        var row = await Row(ev, """
            EXECUTE db INTO #out WITH (3, 4)
            BEGIN
                SELECT ?2::int - ?1::int AS diff, ?1::int * ?1::int AS sq;
            END
            """);
        Assert.Equal(1L, Convert.ToInt64(row["diff"]));
        Assert.Equal(9L, Convert.ToInt64(row["sq"]));

        row = await Row(ev, """
            EXECUTE db INTO #out WITH (3, 4)
            BEGIN
                -- a comment with ? in it
                SELECT ?::int + ?::int AS total, '?' AS q, 'it''s ?1' AS s, $$ ? $$ AS d, $tag$?2$tag$ AS t,
                       '{"a":1}'::jsonb ?| array['a'] AS any_key,
                       '{"a":1}'::jsonb ?& array['a','b'] AS all_keys, '{"a":1}'::jsonb @? '$.a' AS has_path,
                       1 AS "what?" /* and ?2 here */;
            END
            """);
        Assert.Equal(7L, Convert.ToInt64(row["total"]));
        Assert.Equal("?", row["q"]);
        Assert.Equal("it's ?1", row["s"]);
        Assert.Equal(" ? ", row["d"]);
        Assert.Equal("?2", row["t"]);
        Assert.Equal(true, row["any_key"]);
        Assert.Equal(false, row["all_keys"]);
        Assert.Equal(true, row["has_path"]);
        Assert.Equal(1, Convert.ToInt32(row["what?"]));
    }

    [Fact]
    public async Task Postgres_ValuesKeepTheirTypesAcrossStatements()
    {
        var ev = await Connect($"CREATE CONNECTION db AS POSTGRES('{fixture.PostgresConnectionString}');");
        var row = await Row(ev, """
            DECLARE @name VARCHAR(50) = 'O''Brien?';
            DECLARE @amount DECIMAL(10,2) = 12.50;
            DECLARE @day DATE = '2026-01-02';
            DECLARE @nothing VARCHAR(10) = NULL;
            EXECUTE db INTO #out WITH (@name, @amount, @day, @nothing)
            BEGIN
                CREATE TEMP TABLE exec_param_probe(name text, amount numeric(10,2), day date, nothing text);
                INSERT INTO exec_param_probe VALUES (?1, ?2, ?3, ?4);
                SELECT name, amount, day, nothing IS NULL AS was_null FROM exec_param_probe WHERE name = ?1;
                DROP TABLE exec_param_probe;
            END
            """);
        Assert.Equal("O'Brien?", row["name"]);
        Assert.Equal(12.50m, Convert.ToDecimal(row["amount"]));
        Assert.Equal(new DateOnly(2026, 1, 2), row["day"] switch
        {
            DateOnly d => d,
            DateTime d => DateOnly.FromDateTime(d),
            var other => throw new Xunit.Sdk.XunitException($"day came back as {other?.GetType().Name}: {other}"),
        });
        Assert.Equal(true, row["was_null"]);
    }

    [Fact]
    public async Task SqlServer_MarkersBindAndQuotedTextStays()
    {
        var ev = await Connect($"CREATE CONNECTION db AS MSSQL('{fixture.SqlConnectionString}');");
        var row = await Row(ev, """
            DECLARE @day DATE = '2026-01-02';
            EXECUTE db INTO #out WITH (3, 4, 'O''Brien?', @day, NULL)
            BEGIN
                -- why ?
                SELECT ?2 - ?1 AS diff, ?3 AS name, CAST(?4 AS date) AS day, CASE WHEN ?5 IS NULL THEN 1 ELSE 0 END AS was_null,
                       '?' AS q, 'it''s ?1' AS s, 1 AS [what?] /* ?2 */;
            END
            """);
        Assert.Equal(1L, Convert.ToInt64(row["diff"]));
        Assert.Equal("O'Brien?", row["name"]);
        Assert.Equal(1, Convert.ToInt32(row["was_null"]));
        Assert.Equal("?", row["q"]);
        Assert.Equal("it's ?1", row["s"]);
        Assert.Equal(1, Convert.ToInt32(row["what?"]));
        Assert.NotNull(row["day"]);
    }

    [Fact]
    public async Task SqlServer_ANestedCommentIsSkippedWhole()
    {
        var ev = await Connect($"CREATE CONNECTION db AS MSSQL('{fixture.SqlConnectionString}');");
        var row = await Row(ev, """
            EXECUTE db INTO #out WITH (3, 4)
            BEGIN
                SELECT /* outer ? /* inner ? */ still ? and ?9 */ ? AS a, ? AS b;
            END
            """);
        Assert.Equal(3L, Convert.ToInt64(row["a"]));
        Assert.Equal(4L, Convert.ToInt64(row["b"]));
    }

    [Fact]
    public async Task Oracle_MarkersBindAndQuotedTextStays()
    {
        var ev = await Connect($"CREATE CONNECTION db AS ORACLE('{fixture.OracleConnectionString}');");
        var row = await Row(ev, """
            EXECUTE db INTO #out WITH (3, 4)
            BEGIN
                SELECT ? AS a, ? AS b, ?1 AS c, '?' AS q, q'[what ?]' AS s FROM dual
            END
            """);
        Assert.Equal(3L, Convert.ToInt64(row["a"]));
        Assert.Equal(4L, Convert.ToInt64(row["b"]));
        Assert.Equal(3L, Convert.ToInt64(row["c"]));
        Assert.Equal("?", row["q"]);
        Assert.Equal("what ?", row["s"]);
    }

    [Fact]
    public async Task Oracle_CommentsAndAlternativeQuotesNeitherSplitNorBind()
    {
        var ev = await Connect($"CREATE CONNECTION db AS ORACLE('{fixture.OracleConnectionString}');");
        var row = await Row(ev, """
            EXECUTE db INTO #out WITH (3, 4)
            BEGIN
                -- first; it's a check of :p1 and ?
                SELECT 0 AS a FROM dual WHERE 1 = ?;
                -- a unit; with a comment before it
                DECLARE n NUMBER; BEGIN n := 1; NULL; END;
            /
                SELECT ?2 AS a, q'[it's; :p0 ?]' AS s, nq'{it's; ?1}' AS n /* c; :p0 */ FROM dual;
                /* done; it's over */
            END
            """);
        Assert.Equal(4L, Convert.ToInt64(row["a"]));
        Assert.Equal("it's; :p0 ?", row["s"]);
        Assert.Equal("it's; ?1", row["n"]);
    }

    [Connectors.SqlServerOdbcFact]
    [Trait("Connector", "ODBC")]
    public async Task Odbc_MarkersInCommentsAndQuotedNamesNeitherShiftNorSuppressValues()
    {
        var sql = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(fixture.SqlConnectionString);
        var odbc = new System.Data.Odbc.OdbcConnectionStringBuilder
        {
            ["Driver"] = Connectors.SqlServerOdbcFactAttribute.Driver,
            ["Server"] = sql.DataSource,
            ["UID"] = sql.UserID,
            ["PWD"] = sql.Password,
            ["TrustServerCertificate"] = "yes"
        };
        var ev = await Connect($"CREATE CONNECTION db AS ODBC('{odbc.ConnectionString}');");
        var row = await Row(ev, """
            EXECUTE db INTO #out WITH (3, 4, 'O''Brien?')
            BEGIN
                -- it's @p2 or ?
                SELECT CAST(?2 AS INT) - CAST(?1 AS INT) AS diff, ?3 AS name, '?' AS q, 1 AS [it's ?] /* it's ?2 */,
                       CAST(?1 AS INT) AS again;
            END
            """);
        Assert.Equal(1L, Convert.ToInt64(row["diff"]));
        Assert.Equal("O'Brien?", row["name"]);
        Assert.Equal("?", row["q"]);
        Assert.Equal(1, Convert.ToInt32(row["it's ?"]));
        Assert.Equal(3, Convert.ToInt32(row["again"]));

        // A value that no marker uses is not sent.
        Assert.Equal(7, Convert.ToInt32((await Row(ev, "EXECUTE db INTO #out WITH (3) BEGIN SELECT 7 AS a -- @p0\nEND"))["a"]));
    }

    [Fact]
    public async Task Postgres_NamedParametersReuseAcrossStatementsAndAllowJsonbQuestionMark()
    {
        var ev = await Connect($"CREATE CONNECTION db AS POSTGRES('{fixture.PostgresConnectionString}');");
        var row = await Row(ev, """
            DECLARE @tag VARCHAR(20) = 'alpha';
            DECLARE @jsonKey VARCHAR(20) = 'a';
            EXECUTE db INTO #out WITH (tag = @tag, jsonKey = @jsonKey)
            BEGIN
                CREATE TEMP TABLE np_probe(tag text, doc jsonb);
                INSERT INTO np_probe VALUES (?tag, '{"a":1}'::jsonb);
                SELECT tag, doc ? ?jsonKey AS has_key FROM np_probe WHERE tag = ?TAG;
                DROP TABLE np_probe;
            END
            """);
        Assert.Equal("alpha", row["tag"]);
        Assert.Equal(true, row["has_key"]);
    }

    [Fact]
    public async Task SqlServer_NamedParametersReuseAcrossStatements()
    {
        var ev = await Connect($"CREATE CONNECTION db AS MSSQL('{fixture.SqlConnectionString}');");
        var row = await Row(ev, """
            DECLARE @tag VARCHAR(20) = 'alpha';
            DECLARE @amount INT = 42;
            EXECUTE db INTO #out WITH (tag = @tag, amount = @amount)
            BEGIN
                CREATE TABLE #np_probe (tag NVARCHAR(50), amount INT);
                INSERT INTO #np_probe VALUES (?tag, ?amount);
                SELECT tag, amount FROM #np_probe WHERE tag = ?TAG AND amount = ?amount;
                DROP TABLE #np_probe;
            END
            """);
        Assert.Equal("alpha", row["tag"]);
        Assert.Equal(42L, Convert.ToInt64(row["amount"]));
    }

    [Fact]
    public async Task Oracle_NamedParametersReuseAcrossStatements()
    {
        var ev = await Connect($"CREATE CONNECTION db AS ORACLE('{fixture.OracleConnectionString}');");
        var row = await Row(ev, """
            DECLARE @a INT = 7;
            DECLARE @b INT = 3;
            EXECUTE db INTO #out WITH (a = @a, b = @b)
            BEGIN
                DECLARE
                    v_sum NUMBER;
                BEGIN
                    v_sum := ?a + ?b;
                END;
                /
                SELECT ?A - ?b AS diff, ?a * ?a AS sq FROM dual
            END
            """);
        Assert.Equal(4L, Convert.ToInt64(row["diff"]));
        Assert.Equal(49L, Convert.ToInt64(row["sq"]));
    }
}

[Trait("Category", "Integration")]
[Collection("MySQL collection")]
public sealed class MySqlExecuteParameterContractTests(MySqlFixture fixture)
{
    [Fact]
    public async Task MySql_MarkersBindAndQuotedTextStays()
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS MYSQL('{fixture.MySqlConnectionString}');");
        var row = await ExecuteParameterContractTests.Row(ev, """
            EXECUTE db INTO #out WITH (3, 4, 'O''Brien?')
            BEGIN
                # why ?
                SELECT ?2 - ?1 AS diff, ? + ? AS total, ?3 AS name, '?' AS q, 'it''s ?1' AS s, 1 AS `what?`;
            END
            """);
        Assert.Equal(1L, Convert.ToInt64(row["diff"]));
        Assert.Equal(7L, Convert.ToInt64(row["total"]));
        Assert.Equal("O'Brien?", row["name"]);
        Assert.Equal("?", row["q"]);
        Assert.Equal("it's ?1", row["s"]);
        Assert.Equal(1, Convert.ToInt32(row["what?"]));
    }

    [Fact]
    public async Task MySql_NamedParametersReuseAcrossStatements()
    {
        var ev = await ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS MYSQL('{fixture.MySqlConnectionString}');");
        var row = await ExecuteParameterContractTests.Row(ev, """
            DECLARE @tag VARCHAR(20) = 'alpha';
            DECLARE @amount INT = 42;
            EXECUTE db INTO #out WITH (tag = @tag, amount = @amount)
            BEGIN
                CREATE TEMPORARY TABLE np_probe (tag VARCHAR(50), amount INT);
                INSERT INTO np_probe VALUES (?tag, ?amount);
                SELECT tag, amount FROM np_probe WHERE tag = ?TAG AND amount = ?amount;
                DROP TEMPORARY TABLE np_probe;
            END
            """);
        Assert.Equal("alpha", row["tag"]);
        Assert.Equal(42L, Convert.ToInt64(row["amount"]));
    }
}
