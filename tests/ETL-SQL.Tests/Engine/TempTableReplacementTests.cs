using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// #259: Temp-table replacement builds into an unregistered empty copy and swaps only on success,
/// preserving previous rows on failure, cancellation, and ROLLBACK across both row-store and columnar modes.
/// </summary>
public sealed class TempTableReplacementTests
{
    private static async Task<List<(int Id, string Name)>> ReadAllAsync(IDataSource ds, int batchSize = 100)
    {
        var rows = new List<(int, string)>();
        await foreach (var batch in ds.ReadBatches(batchSize))
        {
            foreach (var row in batch.Rows)
                rows.Add((Convert.ToInt32(row["id"]), row["name"]?.ToString() ?? ""));
        }
        return rows;
    }

    private static DataTable MakeBatch(params (int Id, string Name)[] items)
    {
        var dt = new DataTable();
        dt.SetColumns(["id", "name"]);
        foreach (var (id, name) in items)
        {
            var r = dt.NewRow();
            r["id"] = id;
            r["name"] = name;
            dt.Rows.Add(r);
        }
        return dt;
    }

    private static async IAsyncEnumerable<DataTable> SingleBatch(DataTable dt)
    {
        yield return dt;
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<DataTable> FailingStream(
        bool failBeforeFirstRow,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        if (failBeforeFirstRow)
            throw new InvalidOperationException("boom before first row");
        yield return MakeBatch((99, "partial"));
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        throw new InvalidOperationException("boom mid-stream");
    }

    private static Evaluator CreateEvaluator(bool persistent) =>
        DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

    private static Task ExecuteAsync(Evaluator ctx, string sql) =>
        ctx.Evaluate(new Lexer(sql).TokenizeToScript());

    private static async Task<IDataSource> SeedTempAsync(Evaluator ctx, string name, bool columnar)
    {
        var schema = new[]
        {
            new ColumnDefinition("id", "INT", false),
            new ColumnDefinition("name", "VARCHAR", false),
        };
        IDataSource ds = columnar
            ? new AppendOnlyColumnDataSource(schema)
            : new InMemoryDataSource { ExecutionContext = ctx, MaxInMemoryBatches = ctx.MaxInMemoryBatches };
        if (ds is InMemoryDataSource row)
            row.SetSchema(schema);
        await ds.WriteBatches(SingleBatch(MakeBatch((1, "old-1"), (2, "old-2"))), append: false);
        ctx.Connections[name] = ds;
        return ds;
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ReplaceAsync_FailurePreservesExistingTempTable(bool columnar, bool failBeforeFirstRow)
    {
        var ctx = CreateEvaluator(persistent: !columnar);
        var original = await SeedTempAsync(ctx, "#t", columnar);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DestinationReplacement.ReplaceAsync(
                ctx, "#t", original, createdHere: false,
                FailingStream(failBeforeFirstRow), CancellationToken.None));

        Assert.Same(original, ctx.Connections["#t"]);
        Assert.Equal([(1, "old-1"), (2, "old-2")], await ReadAllAsync(ctx.Connections["#t"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplaceAsync_CancellationPreservesExistingTempTable(bool columnar)
    {
        var ctx = CreateEvaluator(persistent: !columnar);
        var original = await SeedTempAsync(ctx, "#t", columnar);
        using var cts = new CancellationTokenSource();

        async IAsyncEnumerable<DataTable> CancelMidStream([EnumeratorCancellation] CancellationToken ct)
        {
            yield return MakeBatch((99, "partial"));
            await cts.CancelAsync();
            ct.ThrowIfCancellationRequested();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DestinationReplacement.ReplaceAsync(
                ctx, "#t", original, createdHere: false,
                CancelMidStream(cts.Token), cts.Token));

        Assert.Same(original, ctx.Connections["#t"]);
        Assert.Equal([(1, "old-1"), (2, "old-2")], await ReadAllAsync(ctx.Connections["#t"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplaceAsync_CreatedTempTableRemovedOnFailure(bool columnar)
    {
        var ctx = CreateEvaluator(persistent: !columnar);
        var created = await SeedTempAsync(ctx, "#new_t", columnar);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DestinationReplacement.ReplaceAsync(
                ctx, "#new_t", created, createdHere: true,
                FailingStream(failBeforeFirstRow: false), CancellationToken.None));

        Assert.False(ctx.Connections.ContainsKey("#new_t"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplaceAsync_SuccessSwapsNewRows(bool columnar)
    {
        var ctx = CreateEvaluator(persistent: !columnar);
        var original = await SeedTempAsync(ctx, "#t", columnar);

        await DestinationReplacement.ReplaceAsync(
            ctx, "#t", original, createdHere: false,
            SingleBatch(MakeBatch((10, "new-1"))), CancellationToken.None);

        Assert.NotSame(original, ctx.Connections["#t"]);
        Assert.Equal([(10, "new-1")], await ReadAllAsync(ctx.Connections["#t"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DoubleReplaceInsideTransaction_RollbackRestoresOriginal(bool columnar)
    {
        var ctx = CreateEvaluator(persistent: !columnar);
        var original = await SeedTempAsync(ctx, "#t", columnar);
        await ctx.BeginTransaction();

        await DestinationReplacement.ReplaceAsync(
            ctx, "#t", original, createdHere: false,
            SingleBatch(MakeBatch((10, "mid"))), CancellationToken.None);
        await DestinationReplacement.ReplaceAsync(
            ctx, "#t", ctx.Connections["#t"], createdHere: false,
            SingleBatch(MakeBatch((20, "final"))), CancellationToken.None);
        Assert.Equal([(20, "final")], await ReadAllAsync(ctx.Connections["#t"]));

        await ctx.RollbackTransaction();
        Assert.Equal([(1, "old-1"), (2, "old-2")], await ReadAllAsync(ctx.Connections["#t"]));
        Assert.Same(original, ctx.Connections["#t"]);
    }

    [Fact]
    public async Task SelectIntoSelf_ReadsPreviousRowsAndReplacesCleanly()
    {
        var ctx = CreateEvaluator(persistent: true);
        await SeedTempAsync(ctx, "#t", columnar: false);

        await ExecuteAsync(ctx, "SELECT id + 100 AS id, name INTO #t FROM #t;");

        Assert.Equal([(101, "old-1"), (102, "old-2")], await ReadAllAsync(ctx.Connections["#t"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplaceAsync_MidWriteGeneratorFailure_PreservesExistingTempTable(bool columnar)
    {
        var ctx = CreateEvaluator(persistent: !columnar);
        var original = await SeedTempAsync(ctx, "#t", columnar);

        async IAsyncEnumerable<DataTable> MidWriteFailingGenerator([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return MakeBatch((10, "gen-1"), (11, "gen-2"));
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return MakeBatch((12, "gen-3"));
            throw new InvalidOperationException("generator failed mid-write");
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DestinationReplacement.ReplaceAsync(
                ctx, "#t", original, createdHere: false,
                MidWriteFailingGenerator(), CancellationToken.None));

        Assert.Equal([(1, "old-1"), (2, "old-2")], await ReadAllAsync(ctx.Connections["#t"]));
        Assert.Same(original, ctx.Connections["#t"]);
    }

    [Fact]
    public async Task ReplaceAsync_ColumnarMultiSegmentFailure_PreservesOriginalAndDisposesCopy()
    {
        var ctx = CreateEvaluator(persistent: false);
        var schema = new[]
        {
            new ColumnDefinition("id", "INT", false),
            new ColumnDefinition("name", "VARCHAR", false),
        };
        var original = new AppendOnlyColumnDataSource(schema, segmentRowCapacity: 2, segmentByteCapacity: 1);
        await original.WriteBatches(SingleBatch(MakeBatch((1, "old-1"), (2, "old-2"), (3, "old-3"))), append: false);
        Assert.True(original.SegmentCount >= 1);
        ctx.Connections["#t"] = original;

        async IAsyncEnumerable<DataTable> MultiSegmentFailingStream()
        {
            for (var i = 0; i < 4; i++)
            {
                yield return MakeBatch((100 + i * 2, $"new-{i}-a"), (101 + i * 2, $"new-{i}-b"));
                await Task.Yield();
            }
            throw new InvalidOperationException("failed after multiple columnar segments");
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DestinationReplacement.ReplaceAsync(
                ctx, "#t", original, createdHere: false,
                MultiSegmentFailingStream(), CancellationToken.None));

        Assert.Equal([(1, "old-1"), (2, "old-2"), (3, "old-3")], await ReadAllAsync(ctx.Connections["#t"]));
        Assert.Same(original, ctx.Connections["#t"]);
    }
}
