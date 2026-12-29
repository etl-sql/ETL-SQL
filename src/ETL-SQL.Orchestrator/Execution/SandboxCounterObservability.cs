using System.Diagnostics.Metrics;
using ETL_SQL.Orchestrator.Scheduling;

namespace ETL_SQL.Orchestrator.Execution;

/// <summary>
/// SA31: how well the host is measuring sandbox CPU and memory. A rising <c>failed</c> share or any
/// <c>unread_charged</c> attempts mean the host is not reading cgroup v2 counters (wrong cgroup
/// version, a runtime without them, or a workload blocking the reads) and tenants are being charged
/// at their profile limits.
/// </summary>
internal static class SandboxCounterObservability
{
    private static readonly Counter<long> Samples =
        SchedulerObservability.Meter.CreateCounter<long>("etlsql.orchestrator.sandbox.counter_samples");
    private static readonly Counter<long> UnreadCharged =
        SchedulerObservability.Meter.CreateCounter<long>("etlsql.orchestrator.sandbox.unread_charged");
    private static readonly Counter<long> UnreadMilliseconds =
        SchedulerObservability.Meter.CreateCounter<long>("etlsql.orchestrator.sandbox.unread_ms");

    public static void RecordSample(bool measured) =>
        Samples.Add(1, new KeyValuePair<string, object?>("outcome", measured ? "measured" : "failed"));

    public static void RecordUnread(TimeSpan unread)
    {
        if (unread <= TimeSpan.Zero) return;
        UnreadCharged.Add(1);
        UnreadMilliseconds.Add((long)Math.Ceiling(unread.TotalMilliseconds));
    }
}
