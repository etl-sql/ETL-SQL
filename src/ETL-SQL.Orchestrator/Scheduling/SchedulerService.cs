using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine.Scheduling;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ETL_SQL.Orchestrator.Scheduling
{
    public enum ManualTriggerResult
    {
        Accepted,
        JobNotFound,
        AlreadyRunning,
        NodeOverloaded
    }

    public enum ResumeTriggerStatus
    {
        Accepted,
        RunNotFound,
        JobNotFound,
        NotResumable,
        AlreadyRunning,
        NodeOverloaded
    }

    public sealed record ResumeTriggerResult(
        ResumeTriggerStatus Status,
        string? CheckpointLabel = null,
        string? Reason = null);

    public enum RevisionRunStatus
    {
        Accepted,
        JobNotFound,
        AlreadyRunning,
        NodeOverloaded,
        /// <summary>Queued, but no run was recorded: another instance holds the job or history is unavailable.</summary>
        NotStarted,
        /// <summary>The job is an operator's own job, not a run slot, so it runs only its stored script.</summary>
        NotARunSlot,
        /// <summary>This node executes jobs in the sandbox, which cannot run text as its submitter.</summary>
        IdentityNotCarried
    }

    /// <summary>How a cancel request reached its run.</summary>
    public enum RunCancelDelivery
    {
        /// <summary>This node runs it and signalled it.</summary>
        Signalled,
        /// <summary>Another node runs it; the request is recorded for that node to apply.</summary>
        Recorded,
        /// <summary>This node does not run it and has no shared store to record the request in.</summary>
        NotRunningHere,
    }

    /// <summary><see cref="RunId"/> is the history id of the run, set only when it was accepted.</summary>
    public sealed record RevisionRunResult(RevisionRunStatus Status, long? RunId = null);

    /// <summary>
    /// One submitted script revision run through a job without changing the job's stored definition.
    /// </summary>
    internal sealed record RevisionRun(
        string ScriptText,
        ExecutionIdentity? Identity,
        string? SubmittedBy,
        TaskCompletionSource<long> Started,
        bool JobStateRefused);

    /// <summary>
    /// Background service that manages the scheduling and execution of automated ETL-SQL jobs.
    /// Concurrency is limited by <see cref="JobThrottle"/> — jobs beyond the cap are queued
    /// and executed as slots become available.
    /// </summary>
    public class SchedulerService : IJobManager
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly IJobHistoryStore _store;
        private readonly ILogger<SchedulerService> _logger;
        private readonly IConfiguration _configuration;
        private readonly JobThrottle _throttle;
        private readonly ETL_SQL.Core.Execution.ISessionStateManager _sessionManager;
        private readonly INodeCapacityMonitor _capacityMonitor;
        private readonly TenantMeteringDelivery? _meteringDelivery;
        private readonly IScheduledToolPrincipalLookup? _toolPrincipalLookup;
        // Decides when a schedule link is due and where it is armed next. Leases and history
        // stamps stay on the system clock.
        private readonly TimeProvider _clock;
        private CancellationTokenSource? _cts;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, CancellationTokenSource> _runningJobs = new();
        // COMPAT_BREAK: 0.21.0 — equal job names in different tenants can run independently.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<JobId, byte> _scheduledJobStarts = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, Task> _jobTasks = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _runSubmitters = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, JobId> _revisionRunJobs = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _cancelRequested = new();
        private long _nextJobTaskId;

        /// <summary>Identifies this scheduler instance as a lease owner (P1.1). Unique per process
        /// start so a restarted instance never silently inherits its previous leases.</summary>
        private readonly string _leaseOwnerId =
            $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

        /// <summary>Optional inactive-by-default durable dispatch cutover runtime (null until activation).</summary>
        internal ETL_SQL.Orchestrator.Storage.Dispatch.ColdCutoverRuntime? Cutover { get; init; }

        public SchedulerService(IServiceProvider serviceProvider, IJobHistoryStore store,
            ILogger<SchedulerService> logger, JobThrottle throttle, IConfiguration configuration,
            ETL_SQL.Core.Execution.ISessionStateManager sessionManager,
            INodeCapacityMonitor? capacityMonitor = null,
            ITenantMeteringLedger? meteringLedger = null,
            TimeProvider? clock = null,
            IScheduledToolPrincipalLookup? toolPrincipalLookup = null,
            TenantMeteringDelivery? meteringDelivery = null)
        {
            _clock = clock ?? TimeProvider.System;
            _serviceProvider = serviceProvider;
            _store = store;
            _logger = logger;
            _throttle = throttle;
            _configuration = configuration;
            _sessionManager = sessionManager;
            _capacityMonitor = capacityMonitor ?? new NodeCapacityMonitor(configuration);
            // Without a configured outbox, a refused event is logged and counted but not kept.
            _meteringDelivery = meteringDelivery ?? (meteringLedger is null
                ? null
                : new TenantMeteringDelivery(meteringLedger, configuration["Orchestrator:TenantId"], logger,
                    outbox: null, options: null, clock: null, jitter: null));
            _toolPrincipalLookup = toolPrincipalLookup;
        }

        /// <summary>Process-unique owner id for the maintenance lease, matching the heartbeat's form.</summary>
        private readonly string _maintenanceOwner =
            $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

        /// <summary>Lease name for the periodic history/metrics maintenance pass.</summary>
        internal const string MaintenanceLockName = "orchestrator:history-maintenance";

        /// <summary>
        /// Next run of a job that exists only to be run on request. An unscheduled job is driven by
        /// its interval and a null next run means "due now", so a run slot is parked here instead;
        /// a disabled job would not do, because the execution lease refuses one.
        /// </summary>
        public static readonly DateTime ManualOnlyNextRun = JobDefinition.ManualOnlyNextRun;

        /// <summary>Name prefix of a run slot, the only kind of job that accepts submitted text.</summary>
        public const string RunSlotNamePrefix = "PIPELINE:";

        /// <summary>
        /// EXECUTE on an ordinary job means "start its stored script". Only a run slot extends that
        /// to text the caller supplies, so a hash-pinned operator job cannot be used to run anything else.
        /// </summary>
        public static bool IsRunSlot(string jobName) =>
            jobName.Length > RunSlotNamePrefix.Length
            && jobName.StartsWith(RunSlotNamePrefix, StringComparison.Ordinal);

        /// <summary>Returns a snapshot of current concurrency metrics.</summary>
        public JobThrottleMetrics GetMetrics() => _throttle.GetMetrics();

        private DateTime _lastMetricsLog = DateTime.MinValue;
        private DateTime _lastSessionReap = DateTime.MinValue;
        private DateTime _lastHistoryPrune = DateTime.MinValue;
        private Task? _runTask;
        private Task? _cancelPollTask;
        private Task? _meteringDrainTask;

        /// <summary>Starts the background scheduler loop.</summary>
        public void Start()
        {
            _cts = new CancellationTokenSource();
            _lastMetricsLog = DateTime.Now;
            _lastSessionReap = DateTime.Now;
            _lastHistoryPrune = DateTime.Now;
            _runTask = Task.Run(() => RunAsync(_cts.Token));
            if (_store is IJobRunCancelStore cancels)
                _cancelPollTask = Task.Run(() => PollRunCancelsAsync(cancels, _cts.Token));
            if (_meteringDelivery is { HasOutbox: true } delivery)
                _meteringDrainTask = Task.Run(() => DrainMeteringOutboxAsync(delivery, _cts.Token));
            _ = _runTask.ContinueWith(t =>
                _logger.LogError(t.Exception, "Scheduler background task terminated unexpectedly."),
                TaskContinuationOptions.OnlyOnFaulted);
        }

        /// <summary>
        /// Cancels scheduling and waits up to 5 seconds for the loop and queued jobs, including
        /// their final history and schedule writes, to terminate.
        /// </summary>
        /// <remarks>
        /// This method intentionally uses <c>Task.Wait</c> (sync-over-async) so that it can be
        /// called from non-async teardown paths such as <see cref="System.IDisposable.Dispose"/>.
        /// In async contexts, prefer <see cref="StopAsync"/> to avoid blocking a thread-pool
        /// thread during shutdown.
        /// </remarks>
        public void Stop()
        {
            try
            {
                StopAsync().Wait();
            }
            catch (AggregateException ae)
            {
                ae.Handle(ex => ex is OperationCanceledException || ex is TaskCanceledException);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error waiting for scheduler shutdown.");
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            _cts?.Cancel();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                if (_runTask != null)
                {
                    try
                    {
                        await _runTask.WaitAsync(shutdown.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!shutdown.IsCancellationRequested)
                    {
                        // The scheduler loop exits when its own cancellation token is signalled.
                        _logger.LogDebug("Scheduler loop stopped on cancellation.");
                    }
                    catch (Exception ex) when (_runTask.IsCompleted && !shutdown.IsCancellationRequested)
                    {
                        _logger.LogWarning(ex, "Scheduler loop terminated with an error during shutdown.");
                    }
                }
                if (_cancelPollTask != null)
                    await _cancelPollTask.WaitAsync(shutdown.Token).ConfigureAwait(false);
                if (_meteringDrainTask != null)
                    await _meteringDrainTask.WaitAsync(shutdown.Token).ConfigureAwait(false);
                await Task.WhenAll(_jobTasks.Values).WaitAsync(shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                _logger.LogWarning("Scheduler shutdown exceeded 5 seconds; queued jobs may still be finishing.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error waiting for scheduler shutdown.");
            }
        }

        private void QueueJob(JobDefinition job, Func<Task> execute)
        {
            var taskId = Interlocked.Increment(ref _nextJobTaskId);
            var task = Task.Run(async () =>
            {
                try
                {
                    await execute();
                }
                finally
                {
                    var revisions = _revisionRunJobs.Where(pair => pair.Value == job.Id).Select(pair => pair.Key).ToArray();
                    _scheduledJobStarts.TryRemove(job.Id, out _);
                    foreach (var run in revisions) _revisionRunJobs.TryRemove(run, out _);
                }
            }, CancellationToken.None);
            _jobTasks[taskId] = task;
            _ = task.ContinueWith(completed =>
            {
                _jobTasks.TryRemove(taskId, out _);
                if (completed.IsFaulted)
                    _logger.LogError(completed.Exception, "Job {JobName}: queued execution terminated unexpectedly.", job.Name);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private async Task RunAsync(CancellationToken ct)
        {
            _logger.LogInformation("Scheduler service started.");

            try
            {
                await _store.InitializeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to initialize job history store.");
                return;
            }

            // Startup recovery: a previous crash may have left RUNNING rows with no completion write.
            // Reconcile any older than the max job runtime to INTERRUPTED so they are not stuck RUNNING
            // forever (unprunable and invisible to failure reporting). Self-healing per the store contract.
            try
            {
                int maxRuntimeHours = _configuration.GetValue<int>("Orchestrator:MaxJobRuntimeHours", 24);
                if (maxRuntimeHours > 0)
                {
                    var reconciled = await _store.ReconcileStaleRunningAsync(TimeSpan.FromHours(maxRuntimeHours));
                    if (reconciled.Count > 0)
                        _logger.LogWarning("Marked {Count} orphaned RUNNING job-history row(s) as INTERRUPTED on startup.", reconciled.Count);
                    await MeterInterruptedRunsAsync(reconciled);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Startup reconciliation of orphaned RUNNING job-history rows failed.");
            }

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var now = DateTime.Now;
                    var dueJobs = _store is IJobScheduleQueryStore scheduleQueryStore
                        ? await scheduleQueryStore.GetDueJobsAsync(now)
                        : (await _store.GetActiveJobsAsync()).Where(job => job.NextRun == null || job.NextRun <= now);

                    // Cron-scheduled jobs come from their schedule links; the query above covers only
                    // jobs with no schedule attached. The two sets are disjoint by construction, so
                    // there is nothing to de-duplicate between them.
                    if (_store is IJobCatalogStore catalog)
                        dueJobs = dueJobs.Concat(await catalog.GetJobsDueByScheduleAsync(_clock.GetUtcNow().UtcDateTime));

                    foreach (var job in dueJobs)
                    {
                        if (!_scheduledJobStarts.TryAdd(job.Id, 0))
                        {
                            continue;
                        }

                        QueueJob(job, () => ExecuteJobAsync(job));
                    }

                    // Resolve intervals from configuration with safe defaults
                    int metricsIntervalSeconds = _configuration.GetValue<int>("Scheduler:MetricsIntervalSeconds", 60);
                    int sleepIntervalSeconds = _configuration.GetValue<int>("Scheduler:SleepIntervalSeconds", 30);

                    // 8B-1: Periodic metrics emission
                    if (now - _lastMetricsLog >= TimeSpan.FromSeconds(metricsIntervalSeconds))
                    {
                        var metrics = GetMetrics();
                        _logger.LogInformation("Orchestrator Metrics: ActiveJobs={Active}, QueuedJobs={Queued}, MaxConcurrent={Max}, AvailableSlots={Slots}",
                            metrics.ActiveJobs, metrics.QueuedJobs, metrics.MaxJobs, metrics.AvailableSlots);
                        _lastMetricsLog = now;
                    }

                    // 8B-2: Periodic session reaping
                    int reapIntervalMinutes = _configuration.GetValue<int>("Scheduler:SessionReapIntervalMinutes", 60);
                    if (now - _lastSessionReap >= TimeSpan.FromMinutes(reapIntervalMinutes))
                    {
                        int retentionDays = _configuration.GetValue<int>("Session:StaleSessionRetentionDays", 7);
                        _logger.LogInformation("Orchestrator: Executing periodic session reap (stale_days={Days})", retentionDays);
                        _sessionManager.ReapStaleSessions(TimeSpan.FromDays(retentionDays));
                        _lastSessionReap = now;
                    }

                    // Periodic history maintenance. Parent-history and statement-detail retention
                    // are independent: a deployment may keep run summaries indefinitely while
                    // pruning the much denser statement timeline.
                    int historyPruneIntervalMinutes = _configuration.GetValue<int>("Scheduler:HistoryPruneIntervalMinutes", 360);
                    int historyRetentionDays = _configuration.GetValue<int>("Orchestrator:JobHistoryRetentionDays", 30);
                    if (now - _lastHistoryPrune >= TimeSpan.FromMinutes(historyPruneIntervalMinutes))
                    {
                        // Reconcile orphaned/hung RUNNING rows first so they become prunable and visible
                        // to failure reporting, then prune old terminal rows.
                        int maxRuntimeHours = _configuration.GetValue<int>("Orchestrator:MaxJobRuntimeHours", 24);
                        // Roll-up and pruning rewrite shared state. Behind a load balancer every
                        // node reaches this on its own timer, so without a lease they run
                        // concurrently against one database — duplicating roll-up work and racing
                        // each other's deletes. A node that loses the race skips this cycle rather
                        // than waiting: the next pass is minutes away, and blocking a scheduler
                        // loop to do maintenance twice is worse than not doing it now.
                        var maintenanceLocks = _store as IClusterLockStore;
                        var maintenanceLease = TimeSpan.FromMinutes(
                            _configuration.GetValue<int>("Scheduler:MaintenanceLeaseMinutes", 15));
                        var holdsMaintenanceLease = maintenanceLocks is null
                            || await maintenanceLocks.TryAcquireLockAsync(
                                MaintenanceLockName, _maintenanceOwner, maintenanceLease);

                        if (!holdsMaintenanceLease)
                        {
                            _logger.LogDebug(
                                "Skipping history maintenance this cycle; another node holds '{Lock}'.",
                                MaintenanceLockName);
                        }
                        else
                            try
                            {
                                if (maxRuntimeHours > 0)
                                {
                                    var reconciled = await _store.ReconcileStaleRunningAsync(TimeSpan.FromHours(maxRuntimeHours));
                                    if (reconciled.Count > 0)
                                        _logger.LogWarning("Marked {Count} RUNNING job-history row(s) exceeding the max runtime ({Hours}h) as INTERRUPTED.", reconciled.Count, maxRuntimeHours);
                                    await MeterInterruptedRunsAsync(reconciled);
                                }

                                // Roll up BEFORE pruning raw rows, so daily trend captures rows about to
                                // age out. Daily summaries are retained far longer than raw history/samples.
                                var metricsStore = _store as IHostMetricsStore;
                                int rollupRetentionDays = _configuration.GetValue<int>("Orchestrator:HistoryRollupRetentionDays", 400);
                                await _store.RollUpJobHistoryAsync();
                                if (metricsStore != null) await metricsStore.RollUpHostMetricsAsync();
                                if (rollupRetentionDays > 0)
                                {
                                    await _store.PruneJobHistoryDailyAsync(TimeSpan.FromDays(rollupRetentionDays));
                                    if (metricsStore != null) await metricsStore.PruneHostMetricsDailyAsync(TimeSpan.FromDays(rollupRetentionDays));
                                }

                                if (historyRetentionDays > 0)
                                {
                                    int pruned;
                                    if (Cutover?.IsEnabled == true)
                                    {
                                        var cycle = await Cutover.RunRetentionCycleAsync(TimeSpan.FromDays(historyRetentionDays));
                                        pruned = cycle.Value;
                                    }
                                    else
                                    {
                                        pruned = await _store.PruneHistoryAsync(TimeSpan.FromDays(historyRetentionDays));
                                    }
                                    if (pruned > 0)
                                        _logger.LogInformation("Orchestrator: pruned {Count} job-history row(s) older than {Days} day(s).", pruned, historyRetentionDays);
                                }

                                int successfulStatementRetentionDays = _configuration.GetValue<int>(
                                    "Orchestrator:SuccessfulStatementMetricsRetentionDays", 7);
                                int failedStatementRetentionDays = _configuration.GetValue<int>(
                                    "Orchestrator:FailedStatementMetricsRetentionDays", 30);
                                if (successfulStatementRetentionDays > 0 && failedStatementRetentionDays > 0)
                                {
                                    int prunedStatements = await _store.PruneStatementMetricsAsync(
                                        TimeSpan.FromDays(successfulStatementRetentionDays),
                                        TimeSpan.FromDays(failedStatementRetentionDays));
                                    if (prunedStatements > 0)
                                    {
                                        _logger.LogInformation(
                                            "Orchestrator: pruned {Count} statement-metric row(s) using success={SuccessDays}d and failure={FailureDays}d retention.",
                                            prunedStatements,
                                            successfulStatementRetentionDays,
                                            failedStatementRetentionDays);
                                    }
                                }

                                // Host-metrics samples are dense; retain them shorter than job history and
                                // rely on the roll-up for long-term trend. Same store implements both.
                                int hostMetricsRetentionDays = _configuration.GetValue<int>("Orchestrator:HostMetricsRetentionDays", 14);
                                if (hostMetricsRetentionDays > 0 && metricsStore != null)
                                {
                                    int prunedMetrics = await metricsStore.PruneHostMetricsAsync(TimeSpan.FromDays(hostMetricsRetentionDays));
                                    if (prunedMetrics > 0)
                                        _logger.LogInformation("Orchestrator: pruned {Count} host-metrics sample(s) older than {Days} day(s).", prunedMetrics, hostMetricsRetentionDays);
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Job-history maintenance failed; will retry next cycle.");
                            }
                            finally
                            {
                                // Released rather than left to expire, so the next cycle is not blocked
                                // for the remainder of the lease if this node finishes early.
                                if (maintenanceLocks is not null)
                                {
                                    try { await maintenanceLocks.ReleaseLockAsync(MaintenanceLockName, _maintenanceOwner); }
                                    catch (Exception releaseEx)
                                    {
                                        _logger.LogDebug(releaseEx,
                                            "Could not release '{Lock}'; it will expire on its lease.",
                                            MaintenanceLockName);
                                    }
                                }
                            }
                        _lastHistoryPrune = now;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(sleepIntervalSeconds), ct);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in scheduler loop.");
                    // Safety sleep on error to avoid tight loops
                    await Task.Delay(_configuration.GetValue<int>("Scheduler:ErrorSleepMs", 5000), ct);
                }
            }
            _logger.LogInformation("Scheduler service stopped.");
        }

        /// <summary>Enqueues an immediate out-of-schedule execution for an existing job.</summary>
        public async Task<bool> TriggerJobAsync(JobId jobId) =>
            await TriggerJobWithOverridesAsync(jobId, null)
                is ManualTriggerResult.Accepted or ManualTriggerResult.AlreadyRunning;

        /// <summary>
        /// Enqueues a one-run manual execution with optional input-variable overrides. Addressed by
        /// identity: the caller has already resolved and authorized a specific job, and re-resolving
        /// its name here could land on a different tenant's job of the same name.
        /// </summary>
        public async Task<ManualTriggerResult> TriggerJobWithOverridesAsync(
            JobId jobId,
            IReadOnlyDictionary<string, string>? variableOverrides,
            ExecutionIdentity? callerIdentity = null)
        {
            var job = await _store.GetJobByIdAsync(jobId);
            if (job == null) return ManualTriggerResult.JobNotFound;

            // An overloaded node does not start work. A scheduled occurrence stays due and is
            // claimed on a later tick or by a peer; a manual trigger lives only in this request, so
            // it is refused here rather than accepted and then dropped without a history row.
            if (_capacityMonitor.Capture().IsOverloaded)
            {
                _logger.LogWarning(
                    "Job {JobName}: manual trigger refused because this node is overloaded.", job.Name);
                return ManualTriggerResult.NodeOverloaded;
            }

            // The request object belongs to the HTTP scope. Copy it before the detached task so a
            // caller cannot mutate values while the job waits for a throttle slot or retry.
            IReadOnlyDictionary<string, string>? capturedOverrides = variableOverrides is { Count: > 0 }
                ? new Dictionary<string, string>(variableOverrides, StringComparer.OrdinalIgnoreCase)
                : null;

            // Same start guard as the scheduling loop: one execution of a job at a time. A
            // trigger racing an in-flight run coalesces with it instead of starting a duplicate.
            if (!_scheduledJobStarts.TryAdd(job.Id, 0))
            {
                _logger.LogInformation(
                    "Job {JobName}: manual trigger rejected because an execution is already in progress.",
                    job.Name);
                return ManualTriggerResult.AlreadyRunning;
            }

            QueueJob(job, () => ExecuteAdmittedJobAsync(job, capturedOverrides, callerIdentity: callerIdentity));
            return ManualTriggerResult.Accepted;
        }

        /// <summary>
        /// Runs one submitted script revision through an existing job and returns the run it started.
        /// The job supplies the lease, sandbox policy, history and grants; the text comes from the
        /// caller. The stored definition is not changed, the run is never retried, and it does not
        /// count toward quarantine.
        /// </summary>
        /// <param name="managesJob">
        /// The caller holds MANAGE on the job. Without it, the run may use the job's saved state only if the text is the
        /// one that the job stores: the state decides which rows later runs load (#605).
        /// </param>
        public async Task<RevisionRunResult> RunRevisionAsync(
            JobId jobId,
            string scriptText,
            ExecutionIdentity? identity,
            string? submittedBy,
            bool managesJob,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(scriptText);
            var job = await _store.GetJobByIdAsync(jobId);
            if (job == null) return new(RevisionRunStatus.JobNotFound);
            if (!IsRunSlot(job.Name)) return new(RevisionRunStatus.NotARunSlot);

            // The sandbox request carries the job's tenant and no caller, so the text would run as
            // the tenant and past the submitter's row-level security. Refuse rather than widen.
            using (var scope = _serviceProvider.CreateScope())
            {
                if (scope.ServiceProvider.GetService<ISandboxScheduledJobExecutor>() is { } sandbox
                    && (!sandbox.SupportsSubmitterIdentity || identity is null))
                {
                    _logger.LogWarning(
                        "Job {JobName}: revision run refused because sandbox execution cannot carry the submitter's identity.",
                        job.Name);
                    return new(RevisionRunStatus.IdentityNotCarried);
                }
            }

            if (_capacityMonitor.Capture().IsOverloaded)
            {
                _logger.LogWarning(
                    "Job {JobName}: revision run refused because this node is overloaded.", job.Name);
                return new(RevisionRunStatus.NodeOverloaded);
            }

            if (!_scheduledJobStarts.TryAdd(job.Id, 0))
                return new(RevisionRunStatus.AlreadyRunning);

            var revision = new RevisionRun(
                scriptText, identity, submittedBy,
                new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously),
                JobStateRefused: !managesJob && !string.Equals(scriptText, job.Script, StringComparison.Ordinal));
            QueueJob(job, async () =>
            {
                try
                {
                    await ExecuteAdmittedJobAsync(job, revision: revision);
                }
                finally
                {
                    // Reached without a history row only when the lease or the history write failed.
                    revision.Started.TrySetResult(0);
                }
            });

            var runId = await revision.Started.Task.WaitAsync(cancellationToken);
            return runId > 0 ? new(RevisionRunStatus.Accepted, runId) : new(RevisionRunStatus.NotStarted);
        }

        /// <summary>The principal that submitted a still-running revision run, or null.</summary>
        public string? GetRunSubmitter(long historyId) =>
            _runSubmitters.TryGetValue(historyId, out var submitter) ? submitter : null;

        /// <summary>True until revision cleanup and the job's start guard have both been released.</summary>
        public bool IsRevisionRunActive(long historyId) => _revisionRunJobs.ContainsKey(historyId);

        /// <summary>Resumes one failed persistent run from its last completed named checkpoint.</summary>
        public async Task<ResumeTriggerResult> ResumeJobAsync(
            long historyId,
            ExecutionIdentity? callerIdentity = null,
            string? expectedTenantId = null,
            JobId? expectedJobId = null)
        {
            var history = await _store.GetHistoryEntryAsync(historyId);
            if (history is null)
                return new(ResumeTriggerStatus.RunNotFound, Reason: "Run history was not found.");
            if ((expectedTenantId is not null || expectedJobId.HasValue)
                && !string.Equals(history.TenantId, expectedTenantId, StringComparison.Ordinal))
                return new(ResumeTriggerStatus.RunNotFound, Reason: "Run history was not found.");
            if (expectedJobId.HasValue && history.JobId != expectedJobId.Value)
                return new(ResumeTriggerStatus.RunNotFound, Reason: "Run history was not found.");

            if (!IsResumeFailureStatus(history.Status))
                return new(ResumeTriggerStatus.NotResumable,
                    Reason: "Only failed or cancelled runs can be resumed.");
            if (string.IsNullOrWhiteSpace(history.SessionId))
                return new(ResumeTriggerStatus.NotResumable,
                    Reason: "This run was not a persistent session.");
            if (string.IsNullOrWhiteSpace(history.CheckpointLabel))
                return new(ResumeTriggerStatus.NotResumable,
                    Reason: "This run never reached an author-declared checkpoint.");

            var state = await _sessionManager.LoadSession(history.SessionId);
            if (state is null)
                return new(ResumeTriggerStatus.NotResumable,
                    history.CheckpointLabel,
                    "The saved checkpoint has expired or is unavailable on this deployment.");
            if (!TryReadCheckpointLabel(state, out var persistedLabel) ||
                !string.Equals(persistedLabel, history.CheckpointLabel, StringComparison.OrdinalIgnoreCase))
                return new(ResumeTriggerStatus.NotResumable,
                    history.CheckpointLabel,
                    "The saved session no longer contains the recorded checkpoint.");

            // By id, not by the name the run recorded: a resume must return to the same job, never
            // to whatever object happens to hold that name now.
            var job = history.JobId.IsAssigned
                ? await _store.GetJobByIdAsync(history.JobId)
                : null;
            if (job is null || job.Id != history.JobId
                || !string.Equals(job.TenantId, history.TenantId, StringComparison.Ordinal))
                return new(ResumeTriggerStatus.JobNotFound,
                    history.CheckpointLabel,
                    "The saved job no longer exists.");

            try
            {
                var parsed = new Parser(new Lexer(job.Script).Tokenize(), job.Script).Parse();
                if (parsed.Diagnostics.Any(diagnostic =>
                        diagnostic.Severity == DiagnosticSeverity.Error))
                    return new(ResumeTriggerStatus.NotResumable,
                        history.CheckpointLabel,
                        "The current saved script has parse errors and cannot be resumed.");
                if (!parsed.Statements.OfType<SectionLabelStatement>().Any(label =>
                        label.IsTopLevel && label.LabelName.Equals(
                            history.CheckpointLabel, StringComparison.OrdinalIgnoreCase)))
                    return new(ResumeTriggerStatus.NotResumable,
                        history.CheckpointLabel,
                        "The current saved script no longer contains the recorded checkpoint label.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Job {JobName}: could not validate resume checkpoint {Checkpoint}.",
                    job.Name, history.CheckpointLabel);
                return new(ResumeTriggerStatus.NotResumable,
                    history.CheckpointLabel,
                    "The current saved script could not be validated for checkpoint resume.");
            }

            if (_capacityMonitor.Capture().IsOverloaded)
                return new(ResumeTriggerStatus.NodeOverloaded,
                    history.CheckpointLabel,
                    "This Orchestrator node is overloaded. Retry the resume shortly.");

            if (!_scheduledJobStarts.TryAdd(job.Id, 0))
                return new(ResumeTriggerStatus.AlreadyRunning,
                    history.CheckpointLabel,
                    "The job already has an execution in progress.");

            QueueJob(job, () => ExecuteAdmittedJobAsync(
                job, initialSessionId: history.SessionId, resumeFromCheckpoint: true, callerIdentity: callerIdentity));

            return new(ResumeTriggerStatus.Accepted, history.CheckpointLabel);
        }

        /// <summary>Kills a running job instance by its HistoryId.</summary>
        public bool KillJob(long historyId)
        {
            if (_runningJobs.TryGetValue(historyId, out var cts))
            {
                cts.Cancel();
                _logger.LogInformation("Cancelled job history record {HistoryId}.", historyId);
                return true;
            }
            _logger.LogWarning("Attempted to kill job {HistoryId} but it was not found as a running job.", historyId);
            return false;
        }

        /// <summary>
        /// Cancels one run by its history id and marks it, so its outcome is recorded as
        /// <c>CANCELLED</c> and not as a failure of the script. False when this node is not running
        /// that run: it may have finished already, or be running on another node.
        /// </summary>
        public bool CancelRun(long historyId)
        {
            if (!_runningJobs.TryGetValue(historyId, out var cts)) return false;
            _cancelRequested[historyId] = 0;
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The run ended between the lookup and the signal.
                _cancelRequested.TryRemove(historyId, out _);
                return false;
            }
            _logger.LogInformation("Cancellation requested for run {HistoryId}.", historyId);
            return true;
        }

        /// <summary>
        /// Cancels a run wherever it is executing. This node signals it directly when it runs it;
        /// otherwise the request is recorded in the shared store, and the node running the job
        /// picks it up within <c>Scheduler:CancelPollSeconds</c>.
        /// </summary>
        public async Task<RunCancelDelivery> RequestRunCancelAsync(long historyId, string requestedBy)
        {
            if (CancelRun(historyId)) return RunCancelDelivery.Signalled;
            if (_store is not IJobRunCancelStore cancels) return RunCancelDelivery.NotRunningHere;
            await cancels.RequestRunCancelAsync(historyId, requestedBy);
            _logger.LogInformation(
                "Run {HistoryId} is not running on this node; its cancel request was recorded for the node running it.",
                historyId);
            return RunCancelDelivery.Recorded;
        }

        private TimeSpan RunCancelPollInterval =>
            TimeSpan.FromSeconds(Math.Clamp(_configuration.GetValue("Scheduler:CancelPollSeconds", 5), 1, 300));

        /// <summary>Signals the runs on this node that another node recorded a cancel request for.</summary>
        internal async Task<int> ApplyRecordedRunCancelsAsync(IJobRunCancelStore cancels, CancellationToken cancellationToken)
        {
            var running = _runningJobs.Keys.ToArray();
            if (running.Length == 0) return 0;
            var applied = 0;
            foreach (var historyId in await cancels.GetRequestedRunCancelsAsync(running, cancellationToken))
            {
                if (_cancelRequested.ContainsKey(historyId) || !CancelRun(historyId)) continue;
                applied++;
                _logger.LogInformation("Run {HistoryId} cancelled by a request recorded on another node.", historyId);
            }
            return applied;
        }

        private async Task PollRunCancelsAsync(IJobRunCancelStore cancels, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(RunCancelPollInterval, cancellationToken);
                    await ApplyRecordedRunCancelsAsync(cancels, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // A store outage delays remote cancels; it must not stop the poll.
                    _logger.LogWarning(ex, "Reading recorded run cancel requests failed; retrying.");
                }
            }
        }

        /// <summary>
        /// The recorded status of an attempt that did not succeed. A run someone asked to cancel
        /// ended because of that request, whatever error the interrupted statement reported.
        /// </summary>
        private string UnsuccessfulStatus(long historyId) =>
            historyId > 0 && _cancelRequested.ContainsKey(historyId) ? "CANCELLED" : "FAILURE";

        private async Task ExecuteJobAsync(
            JobDefinition job,
            IReadOnlyDictionary<string, string>? variableOverrides = null,
            string? initialSessionId = null,
            bool resumeFromCheckpoint = false)
        {
            var capacity = _capacityMonitor.Capture();
            if (capacity.IsOverloaded)
            {
                _logger.LogWarning(
                    "Job {JobName}: skipping lease claim because this node is overloaded (CPU={Cpu:F1}%, hostCPU={HostCpu}, memory={Memory:F1}%, workerReserved={ReservedPct:F1}%, spillFreeMB={SpillFreeMB}).",
                    job.Name,
                    capacity.ProcessCpuPercent,
                    capacity.HostCpuPercent?.ToString("F1") ?? "n/a",
                    capacity.MemoryLoadPercent,
                    capacity.WorkerMemoryReservationPercent,
                    capacity.SpillDiskFreeBytes / (1024L * 1024L));
                return;
            }

            await ExecuteAdmittedJobAsync(job, variableOverrides, initialSessionId, resumeFromCheckpoint,
                scheduledOccurrence: !resumeFromCheckpoint && variableOverrides is not { Count: > 0 });
        }

        /// <summary>
        /// Runs a job that has already passed the capacity check. A manual trigger or resume is
        /// checked when it is accepted: its caller has been told it is queued, so a later sample
        /// showing the node overloaded must not drop it.
        /// </summary>
        private async Task ExecuteAdmittedJobAsync(
            JobDefinition job,
            IReadOnlyDictionary<string, string>? variableOverrides = null,
            string? initialSessionId = null,
            bool resumeFromCheckpoint = false,
            RevisionRun? revision = null,
            ExecutionIdentity? callerIdentity = null,
            bool scheduledOccurrence = false)
        {
            // P1.1: claim the per-job execution lease before doing anything observable. This is the
            // single choke point for both scheduled and manually triggered runs — another scheduler
            // instance holding the lease means this occurrence is already being executed elsewhere.
            var leaseDuration = TimeSpan.FromSeconds(
                Math.Max(30, _configuration.GetValue<int>("Scheduler:JobLeaseSeconds", 600)));

            long? fenceToken;
            try
            {
                fenceToken = await _store.AcquireJobLeaseAsync(job.Id, _leaseOwnerId, leaseDuration);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Job {JobName}: could not acquire the execution lease.", job.Name);
                return;
            }

            if (fenceToken is null)
            {
                _logger.LogDebug("Job {JobName} is leased by another scheduler instance — skipping.", job.Name);
                return;
            }

            try
            {
                await ExecuteLeasedJobAsync(
                    job, leaseDuration, fenceToken.Value, variableOverrides,
                    initialSessionId, resumeFromCheckpoint, revision, callerIdentity, scheduledOccurrence);
            }
            finally
            {
                try
                {
                    await _store.ReleaseJobLeaseAsync(job.Id, _leaseOwnerId);
                }
                catch (Exception ex)
                {
                    // An unreleased lease self-heals at expiry; never let release failure surface.
                    _logger.LogWarning(ex, "Job {JobName}: failed to release the execution lease.", job.Name);
                }
            }
        }

        internal static ExecutionIdentity? ResolveJobExecutionIdentity(
            JobDefinition job,
            ExecutionIdentity? explicitIdentity = null,
            ExecutionIdentity? submitterIdentity = null)
        {
            // Submitted revision text is the submitter's, not the owner's: running it as the owner
            // would give the submitter the owner's rights (ST21b). The run stays in the job's tenant.
            if (submitterIdentity is not null)
            {
                return string.IsNullOrWhiteSpace(job.TenantId)
                    ? submitterIdentity
                    : submitterIdentity with { TenantId = job.TenantId };
            }

            if (!string.IsNullOrWhiteSpace(job.CreatedBy))
            {
                if (explicitIdentity is not null &&
                    string.Equals(explicitIdentity.EffectiveUser, job.CreatedBy, StringComparison.OrdinalIgnoreCase))
                {
                    return string.IsNullOrWhiteSpace(job.TenantId)
                        ? explicitIdentity
                        : explicitIdentity with { TenantId = job.TenantId };
                }

                return new ExecutionIdentity
                {
                    EffectiveUser = job.CreatedBy,
                    RealUser = job.CreatedBy,
                    TenantId = job.TenantId,
                    IsAdmin = false,
                    Scopes = job.CreatedBy.StartsWith("service:", StringComparison.OrdinalIgnoreCase)
                        ? [OrchestratorObjectAuthorizer.ScopeExecute, OrchestratorObjectAuthorizer.ScopeRead]
                        : []
                };
            }

            return explicitIdentity;
        }

        internal async Task<ExecutionIdentity?> ResolveAttemptIdentityAsync(
            JobDefinition job, ExecutionIdentity? caller, RevisionRun? revision, CancellationToken ct,
            bool scheduledOccurrence = false)
        {
            var identity = ResolveJobExecutionIdentity(job, caller, revision?.Identity);
            if (_toolPrincipalLookup is null || revision is not null || identity is null
                || string.IsNullOrWhiteSpace(job.CreatedBy) || string.IsNullOrWhiteSpace(job.TenantId))
                return identity;

            if (scheduledOccurrence && caller is null)
            {
                if (_store is not IJobToolApprovalStore approvals || !await approvals.HasToolApprovalAsync(job, ct))
                    return identity;

                var approvedOwner = await _toolPrincipalLookup.ResolveAsync(job.TenantId, job.CreatedBy, ct);
                if (approvedOwner is null || !await approvals.HasToolApprovalAsync(job, ct))
                    return identity;

                return identity with { ToolPrincipal = approvedOwner with { ApprovedSavedScriptOnly = true } };
            }

            if (identity.ToolPrincipal is not { WithinExecutionScope: true } verified
                || !string.Equals(verified.TenantId, job.TenantId, StringComparison.Ordinal))
                return identity;

            var current = await _store.GetJobByIdAsync(job.Id);
            if (current is null || current.Version != job.Version
                || !string.Equals(current.TenantId, job.TenantId, StringComparison.Ordinal)
                || !string.Equals(current.CreatedBy, job.CreatedBy, StringComparison.OrdinalIgnoreCase))
                return identity with { ToolPrincipal = null };

            var principal = await _toolPrincipalLookup.ResolveAsync(job.TenantId, job.CreatedBy, ct);
            return identity with { ToolPrincipal = principal };
        }

        private async Task ExecuteLeasedJobAsync(
            JobDefinition job,
            TimeSpan leaseDuration,
            long fenceToken,
            IReadOnlyDictionary<string, string>? variableOverrides,
            string? initialSessionId,
            bool resumeFromCheckpoint,
            RevisionRun? revision = null,
            ExecutionIdentity? callerIdentity = null,
            bool scheduledOccurrence = false)
        {
            _logger.LogInformation("Job runner: {JobName} starting execution cycle (MaxRetries={Max}).", job.Name, job.MaxRetries);

            // RG10: the due list this run came from may be stale. Another instance may have run and recorded
            // the same occurrence and released the lease since the list was read; the lease now held makes a
            // fresh read decisive, so an occurrence that is no longer due is not run again.
            if (scheduledOccurrence && !await IsOccurrenceStillDueAsync(job))
            {
                _logger.LogInformation(
                    "Job {JobName}: its occurrence was already run by another instance; not running it again.", job.Name);
                return;
            }

            // A revision run executes the submitted text, so the stored hash policy does not apply
            // to it; the hash recorded on the run is the hash of what actually ran.
            var script = revision?.ScriptText ?? job.Script;
            var currentHash = "sha256:" + Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(script))).ToLowerInvariant();

            bool? hashMatched = null;
            if (revision is null && job.ScriptHash is not null)
            {
                hashMatched = string.Equals(currentHash, job.ScriptHash, StringComparison.OrdinalIgnoreCase);
                if (!hashMatched.Value)
                {
                    var mismatchMsg = $"Script hash mismatch for job '{job.Name}'. Expected: {job.ScriptHash}, Got: {currentHash}";
                    _logger.LogWarning(mismatchMsg);
                    if (job.HashPolicy.Equals("Block", StringComparison.OrdinalIgnoreCase))
                    {
                        long blockedId = 0;
                        try { blockedId = await _store.LogJobStartAsync(job.Id); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // The block still stands; only its history row is missing, so say so.
                            _logger.LogError("Could not record the BLOCKED run of job {JobName} (script hash mismatch): {ErrorType}",
                                ETL_SQL.Core.Common.LogSanitizer.Clean(job.Name), ex.GetType().Name);
                        }
                        var blockedSw = System.Diagnostics.Stopwatch.StartNew();
                        using var blockedActivity = SchedulerObservability.StartScheduledJobActivity(blockedId, currentHash, attempt: 0);
                        if (blockedId > 0)
                            await _store.LogJobEndAsync(blockedId, "BLOCKED", mismatchMsg,
                                scriptHashAtRunTime: currentHash, hashMatched: false);
                        blockedSw.Stop();
                        SchedulerObservability.CompleteScheduledJobActivity(
                            blockedActivity, "BLOCKED", blockedSw.ElapsedMilliseconds, 0, 0, 0);
                        // A blocked run still consumed its occurrence: advance the schedule so the job
                        // does not re-fire immediately and block again on every tick.
                        var blockedNextRun = await AdvanceScheduleLinksAsync(job, _clock.GetUtcNow().UtcDateTime) ?? CalculateNextRun(job);
                        try { await _store.TryUpdateJobLastRunFencedAsync(job.Id, DateTime.Now, blockedNextRun, fenceToken); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // Without the advance the job fires again next tick and is blocked again.
                            _logger.LogError("Could not advance the schedule of blocked job {JobName}: {ErrorType}",
                                ETL_SQL.Core.Common.LogSanitizer.Clean(job.Name), ex.GetType().Name);
                        }
                        return;
                    }
                }
            }

            string sessionId = string.IsNullOrWhiteSpace(initialSessionId)
                ? $"job-{Guid.NewGuid():N}"
                : initialSessionId;
            int maxAttempts = revision is null ? Math.Max(1, job.MaxRetries + 1) : 1;
            ScriptExecutionResult? lastResult = null;
            var finalStatus = "FAILURE";

            using var cycleCts = CancellationTokenSource.CreateLinkedTokenSource(_cts?.Token ?? default);
            long lastHistoryId = 0;

            // A scheduled run consumes its occurrence before the script starts. An instance that dies
            // mid-run then leaves nothing due for another instance to run again; startup reconciliation
            // marks its history row INTERRUPTED for an operator to reconcile (RG10).
            if (revision is null && !await ClaimOccurrenceAsync(job, fenceToken))
                return;

            // An unattended hosted run: statement-level retries need positive evidence of no effect (RG10).
            // It carries the job's identity, so the run reads and saves the state of this job (#605).
            var jobStateRefused = revision?.JobStateRefused ?? false;
            using var hostedRun = ETL_SQL.Core.Execution.Effects.HostedExecution.Enter(job.Id, jobStateRefused);

            // Renew the lease while the job runs (retries with backoff can far outlive the lease
            // duration). Losing the lease cancels the run: another instance may now own the job.
            var leaseHeartbeat = StartLeaseHeartbeat(job.Id, job.Name, leaseDuration, cycleCts);

            try
            {
                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    if (cycleCts.IsCancellationRequested) break;
                    if (lastHistoryId > 0)
                    {
                        _runningJobs.TryRemove(lastHistoryId, out _);
                    }

                    long historyId = 0;
                    try
                    {
                        historyId = await _store.LogJobStartAsync(job.Id);
                        lastHistoryId = historyId;
                        if (historyId > 0) _runningJobs[historyId] = cycleCts;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to log job start for {JobName}.", job.Name);
                    }
                    // SA30 §2.4: one identity per attempt, shared by the sandbox run and its metering
                    // event, even when no history row exists to name it.
                    var attemptRunId = historyId > 0
                        ? $"history-{historyId}"
                        : FallbackAttemptRunId(job.Id, attempt);

                    if (revision is not null)
                    {
                        // The submitter follows this run by its id. Without one there is nothing to
                        // follow, so the text is not executed.
                        if (historyId <= 0) break;
                        if (!string.IsNullOrWhiteSpace(revision.SubmittedBy))
                            _runSubmitters[historyId] = revision.SubmittedBy;
                        _revisionRunJobs[historyId] = job.Id;
                        revision.Started.TrySetResult(historyId);
                    }

                    var attemptSw = System.Diagnostics.Stopwatch.StartNew();
                    using var attemptActivity = SchedulerObservability.StartScheduledJobActivity(historyId, currentHash, attempt);
                    var attemptStatus = "FAILURE";
                    var attemptAmbiguous = false;
                    var scriptStarted = false;
                    long attemptRows = 0;
                    long attemptPeakMemory = 0;
                    double attemptCpuSeconds = 0;
                    long attemptQueueWaitMs = 0;
                    var usedSandbox = false;
                    var sandboxAttempted = false;
                    var timeoutSeconds = ReadJobTimeoutSeconds(job.Options);
                    using var attemptCts = timeoutSeconds is > 0
                        ? CancellationTokenSource.CreateLinkedTokenSource(cycleCts.Token)
                        : null;
                    try
                    {
                        await SetRunStateOrCancelAsync(job, fenceToken, ScheduledJobRunState.Queued, cycleCts);
                        var throttleSw = System.Diagnostics.Stopwatch.StartNew();
                        var (workloadOptions, slotWeight) = ReadJobSchedulingHints(job.Options);
                        var workloadClass = JobThrottle.ClassifyWorkload(script, workloadOptions);
                        await using var slot = (IAsyncDisposable)await _throttle.AcquireAsync(
                            job.Name, workloadClass, slotWeight, cycleCts.Token);
                        // COMPAT_BREAK: 0.21.0 — a lease lost while queued cannot start execution.
                        await SetRunStateOrCancelAsync(job, fenceToken, ScheduledJobRunState.Running, cycleCts);
                        throttleSw.Stop();
                        var queueWaitMs = throttleSw.ElapsedMilliseconds;
                        attemptQueueWaitMs = queueWaitMs;
                        _logger.LogInformation("Job {JobName} acquired throttle slot. Queue wait: {QueueWaitMs} ms.", job.Name, queueWaitMs);
                        using var scope = _serviceProvider.CreateScope();
                        if (attemptCts is not null)
                            attemptCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds!.Value));
                        var attemptToken = (attemptCts ?? cycleCts).Token;
                        var effectiveIdentity = await ResolveAttemptIdentityAsync(
                            job, callerIdentity, revision, attemptToken, scheduledOccurrence);
                        var sandboxExecutor = scope.ServiceProvider.GetService<ISandboxScheduledJobExecutor>();
                        if (sandboxExecutor is not null)
                        {
                            // RunRevisionAsync refuses this up front; submitted text and owned jobs must
                            // never reach an executor that would drop their identity.
                            if (effectiveIdentity is not null && !sandboxExecutor.SupportsSubmitterIdentity)
                                throw new InvalidOperationException(
                                    "Sandbox execution cannot carry the job's execution identity.");
                            sandboxAttempted = true;
                            scriptStarted = true;
                            lastResult = await sandboxExecutor.ExecuteAsync(
                                revision is null ? job : job with { Script = script },
                                attemptRunId, attempt, sessionId, resumeFromCheckpoint, queueWaitMs,
                                variableOverrides, attemptToken, effectiveIdentity);
                            usedSandbox = true;
                        }
                        else
                        {
                            var executor = scope.ServiceProvider.GetRequiredService<IScriptExecutor>();
                            scriptStarted = true;
                            lastResult = revision is not null
                                ? await executor.ExecuteTextAsync(
                                    script, sessionId, attemptToken, job.Name, queueWaitMs,
                                    executionIdentity: effectiveIdentity)
                                : resumeFromCheckpoint
                                ? await executor.ResumeTextAsync(
                                    job.Script, sessionId, attemptToken, job.Name, queueWaitMs,
                                    executionIdentity: effectiveIdentity)
                                : variableOverrides is { Count: > 0 }
                                ? await executor.ExecuteTextAsync(
                                    job.Script, sessionId, attemptToken, job.Name, queueWaitMs,
                                    executionIdentity: effectiveIdentity, variableOverrides: variableOverrides)
                                : await executor.ExecuteTextAsync(
                                    job.Script, sessionId, attemptToken, job.Name, queueWaitMs,
                                    executionIdentity: effectiveIdentity);
                        }
                        sessionId = lastResult.SessionId ?? sessionId;

                        if (lastResult.Success)
                        {
                            _logger.LogInformation("Job {JobName} finished successfully on attempt {Attempt}. (RAM: {Mem} bytes, CPU: {Cpu}s)",
                                job.Name, attempt, lastResult.PeakMemoryBytes, lastResult.CpuTimeSeconds);
                            attemptStatus = "SUCCESS";
                            attemptRows = lastResult.RowsProcessed;
                            attemptPeakMemory = lastResult.PeakMemoryBytes;
                            attemptCpuSeconds = lastResult.CpuTimeSeconds;
                            finalStatus = "SUCCESS";

                            // COMPAT_BREAK: 0.20.0 — an evidence outage cannot replay completed work.
                            await PersistAttemptEvidenceAsync(job, historyId, "SUCCESS", lastResult,
                                sessionId, currentHash, hashMatched);

                            break; // Done
                        }
                        else
                        {
                            var safeError = SecretRedactor.Redact(lastResult.ErrorMessage);
                            _logger.LogWarning("Job {JobName} finished with failure on attempt {Attempt}/{Max}: {Error}",
                                job.Name, attempt, maxAttempts, safeError);
                            attemptAmbiguous = lastResult.IsAmbiguous;
                            attemptStatus = lastResult.IsAmbiguous
                                ? "AMBIGUOUS"
                                : lastResult.WasCancelled
                                    ? "CANCELLED"
                                    : UnsuccessfulStatus(historyId);
                            attemptRows = lastResult.RowsProcessed;
                            attemptPeakMemory = lastResult.PeakMemoryBytes;
                            attemptCpuSeconds = lastResult.CpuTimeSeconds;
                            finalStatus = "FAILURE";

                            await PersistAttemptEvidenceAsync(job, historyId, attemptStatus, lastResult,
                                sessionId, currentHash, hashMatched);
                        }
                    }
                    catch (OperationCanceledException timeoutEx) when (attemptCts is { IsCancellationRequested: true } && !cycleCts.IsCancellationRequested)
                    {
                        usedSandbox |= sandboxAttempted && SandboxExecutionCoordinator.TenantCodeStarted(timeoutEx);
                        _logger.LogWarning("Job {JobName} timed out on attempt {Attempt} after {TimeoutSeconds}s.",
                            job.Name, attempt, timeoutSeconds);
                        lastResult = new ScriptExecutionResult(
                            false,
                            0,
                            $"Job execution timed out after {timeoutSeconds}s.",
                            CountersAvailable: !sandboxAttempted);
                        finalStatus = "FAILURE";
                        attemptStatus = UnsuccessfulStatus(historyId);
                        await PersistAttemptEvidenceAsync(job, historyId, attemptStatus, lastResult,
                            sessionId, currentHash, hashMatched);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error executing job {JobName} on attempt {Attempt}.", job.Name, attempt);
                        usedSandbox |= sandboxAttempted && SandboxExecutionCoordinator.TenantCodeStarted(ex);
                        if (ex is SandboxTeardownException or SandboxPrepareTeardownException)
                        {
                            usedSandbox = true;
                            attemptAmbiguous = true;
                            attemptStatus = "AMBIGUOUS";
                            lastResult = new ScriptExecutionResult(
                                false,
                                0,
                                SecretRedactor.Redact(ex.Message),
                                RetryAllowed: false,
                                IsAmbiguous: true,
                                CountersAvailable: false);
                        }
                        // Only an operator's cancel request is CANCELLED. Lease loss and host shutdown
                        // also cancel cycleCts, but the run was taken away, not cancelled: it stays a
                        // FAILURE, as UnsuccessfulStatus records it.
                        else if (ex is OperationCanceledException && historyId > 0 && _cancelRequested.ContainsKey(historyId))
                        {
                            attemptStatus = "CANCELLED";
                            lastResult = new ScriptExecutionResult(
                                false,
                                0,
                                "Job execution was cancelled.",
                                WasCancelled: true,
                                CountersAvailable: false);
                        }
                        else
                        {
                            lastResult = new ScriptExecutionResult(false, 0, SecretRedactor.Redact(ex.Message));
                            attemptStatus = UnsuccessfulStatus(historyId);
                        }
                        finalStatus = "FAILURE";
                        await PersistAttemptEvidenceAsync(job, historyId, attemptStatus, lastResult,
                            sessionId, currentHash, hashMatched);
                    }
                    finally
                    {
                        // This is outside the execution/retry catch. A state-write outage cannot
                        // change a completed outcome into a retry of external writes.
                        try
                        {
                            if (_store is IScheduledJobActivityStore activityStore
                                && !await activityStore.TrySetScheduledJobRunStateAsync(
                                    job.Id, _leaseOwnerId, fenceToken, ScheduledJobRunState.Idle))
                                cycleCts.Cancel();
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Job {JobName}: failed to clear its recorded run state.", job.Name);
                            cycleCts.Cancel();
                        }
                        attemptSw.Stop();
                        SchedulerObservability.CompleteScheduledJobActivity(
                            attemptActivity,
                            attemptStatus,
                            attemptSw.ElapsedMilliseconds,
                            attemptRows,
                            attemptPeakMemory,
                            attemptCpuSeconds,
                            attemptQueueWaitMs,
                            attempt);
                        if (historyId > 0 && !string.IsNullOrWhiteSpace(job.TenantId))
                        {
                            try
                            {
                                await _store.SaveTenantUsageAsync(new TenantUsageRecord(
                                    0,
                                    job.TenantId,
                                    historyId,
                                    job.JobType.ToString(),
                                    attemptStatus,
                                    attemptRows,
                                    attemptPeakMemory,
                                    attemptCpuSeconds,
                                    attemptSw.ElapsedMilliseconds,
                                    DateTime.UtcNow));
                            }
                            catch (Exception ex)
                            {
                                // Metering is evidence, never execution authority. A ledger outage
                                // cannot turn a completed tenant workload into a retry or duplicate write.
                                _logger.LogError(ex,
                                    "Failed to persist tenant usage for job {JobName}, history {HistoryId}.",
                                    job.Name, historyId);
                            }
                        }

                        // The ledger records every tenant attempt, with or without a history row.
                        if (_meteringDelivery is not null && !string.IsNullOrWhiteSpace(job.TenantId))
                        {
                            try
                            {
                                var statements = lastResult?.StatementMetrics ?? [];
                                var meteringStatus = attemptStatus switch
                                {
                                    "SUCCESS" => TenantMeteringStatus.Succeeded,
                                    "CANCELLED" => TenantMeteringStatus.Cancelled,
                                    "AMBIGUOUS" => TenantMeteringStatus.Ambiguous,
                                    _ when attemptAmbiguous || (usedSandbox && lastResult?.CountersAvailable == false) => TenantMeteringStatus.Ambiguous,
                                    _ => TenantMeteringStatus.Failed
                                };
                                long ioReadBytes = !usedSandbox
                                    ? 0
                                    : lastResult is { TotalSpillReadBytes: >= 0 }
                                        ? lastResult.TotalSpillReadBytes
                                        : statements.Sum(metric => Math.Max(0, metric.SpillReadBytes));
                                long ioWriteBytes = !usedSandbox
                                    ? 0
                                    : lastResult is { TotalSpilledBytes: >= 0 }
                                        ? lastResult.TotalSpilledBytes
                                        : statements.Sum(metric => Math.Max(0, metric.SpilledBytes));
                                await _meteringDelivery.DeliverAsync(job.TenantId, new TenantMeteringEvent
                                {
                                    SourceEventId = attemptRunId,
                                    Source = TenantMeteringSource.Scheduler,
                                    WorkloadClass = job.JobType == JobTargetKind.Report
                                        ? TenantWorkloadClass.Report
                                        : TenantWorkloadClass.Script,
                                    ConnectorClass = TenantConnectorClass.None,
                                    Status = meteringStatus,
                                    Rows = attemptRows,
                                    SandboxCpuMilliseconds = usedSandbox
                                        ? ToMilliseconds(attemptCpuSeconds)
                                        : 0,
                                    SandboxPeakMemoryBytes = usedSandbox ? attemptPeakMemory : 0,
                                    SandboxIoReadBytes = ioReadBytes,
                                    SandboxIoWriteBytes = ioWriteBytes,
                                    ConcurrencyUnits = (!sandboxAttempted || usedSandbox) ? 1 : 0,
                                    DurationMilliseconds = attemptSw.ElapsedMilliseconds,
                                    RecordedAtUtc = DateTimeOffset.UtcNow
                                });
                            }
                            catch (Exception ex)
                            {
                                // Delivery never throws; this guards building the event. Metering is
                                // evidence, never execution authority.
                                _logger.LogError(ex,
                                    "Failed to record counts-only tenant metering for job {JobName}, run {RunId}.",
                                    job.Name, attemptRunId);
                            }
                        }
                    }

                    if (cycleCts.IsCancellationRequested) break;

                    if (lastResult?.RetryAllowed == false)
                    {
                        _logger.LogError(
                            "Job {JobName} will not be retried because its failure has an ambiguous external write outcome.",
                            job.Name);
                        break;
                    }

                    // RG10: an attempt that reached the executor may have written or sent something
                    // before it failed, so running the script again could repeat it. Only an attempt
                    // known not to have started is retried automatically.
                    // COMPAT_BREAK: 0.24 — MAX_RETRIES used to retry any failed attempt.
                    if (attempt < maxAttempts && scriptStarted && lastResult?.ExecutionNotStarted != true)
                    {
                        _logger.LogError(
                            "Job {JobName} will not be retried automatically: attempt {Attempt} had started the script, " +
                            "so some of its effects may already have happened. Reconcile them before running the job again.",
                            job.Name, attempt);
                        break;
                    }

                    if (attempt < maxAttempts)
                    {
                        int backoffSeconds = (int)Math.Pow(2, attempt - 1) * job.RetryDelaySeconds;
                        backoffSeconds = Math.Min(backoffSeconds, 3600); // Cap at 1 hour

                        _logger.LogInformation("Job {JobName} failed. Retrying in {Delay}s (Backoff). Session: {SessionId}",
                            job.Name, backoffSeconds, sessionId);

                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), cycleCts.Token);
                        }
                        catch (TaskCanceledException) { break; }
                    }
                }
            }
            finally
            {
                if (lastHistoryId > 0)
                {
                    _runningJobs.TryRemove(lastHistoryId, out _);
                    _runSubmitters.TryRemove(lastHistoryId, out _);
                    _cancelRequested.TryRemove(lastHistoryId, out _);
                    if (_store is IJobRunCancelStore cancels)
                    {
                        try { await cancels.ClearRunCancelAsync(lastHistoryId); }
                        catch (Exception ex)
                        {
                            // The request ages out of the store; it can no longer match a running job.
                            _logger.LogDebug(ex, "Clearing the cancel request of run {HistoryId} failed.", lastHistoryId);
                        }
                    }
                }

                if (!cycleCts.IsCancellationRequested)
                    cycleCts.Cancel();
                await leaseHeartbeat;
            }

            var notificationDispatch = _serviceProvider.GetService<NotificationDispatchService>();
            if (notificationDispatch is not null)
            {
                await notificationDispatch.DispatchJobNotificationsAsync(
                    job, finalStatus, lastHistoryId, lastResult, _cts?.Token ?? default);
            }

            // A revision run is nobody's scheduled occurrence: it neither consumes one nor re-arms
            // the interval, so a run slot stays manual and a scheduled job keeps its next run.
            var nextRun = revision is not null
                ? job.NextRun
                : await AdvanceScheduleLinksAsync(job, _clock.GetUtcNow().UtcDateTime) ?? CalculateNextRun(job);
            var fencedOut = false;
            try
            {
                // Fenced write: if this node was paused past its lease and another instance took over the
                // job (advancing the fence token), this update matches zero rows and we skip rescheduling
                // rather than overwrite the new owner's state (P1.8).
                fencedOut = !await _store.TryUpdateJobLastRunFencedAsync(job.Id, DateTime.Now, nextRun, fenceToken);
                if (fencedOut)
                    _logger.LogWarning(
                        "Job {JobName}: skipped the last-run/next-run update — the execution lease was reclaimed " +
                        "by another instance (fenced out, token {Token}).", job.Name, fenceToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to update last run info for {JobName}.", job.Name);
            }

            // An author's failing draft must not disable the job for everyone else, and a node that
            // lost the job's lease no longer decides its state: the new owner does.
            if (revision is null && !fencedOut)
                await QuarantineIfRepeatedlyFailingAsync(job);
        }

        /// <summary>
        /// Records the run of a scheduled occurrence (last run and next run, fenced by the lease) before
        /// its script starts. False means the run must not start: the lease moved to another instance,
        /// or the store could not record it, in which case the job stays due and runs on a later tick.
        /// </summary>
        /// <summary>
        /// Whether a scheduled occurrence is still due, read under the execution lease. It applies the
        /// rules of the due queries to the job's current row and schedule links. A read that fails counts
        /// as not due: the occurrence stays recorded as it is and the next tick reads it again.
        /// </summary>
        internal async Task<bool> IsOccurrenceStillDueAsync(JobDefinition job)
        {
            try
            {
                var current = await _store.GetJobByIdAsync(job.Id);
                if (current is null || !current.IsEnabled) return false;

                if (_store is IJobCatalogStore catalog)
                {
                    var links = await catalog.GetJobSchedulesAsync(job.Id);
                    if (links.Count > 0)
                    {
                        var nowUtc = _clock.GetUtcNow().UtcDateTime;
                        foreach (var link in links)
                        {
                            if (link.NextRun is not { } next || next > nowUtc) continue;
                            if (await catalog.GetScheduleByIdAsync(link.ScheduleId) is { IsEnabled: true })
                                return true;
                        }

                        return false;
                    }
                }

                return current.NextRun is null || current.NextRun <= DateTime.Now;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Job {JobName} was not started: whether its occurrence is still due could not be read.", job.Name);
                return false;
            }
        }

        private async Task<bool> ClaimOccurrenceAsync(JobDefinition job, long fenceToken)
        {
            try
            {
                var nextRun = await AdvanceScheduleLinksAsync(job, _clock.GetUtcNow().UtcDateTime) ?? CalculateNextRun(job);
                if (await _store.TryUpdateJobLastRunFencedAsync(job.Id, DateTime.Now, nextRun, fenceToken))
                    return true;
                _logger.LogWarning(
                    "Job {JobName} was not started: another instance took its execution lease before the run was recorded.",
                    job.Name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Job {JobName} was not started: its run could not be recorded first, so it stays due.", job.Name);
            }
            return false;
        }

        /// <summary>
        /// SA03: meters a tenant attempt whose process died before its own metering ran. The event
        /// uses the attempt's own identity (<c>history-{id}</c>), so it can never be charged to a later
        /// run, and if the attempt's real event reached the ledger before the loss, the ledger's unique
        /// key keeps that one. Nothing about the lost attempt is known, so nothing is invented: the
        /// status is <see cref="TenantMeteringStatus.Ambiguous"/> and every measure, including the
        /// concurrency unit and duration, is zero.
        /// </summary>
        internal async Task MeterInterruptedRunsAsync(IReadOnlyList<InterruptedJobRun>? runs)
        {
            if (_meteringDelivery is null || runs is null) return;
            foreach (var run in runs)
            {
                if (string.IsNullOrWhiteSpace(run.TenantId)) continue;
                // Delivery never throws; an outage keeps the event in the outbox.
                await _meteringDelivery.DeliverAsync(run.TenantId, InterruptedAttemptEvent(run, DateTimeOffset.UtcNow));
            }
        }

        internal static TenantMeteringEvent InterruptedAttemptEvent(InterruptedJobRun run, DateTimeOffset recordedAtUtc) => new()
        {
            SourceEventId = $"history-{run.HistoryId.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            Source = TenantMeteringSource.Scheduler,
            WorkloadClass = run.JobType switch
            {
                JobTargetKind.Report => TenantWorkloadClass.Report,
                null => TenantWorkloadClass.Other,
                _ => TenantWorkloadClass.Script
            },
            ConnectorClass = TenantConnectorClass.None,
            Status = TenantMeteringStatus.Ambiguous,
            RecordedAtUtc = recordedAtUtc
        };

        /// <summary>
        /// The run id of an attempt that has no history row. It is canonical for the metering ledger
        /// (<c>^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$</c>) and unique per attempt.
        /// </summary>
        internal static string FallbackAttemptRunId(JobId jobId, int attempt)
        {
            // This runs on the attempt path before its try, so it must not throw for any job id.
            var id = jobId.Value ?? string.Empty;
            var segment = new StringBuilder("job-", 4 + Math.Min(id.Length, 64) + 1);
            foreach (var c in id.AsSpan(0, Math.Min(id.Length, 64)))
                segment.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-' ? c : '-');
            if (id.Length > 0) segment.Append('-');
            return $"{segment}a{attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}";
        }

        private async Task DrainMeteringOutboxAsync(TenantMeteringDelivery delivery, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await delivery.DrainOnceAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // The outbox file itself failed. Metering never stops scheduling; the next pass retries.
                    _logger.LogError(ex, "The metering outbox drain pass failed.");
                }

                try
                {
                    await Task.Delay(delivery.PollInterval, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private static long ToMilliseconds(double seconds)
        {
            if (!double.IsFinite(seconds) || seconds <= 0) return 0;
            var value = seconds * 1000d;
            return value >= long.MaxValue ? long.MaxValue : checked((long)Math.Round(value));
        }

        private async Task SetRunStateOrCancelAsync(
            JobDefinition job, long fenceToken, ScheduledJobRunState state, CancellationTokenSource cycleCts)
        {
            if (_store is not IScheduledJobActivityStore activityStore) return;
            try
            {
                if (await activityStore.TrySetScheduledJobRunStateAsync(
                        job.Id, _leaseOwnerId, fenceToken, state, cycleCts.Token))
                    return;
            }
            catch
            {
                cycleCts.Cancel();
                throw;
            }
            cycleCts.Cancel();
            throw new OperationCanceledException("The scheduled job execution lease is no longer current.", cycleCts.Token);
        }

        private async Task PersistAttemptEvidenceAsync(JobDefinition job, long historyId, string status,
            ScriptExecutionResult result, string? sessionId, string currentHash, bool? hashMatched)
        {
            if (historyId <= 0) return;

            async Task Persist(string evidence, Func<Task> operation)
            {
                try
                {
                    await operation();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "Failed to persist {Evidence} for job {JobName}, history {HistoryId}; execution outcome remains {Status}.",
                        evidence, job.Name, historyId, status);
                }
            }

            // The completion comes last: a caller that sees a finished run reads its details at once (#493).
            await Persist("column metrics", () => _store.SaveJobColumnMetricsAsync(historyId, result.DataQualityColumnMetrics ?? []));
            await Persist("target write metrics", () => _store.SaveJobTargetWriteMetricsAsync(historyId, result.TargetWriteMetrics ?? []));
            await Persist("quality failures", () => _store.SaveJobDataQualityFailuresAsync(historyId, result.DataQualityRuleFailures ?? []));
            await Persist("statement metrics", () => _store.SaveJobStatementMetricsAsync(historyId, result.StatementMetrics ?? []));
            await Persist("resume metadata", () => PersistResumeMetadataAsync(historyId, sessionId));
            await Persist("completion history", () => _store.LogJobEndAsync(historyId, status,
                SecretRedactor.Redact(result.ErrorMessage), rowsProcessed: result.RowsProcessed,
                peakMemoryBytes: result.PeakMemoryBytes, cpuTimeSeconds: result.CpuTimeSeconds,
                scriptHashAtRunTime: currentHash, hashMatched: hashMatched,
                rowsQuarantined: result.RowsQuarantined, rowsWarned: result.RowsWarned,
                dataQualityFailures: result.DataQualityFailures, rowsValidated: result.RowsValidated));
        }

        private async Task PersistResumeMetadataAsync(long historyId, string? sessionId)
        {
            if (historyId <= 0 || string.IsNullOrWhiteSpace(sessionId)) return;
            var state = await _sessionManager.LoadSession(sessionId);
            if (state is null || !TryReadCheckpointLabel(state, out var checkpointLabel)) return;
            await _store.UpdateJobResumeMetadataAsync(historyId, sessionId, checkpointLabel);
        }

        private static bool TryReadCheckpointLabel(SessionState state, out string checkpointLabel)
        {
            checkpointLabel = string.Empty;
            if (!state.GlobalVariables.TryGetValue("@_LAST_CHECKPOINT_LABEL", out var value)) return false;
            checkpointLabel = value?.ToString()?.Trim() ?? string.Empty;
            return checkpointLabel.Length > 0;
        }

        private static bool IsResumeFailureStatus(string status) =>
            status.Equals("FAILURE", StringComparison.OrdinalIgnoreCase)
            || status.Equals("FAILED", StringComparison.OrdinalIgnoreCase)
            || status.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase);

        private async Task QuarantineIfRepeatedlyFailingAsync(JobDefinition job)
        {
            var threshold = _configuration.GetValue<int>("Scheduler:QuarantineFailureThreshold", 5);
            if (threshold <= 0)
                return;

            IReadOnlyList<JobHistoryEntry> recent;
            try
            {
                recent = (await _store.GetHistoryAsync(job.Id, threshold)).ToList();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Job {JobName}: failed to evaluate quarantine policy.", job.Name);
                return;
            }

            if (recent.Count < threshold
                || recent.Any(entry => !IsFailureStatus(entry.Status)))
                return;

            var reason = $"Job quarantined after {threshold} consecutive failures.";
            try
            {
                // From the stored job, not the snapshot this run started with: writing the snapshot back
                // reverted any edit made while the job ran, and its stale last-run time with it. A job
                // changed between the read and the write is left for the next failing run to judge.
                var current = await _store.GetJobByIdAsync(job.Id);
                if (current is null || !current.IsEnabled
                    || !await _store.TrySaveJobAsync(current with { IsEnabled = false, NextRun = null }, current.Version))
                    return;
                var quarantineId = await _store.LogJobStartAsync(job.Id);
                await _store.LogJobEndAsync(quarantineId, "QUARANTINED", reason);
                _logger.LogError("Job {JobName}: {Reason}", job.Name, reason);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Job {JobName}: failed to quarantine repeatedly failing job.", job.Name);
            }
        }

        private static bool IsFailureStatus(string status) =>
            status.Equals("FAILURE", StringComparison.OrdinalIgnoreCase)
            || status.Equals("FAILED", StringComparison.OrdinalIgnoreCase);

        private Task StartLeaseHeartbeat(JobId jobId, string jobName, TimeSpan leaseDuration, CancellationTokenSource cycleCts)
        {
            var interval = TimeSpan.FromSeconds(Math.Max(5, leaseDuration.TotalSeconds / 3));
            return Task.Run(async () =>
            {
                while (!cycleCts.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(interval, cycleCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    try
                    {
                        if (!await _store.TryRenewJobLeaseAsync(jobId, _leaseOwnerId, leaseDuration))
                        {
                            _logger.LogWarning(
                                "Job {JobName}: execution lease was lost (expired and reclaimed) — cancelling this run to avoid a duplicate execution.",
                                jobName);
                            cycleCts.Cancel();
                            return;
                        }
                    }
                    catch (Exception ex)
                    {
                        // A transient store failure must not kill a healthy run; at worst the lease
                        // lapses, which degrades to the pre-lease at-least-once behavior.
                        _logger.LogWarning(ex, "Job {JobName}: lease renewal failed transiently.", jobName);
                    }
                }
            }, CancellationToken.None);
        }

        // Scheduling is deliberately local wall-clock: AtTime means "at HH:mm on this machine"
        // and stored LastRun/NextRun values are local. Because the next run is always computed
        // forward from 'now' after a fire, a DST fall-back hour cannot double-run a job; a
        // spring-forward NextRun inside the skipped hour fires when the clock jumps past it.
        // Do not switch this to UTC piecemeal — persisted rows would be reinterpreted at upgrade.
        private DateTime CalculateNextRun(JobDefinition job)
        {
            // A manual-only job stays manual after a run; the interval must not re-arm it.
            if (job.NextRun >= ManualOnlyNextRun) return ManualOnlyNextRun;
            var now = DateTime.Now;
            var interval = job.Interval;
            var unit = job.Unit.ToUpper();

            DateTime next = now;
            switch (unit)
            {
                case "SECOND": next = now.AddSeconds(interval); break;
                case "MINUTE": next = now.AddMinutes(interval); break;
                case "HOUR": next = now.AddHours(interval); break;
                case "DAY": next = now.AddDays(interval); break;
                case "WEEK": next = now.AddDays(interval * 7); break;
                case "MONTH": next = now.AddMonths(interval); break;
                default: next = now.AddHours(1); break;
            }

            if (!string.IsNullOrEmpty(job.AtTime) && TimeSpan.TryParse(job.AtTime, out var atTime))
            {
                if (unit == "DAY")
                {
                    next = next.Date.Add(atTime);
                    if (next <= now) next = next.AddDays(1);
                }
            }

            return next;
        }

        /// <summary>
        /// Advances a cron-scheduled job's links after a run and returns the earliest next occurrence
        /// across them, or <c>null</c> when the job has no links (leaving the legacy interval path to
        /// answer instead).
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every link that was due is marked as having fired, not just the earliest one. One run
        /// satisfies all of them — that is what coalescing means — so leaving the others due would
        /// re-fire the job on the very next tick.
        /// </para>
        /// <para>
        /// The value returned is written to <c>Jobs.NextRun</c>, which for a cron-scheduled job is a
        /// derived display value: the links are the schedule of record.
        /// </para>
        /// </remarks>
        internal async Task<DateTime?> AdvanceScheduleLinksAsync(JobDefinition job, DateTime ranAtUtc)
        {
            if (_store is not IJobCatalogStore catalog) return null;

            IReadOnlyList<JobScheduleLink> links;
            try
            {
                links = await catalog.GetJobSchedulesAsync(job.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Job {JobName}: could not read schedule links to advance them.", job.Name);
                return null;
            }

            if (links.Count == 0) return null;

            DateTime? earliest = null;
            foreach (var link in links)
            {
                var schedule = await catalog.GetScheduleByIdAsync(link.ScheduleId);
                if (schedule is null)
                {
                    _logger.LogWarning(
                        "Job {JobName}: schedule '{Schedule}' is attached but no longer exists — the link is dead " +
                        "and the job will not run on it.", job.Name, link.ScheduleName);
                    continue;
                }

                DateTime? next;
                try
                {
                    next = CronSchedule.GetNextOccurrence(schedule.Cron, schedule.TimeZone, new DateTimeOffset(ranAtUtc, TimeSpan.Zero));
                }
                catch (ArgumentException ex)
                {
                    // Stored expressions are validated on write, so this means the row was edited out
                    // of band. Report it and leave the link alone rather than arming it with a guess.
                    _logger.LogError(ex, "Job {JobName}: schedule '{Schedule}' has an unusable cron expression.",
                        job.Name, link.ScheduleName);
                    continue;
                }

                if (next is null)
                    _logger.LogWarning(
                        "Job {JobName}: schedule '{Schedule}' ('{Cron}') has no further occurrence; the link is now " +
                        "dormant.", job.Name, link.ScheduleName, schedule.Cron);

                var wasDue = link.NextRun is not null && link.NextRun <= ranAtUtc;
                DateTime? armed;
                if (wasDue)
                {
                    await catalog.UpdateJobScheduleRunAsync(link.JobId, link.ScheduleId, ranAtUtc, next);
                    armed = next;
                }
                else if (link.NextRun is null)
                {
                    // Not due — it had nothing armed at all. Arm it without claiming it ran.
                    await catalog.ArmJobScheduleAsync(link.JobId, link.ScheduleId, next);
                    armed = next;
                }
                else
                {
                    // Not due and already armed: this run came from a sibling link, so leave it be.
                    armed = link.NextRun;
                }

                // A disabled schedule cannot make the job due, so it must not contribute to the
                // next-run figure an operator reads — but its link is still advanced above, so
                // re-enabling it takes effect immediately rather than after one wasted cycle.
                if (!schedule.IsEnabled) continue;

                if (armed is not null && (earliest is null || armed < earliest))
                    earliest = armed;
            }

            return earliest;
        }

        private static (IReadOnlyDictionary<string, string>? Options, int SlotWeight) ReadJobSchedulingHints(string? options)
        {
            if (string.IsNullOrWhiteSpace(options)) return (null, 0);
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(options);
                if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return (null, 0);
                Dictionary<string, string>? parsedOptions = null;
                int slotWeight = 0;
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if ((property.Name.Equals("WorkloadClass", StringComparison.OrdinalIgnoreCase)
                         || property.Name.Equals("WORKLOAD_CLASS", StringComparison.OrdinalIgnoreCase)
                         || property.Name.Equals("Priority", StringComparison.OrdinalIgnoreCase))
                        && property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var val = property.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            parsedOptions ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            parsedOptions[property.Name] = val;
                        }
                    }
                    else if ((property.Name.Equals("SlotWeight", StringComparison.OrdinalIgnoreCase)
                              || property.Name.Equals("SLOT_WEIGHT", StringComparison.OrdinalIgnoreCase))
                             && property.Value.ValueKind == System.Text.Json.JsonValueKind.Number
                             && property.Value.TryGetInt32(out var weight)
                             && weight > 0)
                    {
                        slotWeight = weight;
                    }
                }
                return (parsedOptions, slotWeight);
            }
            catch (System.Text.Json.JsonException)
            {
                return (null, 0);
            }
        }

        internal static int? ReadJobTimeoutSeconds(string? options)
        {
            if (string.IsNullOrWhiteSpace(options)) return null;
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(options);
                if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!property.Name.Equals("TimeoutSeconds", StringComparison.OrdinalIgnoreCase)) continue;
                    if (property.Value.ValueKind == System.Text.Json.JsonValueKind.Number
                        && property.Value.TryGetInt32(out var numeric) && numeric > 0)
                        return numeric;
                    if (property.Value.ValueKind == System.Text.Json.JsonValueKind.String
                        && int.TryParse(property.Value.GetString(), out var parsed) && parsed > 0)
                        return parsed;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // Non-JSON free-form options omit per-job timeout override.
            }
            return null;
        }
    }
}
