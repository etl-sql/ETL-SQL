using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Scheduling;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

// Dormant until cutover. Keep a refusal visible to every claimant sharing the current node sample.
internal sealed class ColdNodeCapacityMonitor(INodeCapacityMonitor node, WorkerGateCapacity gate) : INodeCapacityMonitor
{
    private readonly object _sync = new();
    private long _observed;
    private DateTime? _refusedSample;

    public NodeCapacitySnapshot Capture()
    {
        lock (_sync)
        {
            var sample = node.Capture();
            var capacity = gate.Snapshot();
            if (capacity.Saturations != _observed)
            {
                _observed = capacity.Saturations;
                _refusedSample = sample.CapturedAtUtc;
            }
            return capacity.Outstanding >= capacity.Capacity || _refusedSample == sample.CapturedAtUtc
                ? sample with { IsOverloaded = true }
                : sample;
        }
    }
}
