using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Hardening;

/// <summary>#424: ROLLBACK restores the part of a table that is on disk, and the chunks do not stay behind.</summary>
public class SpilledTableRollbackTests
{
    private readonly Evaluator _evaluator = ETL_SQL.App.DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
    private readonly TransactionManager _transactions = new();
    private readonly Dictionary<string, object?> _variables = [];
    private readonly Dictionary<string, IDataSource> _connections = [];

    [Fact]
    public async Task Rollback_AfterTruncate_RestoresTheRowsAndTheUniqueKeysOnDisk()
    {
        var table = await SpilledTableAsync();
        await _transactions.BeginTransaction(_variables, _connections);
        await table.TruncateAsync();
        await table.WriteBatches(Rows(100, 30), append: true);

        await _transactions.RollbackAll(_variables, _connections);

        Assert.Equal(Enumerable.Range(0, 30), await IdsAsync(table));
        Assert.Equal(30, table.EstimatedRowCount);
        await Assert.ThrowsAnyAsync<Exception>(() => table.WriteBatches(Rows(3, 1), append: true));
    }

    [Fact]
    public async Task Rollback_AfterInsertThatSpilled_RemovesTheNewRowsAndTheirChunks()
    {
        var table = await SpilledTableAsync();
        await _transactions.BeginTransaction(_variables, _connections);
        var before = table.GetSpillChunks().ToList();
        await table.WriteBatches(Rows(100, 30), append: true);
        var added = table.GetSpillChunks().Except(before).ToList();
        Assert.NotEmpty(added);

        await _transactions.RollbackAll(_variables, _connections);

        Assert.Equal(Enumerable.Range(0, 30), await IdsAsync(table));
        foreach (var chunk in added) Assert.False(Exists(chunk));
    }

    [Fact]
    public async Task Commit_AfterTruncate_DeletesTheChunksThatWereKept()
    {
        var table = await SpilledTableAsync();
        await _transactions.BeginTransaction(_variables, _connections);
        var chunks = table.GetSpillChunks().ToList();
        await table.TruncateAsync();
        foreach (var chunk in chunks) Assert.True(Exists(chunk));

        await _transactions.CommitTransaction();

        Assert.Empty(await IdsAsync(table));
        foreach (var chunk in chunks) Assert.False(Exists(chunk));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rollback_AfterDrop_RestoresTheRowsOnlyInATableWithThatName(bool createdAgain)
    {
        var table = await SpilledTableAsync();
        var chunks = table.GetSpillChunks().ToList();
        await _transactions.BeginTransaction(_variables, _connections);
        await table.DisposeAsync();
        _connections.Clear();
        var second = NewTable();
        if (createdAgain) _connections["t"] = second;

        await _transactions.RollbackAll(_variables, _connections);

        Assert.Equal(createdAgain ? 30 : 0, (await IdsAsync(second)).Count);
        foreach (var chunk in chunks) Assert.Equal(createdAgain, Exists(chunk));
    }

    private InMemoryDataSource NewTable()
    {
        var table = new InMemoryDataSource { ExecutionContext = _evaluator };
        table.CreateIndex("id", isUnique: true);
        return table;
    }

    private async Task<InMemoryDataSource> SpilledTableAsync()
    {
        _evaluator.IsPersistentSession = false;
        _evaluator.TempTableSpillThresholdRows = 10;
        var table = NewTable();
        await table.WriteBatches(Rows(0, 30));
        Assert.True(table.SpillChunkCount > 0);
        _connections["t"] = table;
        return table;
    }

    private static async IAsyncEnumerable<DataTable> Rows(int first, int count)
    {
        for (var start = first; start < first + count; start += 5)
        {
            var batch = new DataTable();
            batch.SetColumns(["id"]);
            for (var id = start; id < Math.Min(start + 5, first + count); id++)
            {
                var row = batch.NewRow();
                row["id"] = id;
                await batch.AddRowAsync(row);
            }
            yield return batch;
        }
    }

    private static async Task<List<int>> IdsAsync(InMemoryDataSource table)
    {
        var ids = new List<int>();
        await foreach (var batch in table.ReadBatches()) ids.AddRange(batch.Rows.Select(row => Convert.ToInt32(row["id"])));
        ids.Sort();
        return ids;
    }

    private bool Exists(string chunk) => File.Exists(Path.Combine(_evaluator.SpillStore.RootPath, chunk));
}
