using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Tests.Engine;

/// <summary>GitHub #634: a connector is told the declared type of each column that it has to write.</summary>
public sealed class DeclaredTypeDestinationTests
{
    [Theory]
    [InlineData("INSERT INTO db.t (id, amount, day) SELECT id, amount, day FROM #s;", "id INT|amount DECIMAL(10,2)|day DATE")]
    [InlineData("INSERT INTO db.t (day, id) SELECT day, id FROM #s;", "day DATE|id INT")]
    [InlineData("INSERT INTO db.t (id, amount, day) SELECT id, CAST(amount AS DECIMAL(12,4)), day FROM #s ORDER BY id;", "id INT|amount DECIMAL(12,4)|day DATE")]
    [InlineData("INSERT INTO db.t (id, amount, day) SELECT id, amount, day FROM #s UNION ALL SELECT id, amount, day FROM #s;", "id INT|amount DECIMAL(10,2)|day DATE")]
    [InlineData("SELECT id, amount * 2 AS amount, day INTO db.t FROM #s;", "id INT|amount -|day DATE")]
    [InlineData("INSERT INTO db.t (id, amount, day) SELECT id, amount, day FROM #s; UPDATE db.t SET amount = 1.2345 WHERE id = 1;", "id INT|amount -|day DATE")]
    [InlineData("INSERT INTO db.t (id, amount, day) SELECT id, amount, day FROM #s; DELETE FROM db.t WHERE id = 1;", "id INT|amount DECIMAL(10,2)|day DATE")]
    [InlineData("INSERT INTO db.t (id, amount, day) SELECT id, amount, day FROM #s; MERGE INTO db.t AS t USING #s AS s ON t.id = s.id WHEN MATCHED THEN UPDATE SET amount = 1.2345;", "id INT|amount -|day DATE")]
    public async Task TheConnectorReceivesTheTypes(string script, string expected)
    {
        await using var provider = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var evaluator = provider.GetRequiredService<Evaluator>();
        var destination = new RecordingDestination();
        evaluator.Connections["db"] = destination;

        script = "CREATE TABLE #s (id INT, amount DECIMAL(10,2), day DATE); INSERT INTO #s VALUES (1, 1.5, '2026-01-02'), (2, 2.5, '2026-01-03');\n" + script;
        await evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());

        var written = destination.Written[^1];
        Assert.Equal(expected, string.Join('|', written.ColumnNames.Select((name, i) => $"{name} {written.Schema.TypeAt(i)?.Text ?? "-"}")));
    }

    /// <summary>A destination outside the engine that keeps its rows and what it was told about them.</summary>
    private sealed class RecordingDestination : IDataSource
    {
        private List<DataTable> _rows = [];

        public List<DataTable> Written { get; } = [];

        public WriteContract Writes => new(ReplaceMethod.Transaction, ChangeMethod.Rewrite);

        public async Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false)
        {
            var received = await batches.Where(batch => batch.Rows.Count > 0).ToListAsync();
            Written.AddRange(received);
            _rows = append ? [.. _rows, .. received] : received;
        }

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) => _rows.ToAsyncEnumerable();
        public Task TruncateAsync() { _rows = []; return Task.CompletedTask; }
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(["id", "amount", "day"]);
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public IDataSource WithTable(string tableName) => this;
        public string Path => "";
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "RECORDING";
    }
}
