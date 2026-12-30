using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Tests.Engine;

/// <summary>GitHub #633: a connector is asked before a write, and says afterwards how many rows arrived.</summary>
[Trait("CompatBreak", "0.25")]
public sealed class WriteConfirmationTests
{
    private const string Source = "CREATE TABLE #s (id INT, name VARCHAR(20)); INSERT INTO #s VALUES (1, 'secret'), (2, 'secret');\n";

    public static TheoryData<string> Writes =>
    [
        "INSERT INTO db.t (id, name) SELECT id, name FROM #s;",
        "SELECT id, name INTO db.t FROM #s;",
        "UPDATE db.t SET name = 'new' WHERE id = 1;",
        "DELETE FROM db.t WHERE id = 1;",
        "MERGE INTO db.t AS t USING #s AS s ON t.id = s.id WHEN MATCHED THEN UPDATE SET name = 'new';",
        "DELETE FROM #s OUTPUT DELETED.id, DELETED.name INTO db.t;",
        "TRANSFORM db.t FROM #s USING DEDUPLICATE (KEY_COLS = 'id');",
    ];

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ALostRow_FailsTheStatement(string statement)
    {
        var (error, _, _) = await Run(new Destination { Loses = 1 }, statement);
        Assert.Contains("RECORDING [ROWS_NOT_CONFIRMED]", error?.Message);
        Assert.DoesNotContain("secret", error!.Message);
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task RowsThatAnOptionLeavesOut_AreNotLost(string statement) =>
        Assert.Null((await Run(new Destination { Loses = 1, Skips = true }, statement)).Error);

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ARefusal_StopsTheStatement_BeforeItReadsOrChangesAnything(string statement)
    {
        foreach (var whatIf in new[] { "", "SET WHAT_IF ON;\n" })
        {
            var destination = new Destination { Level = NoticeLevel.Refused };
            var (error, _, left) = await Run(destination, whatIf + statement);
            Assert.Contains("RECORDING [TEST_CODE]: the test says so. Nothing was changed. Do something else.", error?.Message);
            Assert.Equal(0, destination.Reads + destination.Changes);
            Assert.Equal(2, left);
        }
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ANotice_IsShownOnce_AlsoInADryRun(string statement)
    {
        foreach (var whatIf in new[] { "", "SET WHAT_IF ON;\n" })
        {
            var destination = new Destination { Level = NoticeLevel.Notice };
            var (error, messages, _) = await Run(destination, whatIf + statement);
            Assert.Null(error);
            Assert.Single(messages, message => message.Contains("RECORDING [TEST_CODE]: the test says so. Do something else."));
            if (whatIf != "") Assert.Equal(0, destination.Changes);
        }
    }

    [Fact]
    public async Task AStatementInALoop_ShowsItsNoticeOnce()
    {
        var (error, messages, _) = await Run(new Destination { Level = NoticeLevel.Notice },
            "DECLARE @i INT = 0; WHILE @i < 3 BEGIN INSERT INTO db.t (id, name) SELECT id, name FROM #s; SET @i = @i + 1; END");
        Assert.Null(error);
        Assert.Single(messages, message => message.Contains("TEST_CODE"));
    }

    [Fact]
    public async Task AWriteWithoutRows_Succeeds()
    {
        var (error, _, _) = await Run(new Destination(), "INSERT INTO db.t (id, name) SELECT id, name FROM #s WHERE id = 99;");
        Assert.Null(error);
    }

    /// <summary>#636: the author learns about a type that the system holds only in part, and one it can't hold stops the statement at once.</summary>
    [Theory]
    [InlineData("INSERT INTO db.t (id, name) SELECT id, name FROM #s;")]
    [InlineData("DECLARE @i INT = 0; WHILE @i < 3 BEGIN INSERT INTO db.t (id, name) SELECT id, name FROM #s; SET @i = @i + 1; END")]
    [InlineData("SELECT id, name INTO db.t FROM #s;")]
    public async Task ADeclaredType_IsComparedWithWhatTheConnectorHolds(string statement)
    {
        var destination = new Destination { Text = new(TypeFit.Checked, "SHORT TEXT", "VARBINARY") };
        var (error, messages, _) = await Run(destination, statement);
        Assert.Null(error);
        Assert.Single(messages, message => message.Contains("RECORDING [VALUES_CHECKED]: the column 'name' has the type VARCHAR(20) and is stored as SHORT TEXT. A value that would change stops the statement. Use CAST(name AS VARBINARY) to choose another form."));

        destination = new Destination { Text = new(TypeFit.Refused, "") };
        (error, messages, _) = await Run(destination, statement);
        Assert.Contains("RECORDING [TYPE_NOT_STORABLE]: the column 'name' has the type VARCHAR(20), which can't be stored there without changing values. Nothing was changed.", error?.Message);
        Assert.Equal(0, destination.Taken);

        (error, messages, _) = await Run(new Destination { Text = new(TypeFit.Converted, "TEXT") }, statement);
        Assert.Null(error);
        Assert.DoesNotContain(messages, message => message.Contains("VALUES_CHECKED"));
    }

    private static async Task<(Exception? Error, List<string> Messages, int RowsInSource)> Run(Destination destination, string script)
    {
        await using var provider = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var evaluator = provider.GetRequiredService<Evaluator>();
        evaluator.RedirectOutput = true;
        evaluator.Connections["db"] = destination;
        await Evaluate(Source);
        var error = await Record.ExceptionAsync(() => Evaluate(script));
        var left = 0;
        await foreach (var batch in evaluator.Connections["#s"].ReadBatches()) left += batch.Rows.Count;
        return (error, evaluator.Messages.Select(m => m.Message).ToList(), left);

        Task Evaluate(string sql) => evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
    }

    /// <summary>A system outside the engine that can lose rows and object to a write.</summary>
    private sealed class Destination : IDataSource
    {
        public int Loses { get; init; }
        public bool Skips { get; init; }
        public NoticeLevel? Level { get; init; }
        public int Reads { get; private set; }
        public int Changes { get; private set; }

        public TypeAnswer? Text { get; init; }
        public int Taken { get; private set; }

        public WriteContract Writes => new(ReplaceMethod.Transaction, ChangeMethod.Rewrite)
        {
            Types = Text == null ? TypeAnswers.None : TypeAnswers.Of([.. TypeCatalog.All.Select(type => (type.Name, type.Name == "VARCHAR" ? Text : new TypeAnswer(TypeFit.Exact, type.Name)))])
        };

        public Task<IReadOnlyList<WriteNotice>> CheckAsync(WritePlan plan, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WriteNotice>>(Level is { } level
                ? [new(plan.Action, level, "TEST_CODE", "the test says so.", "Do something else.")] : []);

        public async Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        {
            Changes++;
            var sent = 0;
            await foreach (var batch in batches.WithCancellation(cancellationToken)) Taken = sent += batch.Rows.Count;
            return new WriteResult(sent - Loses, Skips ? Loses : 0);
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => WriteAsync(batches, append, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000)
        {
            Reads++;
            var rows = new DataTable();
            rows.SetColumns(["id", "name"]);
            rows.Rows.Add(new Row(rows.Schema, [1, "secret"]));
            rows.Rows.Add(new Row(rows.Schema, [2, "secret"]));
            return new[] { rows }.ToAsyncEnumerable();
        }

        public Task TruncateAsync() { Changes++; return Task.CompletedTask; }
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(["id", "name"]);
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public IDataSource WithTable(string tableName) => this;
        public string Path => "";
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "RECORDING";
    }
}
