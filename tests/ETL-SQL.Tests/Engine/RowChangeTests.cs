using System.Runtime.CompilerServices;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Tests.Engine;

/// <summary>GitHub #342: the engine hands a connector only the rows that change, and only what the statement sets in them.</summary>
public sealed class RowChangeTests
{
    private const string Spill = "SET TEMP_TABLE_SPILL_THRESHOLD = 1; SET EXTERNAL_SORT_CHUNK_SIZE = 1; SET JOIN_SPILL_THRESHOLD = 1; ";
    private const string Source = "CREATE TABLE #s (id INT, name VARCHAR(20)); INSERT INTO #s VALUES (2, 'x'), (9, 'y');\n";

    [Theory]
    [InlineData("UPDATE db.t SET NAME = 'new' WHERE id > 1;", "Update 2 name=new; Update 3 name=new")]
    [InlineData("UPDATE db.t SET name = 'new', size = id WHERE id = 3;", "Update 3 name=new,size=3")]
    [InlineData("UPDATE db.t SET name = 'new' WHERE id = 7;", "")]
    [InlineData("UPDATE db.t SET size = (SELECT COUNT(*) FROM db.t);", "Update 1 size=3; Update 2 size=3; Update 3 size=3")]
    [InlineData("DELETE FROM db.t WHERE id <> 2;", "Delete 1 ; Delete 3 ")]
    [InlineData("""
        MERGE INTO db.t AS t USING #s AS s ON t.id = s.id WHEN MATCHED THEN UPDATE SET Size = 5
        WHEN NOT MATCHED THEN INSERT (id, name) VALUES (s.id, s.name) WHEN NOT MATCHED BY SOURCE AND t.id = 1 THEN DELETE
        WHEN NOT MATCHED BY SOURCE THEN UPDATE SET name = NULL;
        """, "Delete 1 ; Update 2 size=5; Update 3 name=; Insert - id=9,name=y")]
    public async Task OnlyWhatTheStatementNames_IsHandedOver(string statement, string expected)
    {
        foreach (var settings in new[] { "", Spill })
        {
            var table = new Table();
            var (error, _) = await Run(table, settings + Source + statement);
            Assert.Null(error);
            Assert.Equal(expected, string.Join("; ", table.Applied));
            Assert.Equal(0, table.Rewrites);
        }
    }

    [Fact]
    public async Task Output_HasTheRowsBeforeAndAfter()
    {
        var (error, ev) = await Run(new Table(), Source + """
            UPDATE db.t SET name = 'new' OUTPUT INSERTED.id AS id, DELETED.name AS old, INSERTED.name AS new INTO #u WHERE id = 2;
            DELETE FROM db.t OUTPUT DELETED.id AS id, DELETED.name AS old INTO #d WHERE id = 3;
            SELECT id, old, new FROM #u UNION ALL SELECT id, old, NULL AS new FROM #d ORDER BY id;
            """);
        Assert.Null(error);
        Assert.Equal(["2 b new", "3 c "], ev.LastResult!.Rows.Select(row => $"{row["id"]} {row["old"]} {row["new"]}"));
    }

    [Fact]
    public async Task ADryRun_ChangesNothing()
    {
        var table = new Table();
        var (error, _) = await Run(table, "SET WHAT_IF ON;\n" + Source + "UPDATE db.t SET name = 'new'; DELETE FROM db.t; MERGE INTO db.t AS t USING #s AS s ON t.id = s.id WHEN MATCHED THEN DELETE;");
        Assert.Null(error);
        Assert.Empty(table.Applied);
    }

    /// <summary>A system without fixed columns would add the misspelt one.</summary>
    [Theory]
    [InlineData("UPDATE db.t SET naem = 'new';")]
    [InlineData("MERGE INTO db.t AS t USING #s AS s ON t.id = s.id WHEN MATCHED THEN UPDATE SET t.naem = 'new';")]
    [InlineData("MERGE INTO db.t AS t USING #s AS s ON t.id = s.id WHEN NOT MATCHED BY SOURCE THEN UPDATE SET naem = 'new';")]
    public async Task AMisspeltColumn_IsRefused(string statement)
    {
        var table = new Table();
        var (error, _) = await Run(table, Source + statement);
        Assert.Contains("Unknown column 'naem'", error?.Message);
        Assert.Empty(table.Applied);
    }

    [Fact]
    public async Task AChangeThatIsNotConfirmed_FailsTheStatement()
    {
        var (error, _) = await Run(new Table { Loses = 1 }, "UPDATE db.t SET name = 'new';");
        Assert.Contains("ROWS_NOT_CONFIRMED", error?.Message);
    }

    [Fact]
    public void AFingerprint_DependsOnNamesValuesAndTypes_NotOnTheirOrder()
    {
        static string Of(params (string Name, object? Value)[] values) => RowFingerprint.Of(values.Select(value => KeyValuePair.Create(value.Name, value.Value)));
        var all = new[]
        {
            Of(("a", 1), ("b", "x")), Of(("a", 1L), ("b", "x")), Of(("a", 1), ("b", null)), Of(("a", 1)), Of(("a", "1"), ("b", "x")),
            Of(("a", new List<object> { 1, 2 })), Of(("a", new List<object> { 2, 1 })), Of(("a", new byte[] { 1, 2 }))
        };
        Assert.Equal(all.Length, all.Distinct().Count());
        Assert.Equal(all[0], Of(("b", "x"), ("a", 1)));
    }

    private static async Task<(Exception? Error, Evaluator Evaluator)> Run(Table table, string sql)
    {
        var services = DependencyInjectionSetup.BuildServiceProvider();
        services.GetRequiredService<ILogger>().SuppressConsole = true;
        var ev = services.GetRequiredService<Evaluator>();
        ev.BatchSize = 2;
        ev.Connections["db"] = table;
        return (await Record.ExceptionAsync(() => ev.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse())), ev);
    }

    /// <summary>The rows (1, a, 10), (2, b, 10) and (3, c, 10). It writes down the changes and makes none.</summary>
    private sealed class Table : IRowChanges
    {
        public List<string> Applied { get; } = [];
        public int Rewrites { get; private set; }
        public long Loses { get; init; }
        public string Path => "";
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "TABLE";
        public WriteContract Writes => new(ReplaceMethod.Transaction, ChangeMethod.ByRow);
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(["id", "name", "size"]);

        public async Task<IReadOnlyList<string>> GetColumnsForChangeAsync(CancellationToken cancellationToken) => [.. await GetColumnsAsync()];

        public async IAsyncEnumerable<KeyedBatch> ReadForChangeAsync(IReadOnlyList<string> columns, int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            foreach (var ids in new[] { 1, 2, 3 }.Chunk(batchSize))
            {
                var batch = new DataTable();
                batch.SetColumns(["id", "name", "size"]);
                foreach (var id in ids) batch.Rows.Add(new Row(batch.Schema, [id, $"{(char)('a' + id - 1)}", 10]));
                yield return new KeyedBatch(batch, ids.Select(id => new RowKey($"key{id}", $"version{id}")).ToList());
            }
        }

        public async Task<WriteResult> ApplyAsync(IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken)
        {
            var count = 0;
            await foreach (var change in changes.WithCancellation(cancellationToken))
            {
                count++;
                var id = change.Key == null ? "-" : ((string)change.Key.Id)[3..];
                if (change.Key != null) Assert.Equal("version" + id, change.Key.Version);
                Applied.Add($"{change.Kind} {id} {string.Join(",", change.Values.Select(value => $"{value.Key}={value.Value}"))}");
            }
            return new WriteResult(count - Loses);
        }

        public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000)
        {
            await foreach (var batch in ReadForChangeAsync([], batchSize, CancellationToken.None)) yield return batch.Rows;
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false)
        {
            Rewrites++;
            return Task.CompletedTask;
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => this;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
