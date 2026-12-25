using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>A column that the target does not have is an error. Its value used to be lost (#445).</summary>
public sealed class InsertColumnListTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("etlsql-445-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private string Setup => $@"CREATE TABLE #t (code VARCHAR(20), name VARCHAR(20)); CREATE TABLE #s (code VARCHAR(20), name VARCHAR(20));
        INSERT INTO #s VALUES ('1', 'x'); INSERT INTO #t VALUES ('9', 'old');
        CREATE CONNECTION csv AS FLATFILE('{PathOf("o.csv")}', HEADER=TRUE); CREATE CONNECTION js AS JSON('{PathOf("o.json")}');
        CREATE CONNECTION db AS SQLITE(DATABASE='{PathOf("o.db")}'); CREATE TABLE db.t (code VARCHAR(20), name VARCHAR(20));
        ";

    private string PathOf(string file) => Path.Combine(_root, file).Replace('\\', '/');

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("INSERT INTO #t (code, nmae) VALUES ('1', '2')", "nmae")]
    [InlineData("INSERT INTO #t (code, nmae) SELECT code, name FROM #s", "nmae")]
    [InlineData("INSERT INTO #t (code, nmae) SELECT code, name FROM #s WHERE 1 = 0", "nmae")]
    [InlineData("INSERT INTO #t (code, nmae) SELECT code, name FROM #s UNION ALL SELECT '3', '4'", "nmae")]
    [InlineData("INSERT INTO #t (code, nmae) OUTPUT INSERTED.code INTO #s (code) VALUES ('1', '2')", "nmae")]
    [InlineData("MERGE INTO #t AS t USING #s AS s ON t.code = s.code WHEN NOT MATCHED THEN INSERT (code, nmae) VALUES (s.code, s.name)", "nmae")]
    [InlineData("MERGE INTO #t AS t USING #s AS s ON t.code <> s.code WHEN MATCHED THEN UPDATE SET nmae = s.name", "nmae")]
    [InlineData("SELECT code, name INTO csv FROM #s; INSERT INTO csv (code, nmae) VALUES ('1', '2')", "nmae")]
    [InlineData("SELECT code, name INTO csv FROM #s; INSERT INTO csv (code, nmae) SELECT code, name FROM #s", "nmae")]
    [InlineData("SELECT code, name INTO js FROM #s; INSERT INTO js (code, nmae) VALUES ('1', '2')", "nmae")]
    [InlineData("INSERT INTO db.t (code, nmae) VALUES ('1', '2')", "nmae")]
    [InlineData("INSERT INTO db.t (code, nmae) SELECT code, name FROM #s", "nmae")]
    [InlineData("BULK INSERT #t (code, nmae) FROM '{in}' WITH (FIRSTROW = 2)", "nmae")]
    [InlineData("INSERT INTO #t (code, CODE) VALUES ('1', '2')", "more than once")]
    [InlineData("INSERT INTO #t (code, code) SELECT code, name FROM #s", "more than once")]
    [InlineData("INSERT INTO db.t (code, code) VALUES ('1', '2')", "")]
    [InlineData("MERGE INTO #t AS t USING #s AS s ON t.code = s.code WHEN NOT MATCHED THEN INSERT (code, code) VALUES (s.code, s.name)", "more than once")]
    [InlineData("MERGE INTO #t AS t USING #s AS s ON t.code <> s.code WHEN MATCHED THEN UPDATE SET name = 'a', name = 'b'", "more than once")]
    [InlineData("BULK INSERT #t (code, code) FROM '{in}' WITH (FIRSTROW = 2)", "more than once")]
    public async Task AWrongColumnList_IsAnError_AndWritesNothing(string statement, string message)
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "in.csv"), "name,code\nann,1\n");
        await using var evaluator = New();
        await RunAsync(evaluator, Setup);
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => RunAsync(evaluator, statement.Replace("{in}", PathOf("in.csv")) + ";"));
        Assert.Contains(message, error.Message);
        await RunAsync(evaluator, "SELECT CONCAT(code, name) AS v FROM #t;");
        Assert.Equal("9old", Assert.Single(evaluator.LastResult!.Rows)[0]);
    }

    [Theory]
    [InlineData("INSERT INTO #t (NAME, Code) VALUES ('n', '1'); SELECT CONCAT(code, name) AS v FROM #t WHERE code = '1'", "1n")]
    [InlineData("INSERT INTO #t ([name], [code]) SELECT name, code FROM #s; SELECT CONCAT(code, name) AS v FROM #t WHERE code = '1'", "1x")]
    // UPDATE keeps the rule of SQLite and MySQL: the last value wins.
    [InlineData("UPDATE #t SET name = 'a', name = 'b' WHERE code = '9'; SELECT CONCAT(code, name) AS v FROM #t", "9b")]
    [InlineData("INSERT INTO csv (code, other) VALUES ('1', '2'); SELECT CONCAT(code, other) AS v FROM csv", "12")]
    public async Task ACorrectColumnList_StillWorks(string statement, string expected)
    {
        await using var evaluator = New();
        await RunAsync(evaluator, Setup + statement + ";");
        Assert.Equal(expected, Assert.Single(evaluator.LastResult!.Rows)[0]?.ToString());
    }

    private Evaluator New()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.SecurityService.ApprovedSafeZones.Add(_root);
        return evaluator;
    }

    private static Task RunAsync(Evaluator evaluator, string sql) => evaluator.Evaluate(new Lexer(sql).TokenizeToScript());
}
