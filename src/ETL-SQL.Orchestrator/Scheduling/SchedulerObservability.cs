using System.Diagnostics;
using System.Diagnostics.Metrics;
using ETL_SQL.Core.Observability;

namespace ETL_SQL.Orchestrator.Scheduling;

internal static class SchedulerObservability
{
    public const string ActivitySourceName = "ETL-SQL.Orchestrator";
    public const string MeterName = "ETL-SQL.Orchestrator";

    public static readonly ActivitySource ActivitySource = new(ActivitySourceName);
    public static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> JobCompletedCounter =
        Meter.CreateCounter<long>("etlsql.orchestrator.scheduled_job.completed");
    private static readonly Histogram<double> JobDurationMs =
        Meter.CreateHistogram<double>("etlsql.orchestrator.scheduled_job.duration_ms");
    private static readonly Histogram<long> JobRowsProcessed =
        Meter.CreateHistogram<long>("etlsql.orchestrator.scheduled_job.rows_processed");
    private static readonly Histogram<long> JobPeakMemoryBytes =
        Meter.CreateHistogram<long>("etlsql.orchestrator.scheduled_job.peak_memory_bytes");
    private static readonly Histogram<double> JobCpuTimeSeconds =
        Meter.CreateHistogram<double>("etlsql.orchestrator.scheduled_job.cpu_time_seconds");
    private static readonly Histogram<long> JobQueueWaitMs =
        Meter.CreateHistogram<long>("etlsql.orchestrator.scheduled_job.queue_wait_ms");
    private static readonly Histogram<long> JobAttempts =
        Meter.CreateHistogram<long>("etlsql.orchestrator.scheduled_job.attempts");

    // SA30 §2.1: metering delivery is visible to operators but never affects health or admission.
    private static readonly Counter<long> MeteringAppendFailed =
        Meter.CreateCounter<long>("etlsql.orchestrator.metering.append_failed");
    private static readonly Counter<long> MeteringOutboxEnqueued =
        Meter.CreateCounter<long>("etlsql.orchestrator.metering.outbox_enqueued");
    private static readonly Counter<long> MeteringOutboxDelivered =
        Meter.CreateCounter<long>("etlsql.orchestrator.metering.outbox_delivered");
    private static readonly Counter<long> MeteringOutboxDropped =
        Meter.CreateCounter<long>("etlsql.orchestrator.metering.outbox_dropped");
    // The gauge reports the delivery the host wired last; a host runs one scheduler, so one outbox.
    private static TenantMeteringDelivery? s_outboxOwner;

    // The Meter keeps the gauge it creates and calls it on each collection, so nothing here needs a
    // reference to it; creating it once with the class is enough.
    static SchedulerObservability() =>
        Meter.CreateObservableGauge("etlsql.orchestrator.metering.outbox_pending",
            () => Volatile.Read(ref s_outboxOwner)?.LastKnownPending ?? 0);

    public static void ObserveOutboxPending(TenantMeteringDelivery delivery) =>
        Volatile.Write(ref s_outboxOwner, delivery);

    public static void RecordMeteringAppendFailed(Core.Multitenancy.TenantMeteringSource source, string stage, Exception error) =>
        MeteringAppendFailed.Add(1, new TagList
        {
            { "source", source.ToString() },
            { "stage", stage },
            { "error_type", error.GetType().Name }
        });

    public static void RecordMeteringOutboxEnqueued(Core.Multitenancy.TenantMeteringSource source) =>
        MeteringOutboxEnqueued.Add(1, new TagList { { "source", source.ToString() } });

    public static void RecordMeteringOutboxDelivered(Core.Multitenancy.TenantMeteringSource source) =>
        MeteringOutboxDelivered.Add(1, new TagList { { "source", source.ToString() } });

    /// <param name="tenantId">Whose events were dropped; set for capacity eviction, which takes from one tenant (SA36).</param>
    public static void RecordMeteringDropped(Core.Multitenancy.TenantMeteringSource source, string reason, long count = 1,
        string? tenantId = null)
    {
        var tags = new TagList { { "source", source.ToString() }, { "reason", reason } };
        if (tenantId is not null)
            tags.Add("tenant", tenantId);
        MeteringOutboxDropped.Add(count, tags);
    }

    public static Activity? StartScheduledJobActivity(long historyId, string scriptHash, int attempt)
    {
        var activity = ActivitySource.StartActivity("orchestrator.scheduled_job", ActivityKind.Internal);
        if (activity is null)
            return null;

        activity.SetTag(ObservabilityConventions.Tags.Environment, Environment.GetEnvironmentVariable("ETLSQL_ENV") ?? "default");
        activity.SetTag(ObservabilityConventions.Tags.Node, Environment.MachineName);
        activity.SetTag(ObservabilityConventions.Tags.Component, "orchestrator");
        activity.SetTag(ObservabilityConventions.Tags.ExecutionMode, "orchestrator");
        activity.SetTag(ObservabilityConventions.Tags.WorkloadKind, "scheduled");
        activity.SetTag(ObservabilityConventions.Tags.ScriptHash, scriptHash);
        if (historyId > 0)
            activity.SetTag(ObservabilityConventions.Tags.JobId, historyId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (attempt > 0)
            activity.SetTag(ObservabilityConventions.Tags.JobAttempt, attempt);
        return activity;
    }

    public static void CompleteScheduledJobActivity(Activity? activity, string status, long durationMs,
        long rowsProcessed, long peakMemoryBytes, double cpuTimeSeconds, long queueWaitMs = 0, int attempt = 0)
    {
        if (activity is not null)
        {
            activity.SetTag(ObservabilityConventions.Tags.Status, status);
            activity.SetTag(ObservabilityConventions.Tags.RowsProcessed, rowsProcessed);
            activity.SetTag(ObservabilityConventions.Tags.PeakMemoryBytes, peakMemoryBytes);
            activity.SetTag(ObservabilityConventions.Tags.CpuTimeSeconds, cpuTimeSeconds);
            activity.SetTag(ObservabilityConventions.Tags.QueueWaitMs, Math.Max(0, queueWaitMs));
            activity.SetStatus(status is "SUCCESS" ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
        }

        var tags = new TagList
        {
            { ObservabilityConventions.Tags.Environment, Environment.GetEnvironmentVariable("ETLSQL_ENV") ?? "default" },
            { ObservabilityConventions.Tags.Node, Environment.MachineName },
            { ObservabilityConventions.Tags.Component, "orchestrator" },
            { ObservabilityConventions.Tags.ExecutionMode, "orchestrator" },
            { ObservabilityConventions.Tags.WorkloadKind, "scheduled" },
            { ObservabilityConventions.Tags.Status, status }
        };

        JobCompletedCounter.Add(1, tags);
        JobDurationMs.Record(Math.Max(0, durationMs), tags);
        JobRowsProcessed.Record(Math.Max(0, rowsProcessed), tags);
        JobPeakMemoryBytes.Record(Math.Max(0, peakMemoryBytes), tags);
        JobCpuTimeSeconds.Record(Math.Max(0, cpuTimeSeconds), tags);
        JobQueueWaitMs.Record(Math.Max(0, queueWaitMs), tags);
        JobAttempts.Record(Math.Max(0, attempt), tags);
    }
}
