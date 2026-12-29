using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// Job and run records for a hosted worker, in the tenant of the identity its parent admitted the run for. What the run
    /// writes is about its own job, whatever the worker says. One instance serves one run, whose operations come one at a time.
    /// </summary>
    internal sealed class RunRecordServiceOperations
    {
        private static readonly TimeSpan ReplayLease = TimeSpan.FromMinutes(30);

        private readonly RelationalJobHistoryStore _store;
        private readonly JobHistoryMetricsProvider _metrics;
        private readonly string? _tenant;
        private readonly ServedRun _run;
        private readonly PagedRead _pages = new(RunRecordServiceContract.RequestInvalid, RunRecordServiceContract.RowTooLarge);

        private RunRecordServiceOperations(RelationalJobHistoryStore store, ExecutionIdentity? identity, ServedRun run)
        {
            _store = store;
            _metrics = new JobHistoryMetricsProvider(store, store);
            _tenant = string.IsNullOrWhiteSpace(identity?.TenantId) ? null : identity.TenantId;
            _run = run;
        }

        public static IReadOnlyList<IServiceOperation> For(RelationalJobHistoryStore store, ExecutionIdentity? identity, ServedRun run)
        {
            var records = new RunRecordServiceOperations(store, identity, run);
            var (tenant, metrics) = (records._tenant, records._metrics);
            return
            [
                List(RunRecordServiceContract.Jobs, named: false, _ => records.JobsAsync()),
                List(RunRecordServiceContract.History, named: null, r => r.Job is null
                    ? store.GetHistoryOfTenantAsync(tenant, r.Limit) : store.GetHistoryForNameAsync(tenant, r.Job, r.Limit)),
                List<JobStatementMetric>(RunRecordServiceContract.Statements, named: false, async r => await store.GetStatementMetricsOfTenantAsync(tenant, r.Limit).ConfigureAwait(false)),
                List<JobDataQualityStatus>(RunRecordServiceContract.QualityStatuses, named: false, async r => await store.GetDataQualityStatusesOfTenantAsync(tenant, r.Limit).ConfigureAwait(false)),
                List<JobDataQualityFailure>(RunRecordServiceContract.QualityFailures, named: false, async r => await store.GetDataQualityFailuresOfTenantAsync(tenant, r.Limit).ConfigureAwait(false)),
                List<JobStateEntry>(RunRecordServiceContract.States, named: null, async r => await store.GetJobStatesOfTenantAsync(tenant, JobId.From(r.Job), r.Limit).ConfigureAwait(false)),
                Read<RecordReadRequest>(RunRecordServiceContract.Job, r => IsName(r.Job) && r is { Limit: 1, Skip: 0 }, async r =>
                    new JobAnswer(await store.GetJobAsync(tenant, r.Job!).ConfigureAwait(false) is { } job ? JobRow.From(job) : null)),

                Read<RunMetricsRequest>(RunRecordServiceContract.RunMetrics, r => IsName(r.Job) && IsRuns(r.Limit), async r =>
                    new RecordList<JobRunMetrics>(await metrics.GetRecentRunMetricsAsync(tenant, r.Job, r.Limit).ConfigureAwait(false))),
                Read<ColumnMetricsRequest>(RunRecordServiceContract.ColumnMetrics, r => IsName(r.Job) && IsName(r.Column) && IsRuns(r.Limit), async r =>
                    new RecordList<ColumnRunMetrics>(await metrics.GetRecentColumnMetricsAsync(tenant, r.Job, r.Target, r.Column, r.Limit).ConfigureAwait(false))),
                Read<TargetWriteMetricsRequest>(RunRecordServiceContract.TargetWriteMetrics, r => IsName(r.Job) && IsName(r.TargetKey) && IsRuns(r.Limit), async r =>
                    new RecordList<ETL_SQL.Core.Execution.Effects.TargetWriteRunMetric>(await metrics.GetRecentTargetWriteMetricsAsync(tenant, r.Job, r.TargetKey, r.Limit).ConfigureAwait(false))),
                Read<AlertStateRequest>(RunRecordServiceContract.AlertState, r => IsName(r.Job) && IsName(r.Assertion), async r =>
                    new AlertStateAnswer(await metrics.GetAssertJobAlertStateAsync(tenant, r.Job, r.Assertion).ConfigureAwait(false))),
                Read<ReplayTargetRequest>(RunRecordServiceContract.ReplayManifest, r => IsName(r.Target), async r =>
                    new ReplayManifestAnswer(run.JobName is null ? null : await metrics.GetQuarantineReplayManifestAsync(tenant, run.JobName, r.Target).ConfigureAwait(false))),

                Change<AlertStateSaveRequest>(RunRecordServiceContract.SaveAlertState, r => IsName(r.Job) && IsName(r.Assertion), (r, _) => records.SaveAlertAsync(r)),
                Change<ReplayManifestSaveRequest>(RunRecordServiceContract.SaveReplayManifest, r => IsName(r.Manifest.QuarantineTarget), (r, _) =>
                    records.ForOwnJobAsync(async job =>
                    {
                        await metrics.SaveQuarantineReplayManifestAsync(
                            tenant, r.Manifest with { JobName = job, ScriptPath = run.ScriptPath }).ConfigureAwait(false);
                        return true;
                    })),
                Change<ReplayLeaseRequest>(RunRecordServiceContract.AcquireReplay, r => IsName(r.Target) && IsName(r.Owner), (r, context) =>
                    records.ForOwnJobAsync(job => metrics.TryAcquireQuarantineReplayLeaseAsync(
                        tenant, job, r.Target, Owner(context, r), ReplayLease))),
                Change<ReplayLeaseRequest>(RunRecordServiceContract.ReleaseReplay, r => IsName(r.Target) && IsName(r.Owner), async (r, context) =>
                {
                    if (run.JobName is null) return ServiceOperationAnswer.Failed(RunRecordServiceContract.OwnJobMissing);
                    await metrics.ReleaseQuarantineReplayLeaseAsync(tenant, run.JobName, r.Target, Owner(context, r)).ConfigureAwait(false);
                    return Changed(true);
                }),
            ];

            // Read answers are not kept in the operation record: they can be large, and nothing depends on them afterwards.
            IServiceOperation Read<T>(string name, Func<T, bool> isValid, Func<T, Task<object>> read) where T : class =>
                new IdentityServiceOperation<T>(name, keepsResult: false, identity, RunRecordServiceContract.RequestInvalid, isValid,
                    async (request, _, _) => Answer(await read(request).ConfigureAwait(false)));

            // named: true or false when the read needs or cannot have a job, null when either will do.
            IServiceOperation List<T>(string name, bool? named, Func<RecordReadRequest, Task<IEnumerable<T>>> read) =>
                new IdentityServiceOperation<RecordReadRequest>(name, keepsResult: false, identity, RunRecordServiceContract.RequestInvalid,
                    r => r.Limit is >= 1 and <= RunRecordServiceContract.MaximumRows && r.Skip >= 0 && (r.Job is null ? named != true : named != false && IsName(r.Job)),
                    (request, _, _) => records._pages.AnswerAsync(name, request, request.Skip, () => read(request)));

            IServiceOperation Change<T>(string name, Func<T, bool> isValid, Func<T, ServiceOperationContext, Task<ServiceOperationAnswer>> change) where T : class =>
                new IdentityServiceOperation<T>(name, keepsResult: true, identity, RunRecordServiceContract.RequestInvalid, isValid,
                    (request, context, _) => change(request, context));
        }

        private static bool IsName(string? name) => !string.IsNullOrWhiteSpace(name);

        private static bool IsRuns(int limit) => limit is >= 1 and <= RunRecordServiceContract.MaximumRuns;

        // A run can only release what it took itself.
        private static string Owner(ServiceOperationContext context, ReplayLeaseRequest request) => $"{context.AttemptId}:{request.Owner}";

        private async Task<IEnumerable<JobRow>> JobsAsync()
        {
            const int page = 1000;
            var jobs = new List<JobRow>();
            while (true)
            {
                var read = (await _store.GetJobsPageAsync(_tenant, page, jobs.Count).ConfigureAwait(false)).Select(JobRow.From).ToList();
                jobs.AddRange(read);
                if (read.Count < page) return jobs;
            }
        }

        // Another job's memory is not this run's to change. Nothing is lost by that but the memory: its next failure alerts again.
        private async Task<ServiceOperationAnswer> SaveAlertAsync(AlertStateSaveRequest request)
        {
            if (_run.JobName is null || !string.Equals(request.Job, _run.JobName, StringComparison.OrdinalIgnoreCase)) return Changed(false);
            await _metrics.SaveAssertJobAlertStateAsync(_tenant, _run.JobName, request.Assertion, request.State).ConfigureAwait(false);
            return Changed(true);
        }

        // The provider throws when the job is gone, which would leave the operation's outcome unknown.
        private async Task<ServiceOperationAnswer> ForOwnJobAsync(Func<string, Task<bool>> change) =>
            _run.JobName is not { } job || await _store.GetJobAsync(_tenant, job).ConfigureAwait(false) is null
                ? ServiceOperationAnswer.Failed(RunRecordServiceContract.OwnJobMissing)
                : Changed(await change(job).ConfigureAwait(false));

        private static ServiceOperationAnswer Changed(bool done) => Answer(new RecordChanged(done));

        private static ServiceOperationAnswer Answer(object answer) =>
            ServiceOperationAnswer.Succeeded(WorkerServiceJson.Write(answer).GetRawText());
    }
}
