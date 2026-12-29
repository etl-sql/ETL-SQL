using System;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

public sealed class ColdNodeCapacityMonitorTests
{
    private sealed class Samples : INodeCapacityMonitor
    {
        public NodeCapacitySnapshot Current { get; set; } = new(1, 2, 3, 4, 5, 6, false, DateTime.UnixEpoch);
        public NodeCapacitySnapshot Capture() => Current;
    }

    [Fact]
    public async Task ColdNodeCapacityTracksFullGateAndPreservesIndependentPressure()
    {
        var node = new Samples();
        var gate = new WorkerGateCapacity(1);
        var monitor = new ColdNodeCapacityMonitor(node, gate);
        Assert.Same(node.Current, monitor.Capture());
        var lease = await gate.TryAcquireAsync(TimeSpan.Zero, default);
        Assert.NotNull(lease);
        Assert.True(monitor.Capture().IsOverloaded);
        Assert.Null(await gate.TryAcquireAsync(TimeSpan.Zero, default));
        Assert.True(lease.Release());
        Assert.True(monitor.Capture().IsOverloaded);
        Assert.True(monitor.Capture().IsOverloaded);
        node.Current = node.Current with { CapturedAtUtc = DateTime.UnixEpoch.AddSeconds(1) };
        Assert.Same(node.Current, monitor.Capture());
        node.Current = node.Current with { IsOverloaded = true };
        Assert.True(monitor.Capture().IsOverloaded);
    }
}
