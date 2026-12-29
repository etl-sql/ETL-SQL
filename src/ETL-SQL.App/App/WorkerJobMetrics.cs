using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.App;

/// <summary>
/// Earlier runs' metrics, alert memory and quarantine records, kept by the run's parent. The parent knows the run's tenant
/// and job, so a tenant given here, and the job of a quarantine record, are not sent.
/// </summary>
internal sealed class WorkerJobMetrics(WorkerParentChannel channel) : IJobMetricsProvider
{
    public async Task<IReadOnlyList<JobRunMetrics>> GetRecentRunMetricsAsync(
        string? tenantId, string jobName, int limit, CancellationToken cancellationToken = default) =>
        (await AskAsync<RecordList<JobRunMetrics>>(RunRecordServiceContract.RunMetrics,
            new RunMetricsRequest(jobName, Checked(limit))).ConfigureAwait(false)).Rows;

    public async Task<IReadOnlyList<ColumnRunMetrics>> GetRecentColumnMetricsAsync(
        string? tenantId, string jobName, string? targetTable, string columnName, int limit, CancellationToken cancellationToken = default) =>
        (await AskAsync<RecordList<ColumnRunMetrics>>(RunRecordServiceContract.ColumnMetrics,
            new ColumnMetricsRequest(jobName, targetTable, columnName, Checked(limit))).ConfigureAwait(false)).Rows;

    public async Task<IReadOnlyList<ETL_SQL.Core.Execution.Effects.TargetWriteRunMetric>> GetRecentTargetWriteMetricsAsync(
        string? tenantId, string jobName, string targetKey, int limit, CancellationToken cancellationToken = default) =>
        (await AskAsync<RecordList<ETL_SQL.Core.Execution.Effects.TargetWriteRunMetric>>(RunRecordServiceContract.TargetWriteMetrics,
            new TargetWriteMetricsRequest(jobName, targetKey, Checked(limit))).ConfigureAwait(false)).Rows;

    public async Task<AssertJobAlertState?> GetAssertJobAlertStateAsync(
        string? tenantId, string jobName, string assertionKey, CancellationToken cancellationToken = default) =>
        (await AskAsync<AlertStateAnswer>(RunRecordServiceContract.AlertState,
            new AlertStateRequest(jobName, assertionKey)).ConfigureAwait(false)).Found;

    // Best effort, as it is for a job that does not exist: without the memory, the next failure alerts again.
    public Task SaveAssertJobAlertStateAsync(
        string? tenantId, string jobName, string assertionKey, AssertJobAlertState state, CancellationToken cancellationToken = default) =>
        AskAsync<RecordChanged>(RunRecordServiceContract.SaveAlertState, new AlertStateSaveRequest(jobName, assertionKey, state));

    public async Task<QuarantineReplayManifest?> GetQuarantineReplayManifestAsync(
        string? tenantId, string jobName, string quarantineTarget, CancellationToken cancellationToken = default) =>
        (await AskAsync<ReplayManifestAnswer>(RunRecordServiceContract.ReplayManifest,
            new ReplayTargetRequest(quarantineTarget)).ConfigureAwait(false)).Found;

    public Task SaveQuarantineReplayManifestAsync(
        string? tenantId, QuarantineReplayManifest manifest, CancellationToken cancellationToken = default) =>
        AskAsync<RecordChanged>(RunRecordServiceContract.SaveReplayManifest, new ReplayManifestSaveRequest(manifest));

    /// <summary>The parent decides how long the lease lasts.</summary>
    public async Task<bool> TryAcquireQuarantineReplayLeaseAsync(
        string? tenantId, string jobName, string quarantineTarget, string owner, TimeSpan ttl, CancellationToken cancellationToken = default) =>
        (await AskAsync<RecordChanged>(RunRecordServiceContract.AcquireReplay,
            new ReplayLeaseRequest(quarantineTarget, owner)).ConfigureAwait(false)).Done;

    public Task ReleaseQuarantineReplayLeaseAsync(
        string? tenantId, string jobName, string quarantineTarget, string owner, CancellationToken cancellationToken = default) =>
        AskAsync<RecordChanged>(RunRecordServiceContract.ReleaseReplay, new ReplayLeaseRequest(quarantineTarget, owner));

    private static int Checked(int limit) => limit is >= 1 and <= RunRecordServiceContract.MaximumRuns
        ? limit
        : throw new ExecutionException($"A hosted run can compare with 1 to {RunRecordServiceContract.MaximumRuns} earlier runs.");

    private Task<T> AskAsync<T>(string operation, object request) where T : class =>
        channel.AskAsync<T>(typeof(IJobMetricsProvider), "job metrics", operation, request);
}
