using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

public sealed class NativeNamedParameterTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public NativeNamedParameterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"etlsql-np02-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.db");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
        }
        catch { /* best-effort cleanup */ }
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static (Evaluator Evaluator, List<string> Logs) CreateEvaluator()
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger>();
        logger.SuppressConsole = true;
        var logs = new List<string>();
        logger.OnMessage += (msg, _, _) => logs.Add(msg);
        return (provider.GetRequiredService<Evaluator>(), logs);
    }

    private Task RunAsync(Evaluator ev, string script) => ev.Evaluate(Parse(script));

    [Fact]
    public void Parser_ExecuteBlock_NamedWithRoundTripsThroughToSql()
    {
        const string script = """
            EXECUTE db INTO #out WITH (minId = @x, status = 'Active')
            BEGIN
                SELECT id FROM t WHERE id > ?minId AND status = ?status;
            END
            """;

        var stmt = Assert.IsType<ExecutePushdownStatement>(Assert.Single(Parse(script).Statements));
        Assert.Empty(stmt.Parameters);
        Assert.Equal(2, stmt.NamedParameters.Count);
        Assert.Equal("minId", stmt.NamedParameters[0].Name);
        Assert.Equal("status", stmt.NamedParameters[1].Name);

        string serialized = stmt.ToSql();
        Assert.Contains("WITH (minId = @x, status = 'Active')", serialized);

        var reparsed = Assert.IsType<ExecutePushdownStatement>(Assert.Single(Parse(serialized).Statements));
        Assert.Equal(2, reparsed.NamedParameters.Count);
        Assert.Equal("minId", reparsed.NamedParameters[0].Name);
        Assert.Equal("status", reparsed.NamedParameters[1].Name);
    }

    [Fact]
    public void Parser_ExecAt_NamedWithRoundTripsThroughToSql()
    {
        const string script = "EXEC (@sql) AT db INTO #out WITH (minId = @x, limit = 10);";
        var stmt = Assert.IsType<ExecStatement>(Assert.Single(Parse(script).Statements));
        Assert.Empty(stmt.Parameters);
        Assert.Equal(2, stmt.NamedParameters.Count);
        Assert.Equal("minId", stmt.NamedParameters[0].Name);
        Assert.Equal("limit", stmt.NamedParameters[1].Name);

        string serialized = stmt.ToSql();
        Assert.Equal("EXEC (@sql) AT db INTO #out WITH (minId = @x, limit = 10);", serialized);

        var reparsed = Assert.IsType<ExecStatement>(Assert.Single(Parse(serialized).Statements));
        Assert.Equal(2, reparsed.NamedParameters.Count);
        Assert.Equal("minId", reparsed.NamedParameters[0].Name);
        Assert.Equal("limit", reparsed.NamedParameters[1].Name);
    }

    [Fact]
    public void Parser_WithSingleVariable_StaysPositional()
    {
        var stmt = Assert.IsType<ExecutePushdownStatement>(Assert.Single(Parse(
            "EXECUTE db WITH (@x) BEGIN SELECT ?; END").Statements));
        Assert.Single(stmt.Parameters);
        Assert.Empty(stmt.NamedParameters);
    }

    [Theory]
    [InlineData("EXECUTE db WITH (@x = 1) BEGIN SELECT ?x; END", "cannot start with '@'")]
    [InlineData("EXEC (@sql) AT db WITH (@x = 1);", "cannot start with '@'")]
    [InlineData("EXECUTE db WITH (x = 1, X = 2) BEGIN SELECT ?x; END", "Duplicate named parameter")]
    [InlineData("EXEC (@sql) AT db WITH (x = 1, x = 2);", "Duplicate named parameter")]
    [InlineData("EXECUTE db WITH (x = 1, 2) BEGIN SELECT ?x; END", "cannot mix positional and named")]
    [InlineData("EXECUTE db WITH (1, x = 2) BEGIN SELECT ?x; END", "cannot mix positional and named")]
    [InlineData("EXEC (@sql) AT db WITH (1, x = 2);", "cannot mix positional and named")]
    [InlineData("EXECUTE db.dbo.sp_test WITH (x = 1);", "WITH (...)")]
    public void Parser_RejectsInvalidNamedWithForms(string script, string expectedMessage)
    {
        var ex = Assert.Throws<SyntaxException>(() => new Parser(new Lexer(script).Tokenize(), script).ParseStatement());
        Assert.Contains(expectedMessage, ex.Message);
    }

    [Fact]
    public async Task Sqlite_BlockReusesNamedParameterAcrossTwoStatements()
    {
        var (ev, _) = CreateEvaluator();
        await RunAsync(ev, $"""
            CREATE CONNECTION db AS SQLITE('Data Source={_dbPath.Replace("\\", "\\\\")}');
            DECLARE @tag VARCHAR(20) = 'alpha';
            DECLARE @amount INT = 42;
            EXECUTE db INTO #out WITH (tag = @tag, amount = @amount)
            BEGIN
                CREATE TABLE items (tag TEXT, amount INT);
                INSERT INTO items VALUES (?tag, ?amount);
                INSERT INTO items VALUES ('other', 99);
                SELECT tag, amount FROM items WHERE tag = ?TAG AND amount = ?amount;
            END
            SELECT * FROM #out;
            """);

        var row = Assert.Single(ev.LastResult!.Rows);
        Assert.Equal("alpha", row["tag"]);
        Assert.Equal(42m, Convert.ToDecimal(row["amount"]));
    }

    [Fact]
    public async Task Sqlite_ExecAt_NamedParametersWorkAtRuntime()
    {
        var (ev, _) = CreateEvaluator();
        await RunAsync(ev, $"""
            CREATE CONNECTION db AS SQLITE('Data Source={_dbPath.Replace("\\", "\\\\")}');
            DECLARE @sql VARCHAR(200) = 'SELECT ?a - ?b AS diff, ?A * ?a AS sq';
            EXEC (@sql) AT db INTO #out WITH (a = 10, b = 3);
            SELECT * FROM #out;
            """);

        var row = Assert.Single(ev.LastResult!.Rows);
        Assert.Equal(7m, Convert.ToDecimal(row["diff"]));
        Assert.Equal(100m, Convert.ToDecimal(row["sq"]));
    }

    [Fact]
    public async Task Sqlite_InvalidNamedParameterFailsBeforeAnySqlRuns()
    {
        var (ev, _) = CreateEvaluator();
        await RunAsync(ev, $"""
            CREATE CONNECTION db AS SQLITE('Data Source={_dbPath.Replace("\\", "\\\\")}');
            EXECUTE db BEGIN CREATE TABLE probe (v INT); END
            """);

        await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(ev, """
            EXECUTE db WITH (a = 1, unused = 2)
            BEGIN
                INSERT INTO probe VALUES (?a);
            END
            """));

        await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(ev, """
            DECLARE @sql VARCHAR(200) = 'INSERT INTO probe VALUES (?missing)';
            EXEC (@sql) AT db WITH (a = 1);
            """));

        await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(ev, """
            EXECUTE db WITH (a = 1)
            BEGIN
                INSERT INTO probe VALUES (?);
            END
            """));

        await RunAsync(ev, "EXECUTE db INTO #cnt BEGIN SELECT COUNT(*) AS c FROM probe; END SELECT * FROM #cnt;");
        var row = Assert.Single(ev.LastResult!.Rows);
        Assert.Equal(0m, Convert.ToDecimal(row["c"]));
    }

    [Fact]
    public async Task WhatIfAndLogs_ShowParameterNamesNeverValues()
    {
        var (ev, logs) = CreateEvaluator();
        await RunAsync(ev, $"""
            CREATE CONNECTION db AS SQLITE('Data Source={_dbPath.Replace("\\", "\\\\")}');
            SET WHAT_IF ON;
            DECLARE @secret VARCHAR(50) = 'SUPER_SECRET_VALUE_999';
            EXECUTE db WITH (token = @secret, region = 'US_EAST_SECRET')
            BEGIN
                SELECT ?token, ?region;
            END
            DECLARE @sql VARCHAR(100) = 'SELECT ?token';
            EXEC (@sql) AT db WITH (token = @secret);
            """);

        string allLogs = string.Join("\n", logs);
        Assert.Contains("token", allLogs);
        Assert.Contains("region", allLogs);
        Assert.DoesNotContain("SUPER_SECRET_VALUE_999", allLogs);
        Assert.DoesNotContain("US_EAST_SECRET", allLogs);
    }

    [Fact]
    public async Task LocalExec_RejectsNamedWithParameters()
    {
        var (ev, _) = CreateEvaluator();
        var ex = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(ev, """
            DECLARE @sql VARCHAR(100) = 'SELECT 1';
            EXEC (@sql) WITH (a = 1);
            """));
        Assert.Contains("AT <connection>", ex.Message);
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task LocalExec_RejectsPositionalWithParameters()
    {
        var (ev, _) = CreateEvaluator();
        var ex = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(ev, """
            DECLARE @sql VARCHAR(100) = 'SELECT ? AS a';
            EXEC (@sql) WITH (1);
            """));
        Assert.Contains("AT <connection>", ex.Message);
    }

    [Fact]
    public async Task LocalExec_ReadsTheVariablesOfTheScript()
    {
        var (ev, _) = CreateEvaluator();
        await RunAsync(ev, """
            DECLARE @id INT = 7;
            DECLARE @sql VARCHAR(100) = 'SELECT @id AS a';
            EXEC (@sql) INTO #r;
            IF (SELECT a FROM #r) <> 7 THROW 50001, 'the variable was not read', 1;
            """);
    }
}
