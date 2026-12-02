using ETL_SQL.Core.Common;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// How EXECUTE name ... decides between a session procedure and a database's stored procedure,
/// and how the procedure form's INTO parses.
/// </summary>
public sealed class RemoteProcedureDispatchTests
{
    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    [Theory]
    [InlineData("EXECUTE db.dbo.p @a = 1, @b = @v OUTPUT INTO #t;", 2)]
    [InlineData("EXEC db.dbo.p INTO #t;", 0)]
    [InlineData("EXECUTE db.p 1, 'x' INTO #t", 2)]
    public void Into_ParsesAfterTheArgumentsOrTheName(string sql, int arguments)
    {
        var statement = Assert.IsType<ExecuteStatement>(Parse(sql).Statements[0]);
        Assert.Equal(arguments, statement.Parameters.Count);
        Assert.Equal("#t", statement.IntoTable?.TableName);
    }

    [Theory]
    [InlineData("EXECUTE db.p INTO #a INTO #b;", "two INTO clauses")]
    [InlineData("EXECUTE db.p WITH (2);", "pass procedure arguments after the procedure name")]
    [InlineData("EXECUTE db.p INTO #a @x = 1 INTO #b;", "")]
    [InlineData("EXECUTE db.p @x = 1 WITH (2);", "")]
    public void InvalidProcedureForms_AreReported(string sql, string message)
    {
        Assert.Contains(Parse(sql).Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains(message));
    }

    [Theory]
    [InlineData("EXECUTE db.dbo.p @a = 1, @b = @v OUTPUT INTO #t;")]
    [InlineData("EXECUTE db.dbo.p INTO #t;")]
    [InlineData("EXECUTE db.p 1, 'x';")]
    public void ProcedureCall_RoundTripsThroughToSql(string sql)
    {
        // Canonical formatting used to drop INTO #t from a procedure call.
        var statement = Assert.IsType<ExecuteStatement>(Parse(sql).Statements[0]);
        var again = Assert.IsType<ExecuteStatement>(Parse(statement.ToSql()).Statements[0]);
        Assert.Equal(statement.IntoTable?.TableName, again.IntoTable?.TableName);
        Assert.Equal(statement.Parameters.Count, again.Parameters.Count);
        Assert.Equal(statement.ToSql(), again.ToSql());
        if (sql.Contains("INTO")) Assert.Contains("INTO #t", statement.ToSql());
    }

    private static async Task WithSqlite(Func<Evaluator, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql-proc-dispatch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var providerLifetime = provider as IAsyncDisposable;
            provider.GetRequiredService<ILogger>().SuppressConsole = true;
            var evaluator = provider.GetRequiredService<Evaluator>();
            var path = Path.Combine(directory, "d.db").Replace('\\', '/');
            await evaluator.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE='{path}');"));
            await test(evaluator);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AConnectionWithoutProcedures_SaysSo() => await WithSqlite(async ev =>
    {
        var ex = await Assert.ThrowsAsync<ExecutionException>(() => ev.Evaluate(Parse("EXECUTE db.main.p @a = 1;")));
        Assert.Contains("Connection db cannot call stored procedures", ex.Message);
    });

    [Fact]
    public async Task IntoOnASessionProcedure_IsAnError() => await WithSqlite(async ev =>
    {
        var ex = await Assert.ThrowsAsync<ExecutionException>(() => ev.Evaluate(Parse("""
            CREATE PROCEDURE local_p
            AS
            BEGIN
                PRINT 'x';
            END;
            EXECUTE local_p INTO #t;
            """)));
        Assert.Contains("INTO takes the rowset of a database procedure", ex.Message);
    });

    [Fact]
    public async Task AConnectionNameAlone_PointsToTheFormsThatWork() => await WithSqlite(async ev =>
    {
        // The EXECUTE page used to show EXECUTE MyDB 'TRUNCATE ...', which failed as "Procedure not found: MyDB".
        var ex = await Assert.ThrowsAsync<ExecutionException>(() => ev.Evaluate(Parse("EXECUTE db 'DELETE FROM t';")));
        Assert.Contains("db is a connection, not a procedure", ex.Message);
        Assert.Contains("EXEC ('...') AT db", ex.Message);
    });

    [Fact]
    public async Task AnUnknownNameWithoutAConnection_IsStillProcedureNotFound() => await WithSqlite(async ev =>
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => ev.Evaluate(Parse("EXECUTE nodb.p;")));
        Assert.Contains("Procedure not found: nodb.p", ex.ToString());
    });
}
