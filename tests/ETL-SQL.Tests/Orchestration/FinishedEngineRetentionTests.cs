using System.Runtime.CompilerServices;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Execution;
using ETL_SQL.Data;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>
/// The Portal and the Orchestrator run many scripts in one process. A finished run must leave nothing
/// reachable: the list of things that can spill once kept every engine, with its results, until restart.
/// </summary>
public class FinishedEngineRetentionTests
{
    private const string Script = """
        CREATE TABLE #t (a INT);
        INSERT INTO #t VALUES (1), (2);
        WITH c AS (SELECT a FROM #t) SELECT a INTO #u FROM c;
        SELECT a FROM #u;
        """;

    [Fact]
    public async Task FinishedRuns_AreNotKeptInMemory()
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var engines = new List<WeakReference>();
        for (var i = 0; i < 6; i++) engines.Add(await RunAndDisposeAsync(services));

        Collect();

        // The shared lineage tracker may still point at the most recent run.
        Assert.Equal(0, engines.SkipLast(1).Count(engine => engine.IsAlive));
    }

    [Fact]
    public async Task ADisposedRun_LeavesTheSpillListAtOnce()
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var pressure = new CountingSpillable();
        services.GetRequiredService<IBufferManager>().RegisterSpillable(pressure);

        var session = NewSession(services);
        var result = await session.ExecuteAsync("CREATE TABLE #t (a INT); INSERT INTO #t VALUES (1), (2);");
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var buffers = services.GetRequiredService<BufferManager>();
        Assert.True(buffers.SpillableCount > 1);

        await session.DisposeAsync();

        Assert.Equal(1, buffers.SpillableCount);
        GC.KeepAlive(pressure);
    }

    [Fact]
    public async Task TheSpillList_DoesNotKeepAnAbandonedTable_ButStillSpillsALiveOne()
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var buffers = services.GetRequiredService<BufferManager>();
        var live = new CountingSpillable();
        buffers.RegisterSpillable(live);
        var abandoned = RegisterAbandoned(buffers);

        Collect();

        Assert.False(abandoned.IsAlive);
        await buffers.TriggerSpillsUnderPressureAsync(1);
        Assert.Equal(1, live.Spills);
    }

    private static ExecutionSession NewSession(IServiceProvider services) => new(
        services,
        new CliContext { Command = "run", IsSilentMode = true, SessionId = Guid.NewGuid().ToString("N") },
        services.GetRequiredService<ETL_SQL.Common.ILogger>());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RunAndDisposeAsync(IServiceProvider services)
    {
        await using var session = NewSession(services);
        var result = await session.ExecuteAsync(Script);
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        return new WeakReference(session.LastEvaluator);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RegisterAbandoned(IBufferManager buffers)
    {
        var table = new CountingSpillable();
        buffers.RegisterSpillable(table);
        return new WeakReference(table);
    }

    private static void Collect()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    private sealed class CountingSpillable : ISpillable
    {
        public int Spills { get; private set; }
        public long MemoryUsageBytes => 1024;
        public string SpillToken => "test";

        public Task<bool> SpillAsync()
        {
            Spills++;
            return Task.FromResult(true);
        }
    }
}
