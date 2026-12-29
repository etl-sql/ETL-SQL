using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Engine.Services;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Services;
using ETL_SQL.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Orchestration
{
    public class SchedulerServiceTests : IDisposable
    {
        private readonly string _throttleRoot = Path.Combine(
            Path.GetTempPath(), "etl-sql-tests", "scheduler-throttle", Guid.NewGuid().ToString("N"));

        /// <summary>
        /// Builds a SchedulerService with mocked dependencies.
        /// The service provider is wired so CreateScope() returns a scope containing the given executor.
        /// </summary>
        private (SchedulerService service, Mock<IJobHistoryStore> store, Mock<IScriptExecutor> executor)
            Build(
                IEnumerable<JobDefinition> jobs,
                ScriptExecutionResult result,
                INodeCapacityMonitor? capacityMonitor = null,
                Dictionary<string, string?>? config = null,
                Mock<ISandboxScheduledJobExecutor>? sandboxExecutor = null,
                Mock<ITenantMeteringLedger>? meteringLedger = null,
                Mock<ISessionStateManager>? sessionManager = null,
                TenantMeteringDelivery? meteringDelivery = null)
        {
            capacityMonitor ??= new FixedCapacityMonitor(isOverloaded: false);
            var mockStore = new Mock<IJobHistoryStore>();
            // The job is still due when the scheduler re-reads it under the lease (RG10).
            mockStore.Setup(s => s.GetJobByIdAsync(It.IsAny<JobId>()))
                .ReturnsAsync((JobId id) => new JobDefinition("due", "SELECT 1;", 1, "HOUR", null, null, null, true));
            mockStore.Setup(s => s.InitializeAsync()).Returns(Task.CompletedTask);
            mockStore.Setup(s => s.GetActiveJobsAsync()).ReturnsAsync(jobs);
            mockStore.Setup(s => s.GetHistoryAsync(It.IsAny<JobId>(), It.IsAny<int>()))
                .ReturnsAsync(Array.Empty<JobHistoryEntry>());
            mockStore.Setup(s => s.LogJobStartAsync(It.IsAny<JobId>())).ReturnsAsync(1L);
            mockStore.Setup(s => s.TryAcquireJobLeaseAsync(It.IsAny<JobId>(), It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(true);
            mockStore.Setup(s => s.AcquireJobLeaseAsync(It.IsAny<JobId>(), It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(1L);
            mockStore.Setup(s => s.TryUpdateJobLastRunFencedAsync(It.IsAny<JobId>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<long>())).ReturnsAsync(true);
            mockStore.Setup(s => s.TryRenewJobLeaseAsync(It.IsAny<JobId>(), It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(true);
            mockStore.Setup(s => s.ReleaseJobLeaseAsync(It.IsAny<JobId>(), It.IsAny<string>())).Returns(Task.CompletedTask);
            mockStore.Setup(s => s.LogJobEndAsync(It.IsAny<long>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<double>(), It.IsAny<string?>(), It.IsAny<bool?>())).Returns(Task.CompletedTask);
            mockStore.Setup(s => s.SaveTenantUsageAsync(It.IsAny<TenantUsageRecord>()))
                .Returns(Task.CompletedTask);
            mockStore.Setup(s => s.UpdateJobLastRunAsync(It.IsAny<JobId>(), It.IsAny<DateTime>(),
                It.IsAny<DateTime?>())).Returns(Task.CompletedTask);

            var mockExecutor = new Mock<IScriptExecutor>();
            mockExecutor.Setup(e => e.ExecuteTextAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<long>()))
                        .ReturnsAsync(result);

            return (BuildService(mockStore, mockExecutor, capacityMonitor, config,
                sessionManager: sessionManager, sandboxExecutor: sandboxExecutor,
                meteringLedger: meteringLedger, meteringDelivery: meteringDelivery), mockStore, mockExecutor);
        }

        private SchedulerService BuildService(
            Mock<IJobHistoryStore> mockStore,
            Mock<IScriptExecutor> mockExecutor,
            INodeCapacityMonitor? capacityMonitor = null,
            Dictionary<string, string?>? config = null,
            Mock<ISessionStateManager>? sessionManager = null,
            Mock<ISandboxScheduledJobExecutor>? sandboxExecutor = null,
            Mock<ITenantMeteringLedger>? meteringLedger = null,
            IScheduledToolPrincipalLookup? toolPrincipalLookup = null,
            ISandboxScheduledJobExecutor? sandboxExecutorInstance = null,
            ITenantMeteringLedger? meteringLedgerInstance = null,
            TenantMeteringDelivery? meteringDelivery = null)
        {
            capacityMonitor ??= new FixedCapacityMonitor(isOverloaded: false);
            // IServiceProvider.CreateScope() is an extension that calls
            // GetRequiredService<IServiceScopeFactory>().CreateScope()
            var mockScopeServiceProvider = new Mock<IServiceProvider>();
            mockScopeServiceProvider.Setup(p => p.GetService(typeof(IScriptExecutor)))
                                    .Returns(mockExecutor.Object);
            mockScopeServiceProvider.Setup(p => p.GetService(typeof(ISandboxScheduledJobExecutor)))
                                    .Returns(sandboxExecutorInstance ?? sandboxExecutor?.Object);

            var mockScope = new Mock<IServiceScope>();
            mockScope.Setup(s => s.ServiceProvider).Returns(mockScopeServiceProvider.Object);

            var mockScopeFactory = new Mock<IServiceScopeFactory>();
            mockScopeFactory.Setup(f => f.CreateScope()).Returns(mockScope.Object);

            var mockServiceProvider = new Mock<IServiceProvider>();
            mockServiceProvider.Setup(p => p.GetService(typeof(IServiceScopeFactory)))
                               .Returns(mockScopeFactory.Object);

            Directory.CreateDirectory(_throttleRoot);
            var effectiveConfig = config is null
                ? new Dictionary<string, string?>()
                : new Dictionary<string, string?>(config);
            effectiveConfig.TryAdd(
                "Orchestrator:DatabasePath",
                Path.Combine(_throttleRoot, $"throttle-{Guid.NewGuid():N}.db"));
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(effectiveConfig)
                .Build();
            var throttleOptions = Options.Create(new JobThrottleOptions { MaxConcurrentJobs = 4 });
            var throttle = new JobThrottle(
                throttleOptions,
                new Mock<ILogger<JobThrottle>>().Object,
                configuration);

            sessionManager ??= new Mock<ISessionStateManager>();

            return new SchedulerService(
                mockServiceProvider.Object,
                mockStore.Object,
                new Mock<ILogger<SchedulerService>>().Object,
                throttle,
                configuration,
                sessionManager.Object,
                capacityMonitor,
                meteringLedgerInstance ?? meteringLedger?.Object,
                toolPrincipalLookup: toolPrincipalLookup,
                meteringDelivery: meteringDelivery);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_throttleRoot))
                    Directory.Delete(_throttleRoot, recursive: true);
            }
            catch
            {
                // SQLite can finish releasing a pooled handle just after a scheduler stops. The
                // per-test directory still prevents cross-test state even if best-effort cleanup
                // has to leave this one temporary artifact for the OS temp sweeper.
            }
        }

        // Scheduler execution is asynchronous; poll for the expected mock interaction instead of a
        // fixed sleep so these tests are not flaky on slow/loaded CI runners (a 500 ms Task.Delay
        // could elapse before the scheduler's first loop executed the job). Returns as soon as the
        // condition holds; a genuinely-never-executed job still fails the subsequent Verify.
        private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
        {
            await LoadAwareWait.UntilAsync(
                "scheduler mock invocation condition",
                _ => Task.FromResult(condition()),
                observed => observed,
                TimeSpan.FromMilliseconds(timeoutMs),
                TimeSpan.FromMilliseconds(20),
                observed => $"condition={observed}");
        }

        private static bool Invoked<T>(Mock<T> mock, string method) where T : class
            => mock.Invocations.Any(i => i.Method.Name == method);

        // A negative check ("nothing ran") is only meaningful once the scheduler has looked. The
        // loop queues every due job before it sleeps, so a second poll proves one whole tick ran,
        // and Stop then waits for anything that tick queued.
        private static Task WaitForSecondPollAsync(Mock<IJobHistoryStore> store) =>
            WaitUntilAsync(() => store.Invocations.Count(i => i.Method.Name == nameof(IJobHistoryStore.GetActiveJobsAsync)) >= 2);

        private static string? Tag(Activity activity, string key)
        {
            var value = activity.TagObjects.FirstOrDefault(t => t.Key == key).Value;
            return value?.ToString();
        }

        private static Dictionary<string, object?> ToDictionary(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var result = new Dictionary<string, object?>();
            foreach (var tag in tags)
                result[tag.Key] = tag.Value;
            return result;
        }

        private static bool HasTag(Dictionary<string, object?> tags, string key, object value) =>
            tags.TryGetValue(key, out var actual) && Equals(actual, value);

        [Theory]
        [InlineData("scheduled")]
        [InlineData("manual")]
        [InlineData("resume")]
        public async Task StopAsync_WaitsForJobWritesAfterExecution(string trigger)
        {
            var job = new JobDefinition("ShutdownJob", "SET PERSIST ON; resume_here: SELECT 1;",
                1, "HOUR", null, null, null, Id: JobId.New());
            var sessions = new Mock<ISessionStateManager>();
            sessions.Setup(s => s.LoadSession("shutdown-session")).ReturnsAsync(new SessionState
            {
                SessionId = "shutdown-session",
                GlobalVariables = new Dictionary<string, object?>
                {
                    ["@_LAST_CHECKPOINT_LABEL"] = "resume_here"
                }
            });
            var (service, store, executor) = Build([job], new ScriptExecutionResult(true, 1),
                sessionManager: sessions);
            store.Setup(s => s.GetJobByIdAsync(job.Id)).ReturnsAsync(job);
            store.Setup(s => s.GetHistoryEntryAsync(42)).ReturnsAsync(new JobHistoryEntry(
                42, job.Name, DateTime.Now.AddMinutes(-1), DateTime.Now, "FAILURE", "boom",
                SessionId: "shutdown-session", CheckpointLabel: "resume_here", JobId: job.Id));
            executor.Setup(e => e.ResumeTextAsync(job.Script, "shutdown-session",
                    It.IsAny<CancellationToken>(), job.Name, It.IsAny<long>(), null))
                .ReturnsAsync(new ScriptExecutionResult(true, 1));

            var writeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finalRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.Setup(s => s.TryUpdateJobLastRunFencedAsync(job.Id,
                    It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<long>()))
                .Returns(async () =>
                {
                    writeEntered.TrySetResult();
                    await releaseWrite.Task;
                    return true;
                });
            store.Setup(s => s.GetHistoryAsync(job.Id, It.IsAny<int>())).Returns(() =>
            {
                finalRead.TrySetResult();
                return Task.FromResult<IEnumerable<JobHistoryEntry>>(Array.Empty<JobHistoryEntry>());
            });

            try
            {
                if (trigger == "scheduled")
                    service.Start();
                else if (trigger == "manual")
                    Assert.Equal(ManualTriggerResult.Accepted,
                        await service.TriggerJobWithOverridesAsync(job.Id, null));
                else
                    Assert.Equal(ResumeTriggerStatus.Accepted, (await service.ResumeJobAsync(42)).Status);

                await writeEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var stopping = service.StopAsync();
                Assert.False(stopping.IsCompleted);
                Assert.False(finalRead.Task.IsCompleted);
                releaseWrite.TrySetResult();
                await stopping.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(finalRead.Task.IsCompleted);
                Assert.Equal(0, service.GetMetrics().ActiveJobs);
            }
            finally
            {
                releaseWrite.TrySetResult();
                await finalRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await service.StopAsync();
            }
        }

        [Fact]
        public void SchedulerObservability_PublishesOutboxPendingGauge()
        {
            // The gauge has no field of its own; the Meter must still publish it and call it.
            var observed = new List<long>();
            Assert.NotNull(SchedulerObservability.Meter); // loads the class, as the scheduler does
            using var meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == SchedulerObservability.MeterName
                        && instrument.Name == "etlsql.orchestrator.metering.outbox_pending")
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            meterListener.SetMeasurementEventCallback<long>((_, value, _, _) => observed.Add(value));
            meterListener.Start();

            meterListener.RecordObservableInstruments();

            Assert.Single(observed);
        }

        [Fact]
        public void SchedulerObservability_EmitsScheduledJobSpanAndMetrics()
        {
            var stoppedActivities = new List<Activity>();
            using var activityListener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == SchedulerObservability.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity => stoppedActivities.Add(activity)
            };
            ActivitySource.AddActivityListener(activityListener);

            var measurements = new List<(string Name, double Value, Dictionary<string, object?> Tags)>();
            using var meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == SchedulerObservability.MeterName)
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
                measurements.Add((instrument.Name, value, ToDictionary(tags))));
            meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
                measurements.Add((instrument.Name, value, ToDictionary(tags))));
            meterListener.Start();

            var activity = SchedulerObservability.StartScheduledJobActivity(99, "sha256:abc123", attempt: 2);
            SchedulerObservability.CompleteScheduledJobActivity(
                activity,
                "SUCCESS",
                durationMs: 50,
                rowsProcessed: 77,
                peakMemoryBytes: 4096,
                cpuTimeSeconds: 0.75,
                queueWaitMs: 15,
                attempt: 2);
            activity?.Dispose();

            var span = Assert.Single(stoppedActivities);
            Assert.Equal("orchestrator.scheduled_job", span.OperationName);
            Assert.Equal("99", Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.JobId));
            Assert.Equal("sha256:abc123", Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.ScriptHash));
            Assert.Equal("SUCCESS", Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.Status));
            Assert.Equal("2", Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.JobAttempt));
            Assert.Equal("15", Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.QueueWaitMs));
            Assert.Contains(measurements, m => m.Name == "etlsql.orchestrator.scheduled_job.completed"
                && HasTag(m.Tags, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.Node, Environment.MachineName)
                && HasTag(m.Tags, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.Component, "orchestrator")
                && HasTag(m.Tags, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.Status, "SUCCESS")
                && HasTag(m.Tags, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.WorkloadKind, "scheduled"));
            Assert.Contains(measurements, m => m.Name == "etlsql.orchestrator.scheduled_job.rows_processed" && m.Value == 77);
            Assert.Contains(measurements, m => m.Name == "etlsql.orchestrator.scheduled_job.queue_wait_ms" && m.Value == 15);
            Assert.Contains(measurements, m => m.Name == "etlsql.orchestrator.scheduled_job.attempts" && m.Value == 2);
            Assert.DoesNotContain(measurements, m => m.Tags.ContainsKey(ETL_SQL.Core.Observability.ObservabilityConventions.Tags.JobId));
            Assert.DoesNotContain(measurements, m => m.Tags.ContainsKey(ETL_SQL.Core.Observability.ObservabilityConventions.Tags.ScriptHash));
        }

        [Fact]
        public void PolicyRefreshObservability_EmitsPolicyTraceAndLowCardinalityMetrics()
        {
            var stoppedActivities = new List<Activity>();
            using var activityListener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == PolicyRefreshObservability.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity => stoppedActivities.Add(activity)
            };
            ActivitySource.AddActivityListener(activityListener);

            var measurements = new List<(string Name, double Value, Dictionary<string, object?> Tags)>();
            using var meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == PolicyRefreshObservability.MeterName)
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
                measurements.Add((instrument.Name, value, ToDictionary(tags))));
            meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
                measurements.Add((instrument.Name, value, ToDictionary(tags))));
            meterListener.Start();

            var policy = new ETL_SQL.Core.Governance.EffectiveEnterprisePolicy(
                IsEnrolled: true,
                IsAvailable: true,
                Status: "Live",
                PolicyVersion: "v-refresh",
                Source: "test",
                IssuedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-1),
                ExpiresAtUtc: DateTimeOffset.UtcNow.AddHours(1),
                LoadedAtUtc: DateTimeOffset.UtcNow,
                Document: new ETL_SQL.Core.Governance.OrganizationPolicyDocument(),
                ConfigurationValues: new Dictionary<string, string?>());

            var activity = PolicyRefreshObservability.StartRefreshActivity();
            PolicyRefreshObservability.CompleteRefreshActivity(activity, policy, "success", durationMs: 10);
            activity?.Dispose();

            var span = Assert.Single(stoppedActivities);
            Assert.Equal("orchestrator.policy_refresh", span.OperationName);
            Assert.Equal("success", Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.Status));
            Assert.Equal("v-refresh", Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.PolicyVersion));
            Assert.False(string.IsNullOrWhiteSpace(Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.PolicyHash)));
            Assert.Contains(measurements, m => m.Name == "etlsql.orchestrator.policy_refresh.completed"
                && HasTag(m.Tags, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.Node, Environment.MachineName)
                && HasTag(m.Tags, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.Component, "orchestrator")
                && HasTag(m.Tags, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.Status, "success")
                && HasTag(m.Tags, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.WorkloadKind, "policy-refresh"));
            Assert.DoesNotContain(measurements, m => m.Tags.ContainsKey(ETL_SQL.Core.Observability.ObservabilityConventions.Tags.PolicyVersion));
            Assert.DoesNotContain(measurements, m => m.Tags.ContainsKey(ETL_SQL.Core.Observability.ObservabilityConventions.Tags.PolicyHash));
        }

        [Fact]
        public void EngineExecutionObservability_EmitsEngineSpanAndLowCardinalityMetrics()
        {
            var stoppedActivities = new List<Activity>();
            using var activityListener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == EngineExecutionObservability.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity => stoppedActivities.Add(activity)
            };
            ActivitySource.AddActivityListener(activityListener);

            var measurements = new List<(string Name, double Value, Dictionary<string, object?> Tags)>();
            using var meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == EngineExecutionObservability.MeterName)
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
                measurements.Add((instrument.Name, value, ToDictionary(tags))));
            meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
                measurements.Add((instrument.Name, value, ToDictionary(tags))));
            meterListener.Start();

            var activity = EngineExecutionObservability.StartExecutionActivity("sha256:engine", "job-a", "corr-engine-1");
            EngineExecutionObservability.CompleteExecutionActivity(
                activity,
                "success",
                "job",
                durationMs: 100,
                rowsProcessed: 12,
                peakMemoryBytes: 2048,
                cpuTimeSeconds: 0.5,
                spillBytes: 4096,
                spillReadBytes: 1024);
            activity?.Dispose();

            var span = Assert.Single(stoppedActivities);
            Assert.Equal("engine.execution", span.OperationName);
            Assert.Equal("sha256:engine", Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.ScriptHash));
            Assert.Equal("job-a", Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.JobId));
            Assert.Equal("corr-engine-1", Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.CorrelationId));
            Assert.Equal("4096", Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.SpillBytes));
            Assert.Contains(measurements, m => m.Name == "etlsql.engine.execution.completed"
                && HasTag(m.Tags, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.Node, Environment.MachineName)
                && HasTag(m.Tags, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.Component, "engine")
                && HasTag(m.Tags, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.Status, "success")
                && HasTag(m.Tags, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.WorkloadKind, "job"));
            Assert.Contains(measurements, m => m.Name == "etlsql.engine.execution.spill_bytes" && m.Value == 4096);
            Assert.DoesNotContain(measurements, m => m.Tags.ContainsKey(ETL_SQL.Core.Observability.ObservabilityConventions.Tags.ScriptHash));
            Assert.DoesNotContain(measurements, m => m.Tags.ContainsKey(ETL_SQL.Core.Observability.ObservabilityConventions.Tags.JobId));
            Assert.DoesNotContain(measurements, m => m.Tags.ContainsKey(ETL_SQL.Core.Observability.ObservabilityConventions.Tags.CorrelationId));
        }

        [Fact]
        public void EngineExecutionObservability_AllowsHashlessSpanWhenTracingContextHasNoScriptHash()
        {
            var stoppedActivities = new List<Activity>();
            using var activityListener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == EngineExecutionObservability.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity => stoppedActivities.Add(activity)
            };
            ActivitySource.AddActivityListener(activityListener);

            var measurements = new List<(string Name, double Value, Dictionary<string, object?> Tags)>();
            using var meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == EngineExecutionObservability.MeterName)
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
                measurements.Add((instrument.Name, value, ToDictionary(tags))));
            meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
                measurements.Add((instrument.Name, value, ToDictionary(tags))));
            meterListener.Start();

            var activity = EngineExecutionObservability.StartExecutionActivity(null, null);
            EngineExecutionObservability.CompleteExecutionActivity(
                activity,
                "success",
                "script",
                durationMs: 1,
                rowsProcessed: 0,
                peakMemoryBytes: 0,
                cpuTimeSeconds: 0,
                spillBytes: 0,
                spillReadBytes: 0);
            activity?.Dispose();

            var span = Assert.Single(stoppedActivities);
            Assert.Equal("engine.execution", span.OperationName);
            Assert.Null(Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.ScriptHash));
            Assert.Null(Tag(span, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.JobId));
            Assert.Contains(measurements, m => m.Name == "etlsql.engine.execution.completed"
                && HasTag(m.Tags, ETL_SQL.Core.Observability.ObservabilityConventions.Tags.WorkloadKind, "script"));
            Assert.DoesNotContain(measurements, m => m.Tags.ContainsKey(ETL_SQL.Core.Observability.ObservabilityConventions.Tags.ScriptHash));
            Assert.DoesNotContain(measurements, m => m.Tags.ContainsKey(ETL_SQL.Core.Observability.ObservabilityConventions.Tags.JobId));
        }

        [Fact]
        public async Task Job_WithNullNextRun_IsExecuted()
        {
            var jobs = new[] { new JobDefinition("TestJob", "SELECT 1;", 1, "HOUR", null, null, null) };
            var (service, _, executor) = Build(jobs, new ScriptExecutionResult(true, 5));

            service.Start();
            await WaitUntilAsync(() => Invoked(executor, nameof(IScriptExecutor.ExecuteTextAsync)));
            service.Stop();

            executor.Verify(e => e.ExecuteTextAsync("SELECT 1;", It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<long>()), Times.AtLeastOnce());
        }

        [Fact]
        public async Task Job_WithPastNextRun_IsExecuted()
        {
            var pastDate = DateTime.Now.AddHours(-1);
            var jobs = new[] { new JobDefinition("OldJob", "PRINT 'hi';", 1, "DAY", null, null, pastDate) };
            var (service, _, executor) = Build(jobs, new ScriptExecutionResult(true, 0));

            service.Start();
            await WaitUntilAsync(() => Invoked(executor, nameof(IScriptExecutor.ExecuteTextAsync)));
            service.Stop();

            executor.Verify(e => e.ExecuteTextAsync("PRINT 'hi';", It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<long>()), Times.AtLeastOnce());
        }

        [Fact]
        public async Task Job_WithFutureNextRun_IsNotExecuted()
        {
            var futureDate = DateTime.Now.AddHours(1);
            var jobs = new[] { new JobDefinition("FutureJob", "SELECT 2;", 1, "HOUR", null, null, futureDate) };
            var (service, store, executor) = Build(jobs, new ScriptExecutionResult(true, 0),
                config: new Dictionary<string, string?> { ["Scheduler:SleepIntervalSeconds"] = "1" });

            service.Start();
            await WaitForSecondPollAsync(store);
            service.Stop();

            executor.Verify(e => e.ExecuteTextAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<long>()), Times.Never());
        }

        [Fact]
        public async Task SuccessfulJob_LogsSuccessToHistory()
        {
            var jobs = new[] { new JobDefinition("LogJob", "SELECT 1;", 1, "HOUR", null, null, null) };
            var (service, store, _) = Build(jobs, new ScriptExecutionResult(true, 42));

            service.Start();
            await WaitUntilAsync(() => Invoked(store, nameof(IJobHistoryStore.LogJobEndAsync)));
            service.Stop();

            store.Verify(s => s.LogJobStartAsync(It.IsAny<JobId>()), Times.AtLeastOnce());
            store.Verify(s => s.LogJobEndAsync(1L, "SUCCESS", null, 42, It.IsAny<long>(), It.IsAny<double>(), It.IsAny<string?>(), It.IsAny<bool?>()), Times.AtLeastOnce());
        }

        [Fact]
        public async Task ConfiguredSandboxExecutorOwnsScheduledDispatch()
        {
            var job = new JobDefinition(
                "TenantJob", "PRINT 'isolated';", 1, "HOUR", null, null, null,
                TenantId: "tenant-a");
            var sandbox = new Mock<ISandboxScheduledJobExecutor>();
            sandbox.Setup(executor => executor.ExecuteAsync(
                    job, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), false,
                    It.IsAny<long>(), null, It.IsAny<CancellationToken>(), null))
                .ReturnsAsync(new ScriptExecutionResult(true, 3));
            var (service, _, processExecutor) = Build(
                [job], new ScriptExecutionResult(true, 0), sandboxExecutor: sandbox);

            service.Start();
            await WaitUntilAsync(() => Invoked(sandbox, nameof(ISandboxScheduledJobExecutor.ExecuteAsync)));
            service.Stop();

            sandbox.Verify(executor => executor.ExecuteAsync(
                job, It.IsAny<string>(), 1, It.IsAny<string>(), false,
                It.IsAny<long>(), null, It.IsAny<CancellationToken>(), null), Times.AtLeastOnce());
            processExecutor.Verify(executor => executor.ExecuteTextAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
                It.IsAny<string>(), It.IsAny<long>()), Times.Never());
        }

        [Fact]
        public async Task TenantBoundJob_WritesCountsOnlyUsageFromPersistedBinding()
        {
            var job = new JobDefinition(
                "TenantJob", "SELECT 1;", 1, "HOUR", null, null, null,
                TenantId: "tenant-alpha");
            var (service, store, _) = Build([job], new ScriptExecutionResult(
                true, 42, PeakMemoryBytes: 8192, CpuTimeSeconds: 1.5));

            service.Start();
            await WaitUntilAsync(() => Invoked(store, nameof(IJobHistoryStore.SaveTenantUsageAsync)));
            service.Stop();

            store.Verify(s => s.SaveTenantUsageAsync(It.Is<TenantUsageRecord>(usage =>
                usage.TenantId == "tenant-alpha" &&
                usage.JobHistoryId == 1 &&
                usage.WorkloadKind == nameof(JobTargetKind.Script) &&
                usage.Status == "SUCCESS" &&
                usage.RowsProcessed == 42 &&
                usage.PeakMemoryBytes == 8192 &&
                usage.CpuTimeSeconds == 1.5 &&
                usage.DurationMs >= 0)), Times.AtLeastOnce());
        }

        [Fact]
        public async Task SandboxedTenantJob_AppendsTypedSharedFleetMetering()
        {
            var job = new JobDefinition(
                "SharedMeteredJob", "SELECT 1;", 1, "HOUR", null, null, null,
                TenantId: "tenant-alpha");
            var metrics = new[]
            {
                new ETL_SQL.Core.Profiling.StatementMetricsPayload
                {
                    Statement = "SELECT ?;", SpilledBytes = 70, SpillReadBytes = 40
                }
            };
            var result = new ScriptExecutionResult(
                true, 42, PeakMemoryBytes: 8192, CpuTimeSeconds: 1.5,
                StatementMetrics: metrics);
            var sandbox = new Mock<ISandboxScheduledJobExecutor>();
            sandbox.Setup(executor => executor.ExecuteAsync(
                    job, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), false,
                    It.IsAny<long>(), null, It.IsAny<CancellationToken>(), null))
                .ReturnsAsync(result);
            var metering = new Mock<ITenantMeteringLedger>();
            metering.Setup(ledger => ledger.AppendAsync(
                    It.IsAny<ETL_SQL.Core.Multitenancy.TenantContext>(),
                    It.IsAny<TenantMeteringEvent>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var (service, _, _) = Build(
                [job], result, sandboxExecutor: sandbox, meteringLedger: metering);

            service.Start();
            await WaitUntilAsync(() => Invoked(metering, nameof(ITenantMeteringLedger.AppendAsync)));
            service.Stop();

            metering.Verify(ledger => ledger.AppendAsync(
                It.Is<ETL_SQL.Core.Multitenancy.TenantContext>(tenant =>
                    tenant.Tenant.Value == "tenant-alpha"),
                It.Is<TenantMeteringEvent>(usage =>
                    usage.SourceEventId == "history-1" &&
                    usage.Source == TenantMeteringSource.Scheduler &&
                    usage.Rows == 42 &&
                    usage.SandboxCpuMilliseconds == 1500 &&
                    usage.SandboxPeakMemoryBytes == 8192 &&
                    usage.SandboxIoReadBytes == 40 &&
                    usage.SandboxIoWriteBytes == 70 &&
                    usage.ConcurrencyUnits == 1),
                CancellationToken.None), Times.AtLeastOnce());
        }

        [Fact]
        public async Task SharedMeteringLedgerFailureCannotChangeSuccessfulOutcome()
        {
            var job = new JobDefinition(
                "SharedMeterFailure", "SELECT 1;", 1, "HOUR", null, null, null,
                TenantId: "tenant-alpha");
            var metering = new Mock<ITenantMeteringLedger>();
            metering.Setup(ledger => ledger.AppendAsync(
                    It.IsAny<ETL_SQL.Core.Multitenancy.TenantContext>(),
                    It.IsAny<TenantMeteringEvent>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("metering unavailable"));
            var (service, store, executor) = Build(
                [job], new ScriptExecutionResult(true, 5), meteringLedger: metering);

            service.Start();
            await WaitUntilAsync(() => Invoked(metering, nameof(ITenantMeteringLedger.AppendAsync)));
            service.Stop();

            executor.Verify(e => e.ExecuteTextAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
                It.IsAny<string>(), It.IsAny<long>()), Times.AtLeastOnce());
            store.Verify(s => s.LogJobEndAsync(
                1L, "SUCCESS", null, 5, It.IsAny<long>(), It.IsAny<double>(),
                It.IsAny<string?>(), It.IsAny<bool?>()), Times.AtLeastOnce());
        }

        [Fact]
        public async Task SharedMeteringLedgerOutage_IsOutboxedAndReplayedWithoutChangingTheOutcome()
        {
            var job = new JobDefinition(
                "SharedMeterOutage", "SELECT 1;", 1, "HOUR", null, null, null,
                TenantId: "tenant-alpha");
            var metering = new Mock<ITenantMeteringLedger>();
            metering.SetupSequence(ledger => ledger.AppendAsync(
                    It.IsAny<ETL_SQL.Core.Multitenancy.TenantContext>(),
                    It.IsAny<TenantMeteringEvent>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("metering unavailable"))
                .Returns(Task.CompletedTask);
            Directory.CreateDirectory(_throttleRoot);
            var outbox = new SqliteMeteringOutbox(Path.Combine(_throttleRoot, $"outbox-{Guid.NewGuid():N}.db"));
            var delivery = new TenantMeteringDelivery(
                metering.Object, hostTenant: null, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                outbox, new MeteringOutboxOptions { PollIntervalSeconds = 1 }, clock: null, jitter: () => 0);
            var (service, store, _) = Build(
                [job], new ScriptExecutionResult(true, 5), meteringLedger: metering, meteringDelivery: delivery);

            service.Start();
            await WaitUntilAsync(() => metering.Invocations.Count(i =>
                i.Method.Name == nameof(ITenantMeteringLedger.AppendAsync)) >= 2);
            service.Stop();

            store.Verify(s => s.LogJobEndAsync(
                1L, "SUCCESS", null, 5, It.IsAny<long>(), It.IsAny<double>(),
                It.IsAny<string?>(), It.IsAny<bool?>()), Times.Once());
            var replayed = metering.Invocations
                .Where(i => i.Method.Name == nameof(ITenantMeteringLedger.AppendAsync))
                .Select(i => (TenantMeteringEvent)i.Arguments[1])
                .ToList();
            Assert.Equal(["history-1", "history-1"], replayed.Select(e => e.SourceEventId));
            Assert.Equal(replayed[0], replayed[1]);
            Assert.Equal(0, await outbox.CountAsync());
        }

        [Fact]
        public async Task TenantAttemptWithoutAHistoryRow_IsMeteredUnderTheSandboxRunId()
        {
            var job = new JobDefinition(
                "NoHistoryRow", "SELECT 1;", 1, "HOUR", null, null, null,
                TenantId: "tenant-alpha");
            var runIds = new List<string>();
            var sandbox = new Mock<ISandboxScheduledJobExecutor>();
            sandbox.Setup(executor => executor.ExecuteAsync(
                    job, Capture.In(runIds), It.IsAny<int>(), It.IsAny<string>(), false,
                    It.IsAny<long>(), null, It.IsAny<CancellationToken>(), null))
                .ReturnsAsync(new ScriptExecutionResult(true, 3));
            var metering = new Mock<ITenantMeteringLedger>();
            metering.Setup(ledger => ledger.AppendAsync(
                    It.IsAny<ETL_SQL.Core.Multitenancy.TenantContext>(),
                    It.IsAny<TenantMeteringEvent>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var (service, store, _) = Build(
                [job], new ScriptExecutionResult(true, 0), sandboxExecutor: sandbox, meteringLedger: metering);
            store.Setup(s => s.LogJobStartAsync(It.IsAny<JobId>()))
                .ThrowsAsync(new IOException("history store unavailable"));

            service.Start();
            await WaitUntilAsync(() => Invoked(metering, nameof(ITenantMeteringLedger.AppendAsync)));
            service.Stop();

            var runId = Assert.Single(runIds);
            Assert.StartsWith("job-", runId, StringComparison.Ordinal);
            metering.Verify(ledger => ledger.AppendAsync(
                It.Is<ETL_SQL.Core.Multitenancy.TenantContext>(tenant => tenant.Tenant.Value == "tenant-alpha"),
                It.Is<TenantMeteringEvent>(usage => usage.SourceEventId == runId && usage.Rows == 3),
                CancellationToken.None), Times.Once());
            store.Verify(s => s.SaveTenantUsageAsync(It.IsAny<TenantUsageRecord>()), Times.Never());
        }

        [Fact]
        public async Task InterruptedTenantRun_IsMeteredAmbiguousUnderItsOwnIdentityWithoutInventedCounters()
        {
            var metering = new Mock<ITenantMeteringLedger>();
            metering.Setup(ledger => ledger.AppendAsync(
                    It.IsAny<ETL_SQL.Core.Multitenancy.TenantContext>(),
                    It.IsAny<TenantMeteringEvent>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var (service, store, _) = Build([], new ScriptExecutionResult(true, 0), meteringLedger: metering);
            // A previous process died mid-attempt: its rows were never completed.
            store.Setup(s => s.ReconcileStaleRunningAsync(It.IsAny<TimeSpan>())).ReturnsAsync(
            [
                new InterruptedJobRun(7, "tenant-alpha", JobTargetKind.Report),
                new InterruptedJobRun(8, "", JobTargetKind.Script),
                new InterruptedJobRun(9, "tenant-beta", null)
            ]);

            service.Start();
            await WaitUntilAsync(() => metering.Invocations.Count(i =>
                i.Method.Name == nameof(ITenantMeteringLedger.AppendAsync)) >= 2);
            service.Stop();

            var events = metering.Invocations
                .Where(i => i.Method.Name == nameof(ITenantMeteringLedger.AppendAsync))
                .Select(i => (Tenant: ((ETL_SQL.Core.Multitenancy.TenantContext)i.Arguments[0]).Tenant.Value,
                    Event: (TenantMeteringEvent)i.Arguments[1]))
                .ToList();
            Assert.Equal(
                ["tenant-alpha:history-7:Report", "tenant-beta:history-9:Other"],
                events.Select(e => $"{e.Tenant}:{e.Event.SourceEventId}:{e.Event.WorkloadClass}"));
            Assert.All(events, e =>
            {
                Assert.Equal(TenantMeteringStatus.Ambiguous, e.Event.Status);
                Assert.Equal(TenantMeteringSource.Scheduler, e.Event.Source);
                Assert.Equal(0, e.Event.Rows);
                Assert.Equal(0, e.Event.SandboxCpuMilliseconds);
                Assert.Equal(0, e.Event.SandboxPeakMemoryBytes);
                Assert.Equal(0, e.Event.SandboxIoReadBytes);
                Assert.Equal(0, e.Event.SandboxIoWriteBytes);
                Assert.Equal(0, e.Event.ConcurrencyUnits);
                Assert.Equal(0, e.Event.DurationMilliseconds);
            });
        }

        [Fact]
        public async Task InterruptedRunWhoseEventAlreadyLanded_KeepsTheRealEvent()
        {
            // The process died after the ledger accepted the attempt's event but before its history
            // row was completed. Recovery must not replace measured evidence with an Ambiguous guess.
            Directory.CreateDirectory(_throttleRoot);
            var ledger = new RelationalTenantMeteringLedger(new SqliteOrchestratorDialect(
                $"Data Source={Path.Combine(_throttleRoot, $"ledger-{Guid.NewGuid():N}.db")}"));
            var tenant = ETL_SQL.Core.Multitenancy.TenantContext.FromVerifiedCredential("tenant-alpha");
            await ledger.AppendAsync(tenant, new TenantMeteringEvent
            {
                SourceEventId = "history-7",
                Source = TenantMeteringSource.Scheduler,
                WorkloadClass = TenantWorkloadClass.Script,
                ConnectorClass = TenantConnectorClass.None,
                Status = TenantMeteringStatus.Succeeded,
                Rows = 42,
                ConcurrencyUnits = 1,
                RecordedAtUtc = DateTimeOffset.UtcNow
            });
            var service = BuildService(new Mock<IJobHistoryStore>(), new Mock<IScriptExecutor>(),
                meteringLedgerInstance: ledger);

            await service.MeterInterruptedRunsAsync(
                [new InterruptedJobRun(7, "tenant-alpha", JobTargetKind.Script),
                 new InterruptedJobRun(8, "tenant-alpha", JobTargetKind.Script)]);

            var recorded = (await ledger.ListAsync(tenant)).ToDictionary(r => r.Event.SourceEventId);
            Assert.Equal(2, recorded.Count);
            Assert.Equal(TenantMeteringStatus.Succeeded, recorded["history-7"].Event.Status);
            Assert.Equal(42, recorded["history-7"].Event.Rows);
            Assert.Equal(TenantMeteringStatus.Ambiguous, recorded["history-8"].Event.Status);
        }

        [Fact]
        public async Task LeaseLostMidAttempt_MetersThatAttemptAloneAndNeverItsSuccessor()
        {
            var job = new JobDefinition(
                "LeaseLostMidRun", "SELECT 1;", 1, "HOUR", null, null, null,
                TenantId: "tenant-alpha", MaxRetries: 0);
            var sandbox = new Mock<ISandboxScheduledJobExecutor>();
            sandbox.Setup(executor => executor.ExecuteAsync(
                    job, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), false,
                    It.IsAny<long>(), null, It.IsAny<CancellationToken>(), null))
                .Returns(async (JobDefinition _, string _, int _, string _, bool _, long _,
                    IReadOnlyDictionary<string, string>? _, CancellationToken token, ExecutionIdentity? _) =>
                {
                    // The container runs until the lost lease cancels it; the provider then reports
                    // the cancel without counters, because the worker never wrote its envelope.
                    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (token.Register(() => cancelled.TrySetResult()))
                        await cancelled.Task;
                    return new ScriptExecutionResult(
                        false, 0, "lease lost", WasCancelled: true, CountersAvailable: false);
                });
            var metering = new Mock<ITenantMeteringLedger>();
            metering.Setup(ledger => ledger.AppendAsync(
                    It.IsAny<ETL_SQL.Core.Multitenancy.TenantContext>(),
                    It.IsAny<TenantMeteringEvent>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            // The shortest lease (30 s), so the heartbeat checks it every 10 s.
            var (service, store, _) = Build(
                [job], new ScriptExecutionResult(true, 0),
                config: new Dictionary<string, string?> { ["Scheduler:JobLeaseSeconds"] = "30" },
                sandboxExecutor: sandbox, meteringLedger: metering);
            long nextHistoryId = 0;
            store.Setup(s => s.LogJobStartAsync(It.IsAny<JobId>()))
                .ReturnsAsync(() => Interlocked.Increment(ref nextHistoryId));
            store.Setup(s => s.TryRenewJobLeaseAsync(It.IsAny<JobId>(), It.IsAny<string>(), It.IsAny<TimeSpan>()))
                .ReturnsAsync(false);

            service.Start();
            // The heartbeat renews every lease/3: 10 s for the 30 s minimum lease.
            await WaitUntilAsync(() => Invoked(metering, nameof(ITenantMeteringLedger.AppendAsync)), timeoutMs: 40000);
            service.Stop();

            var events = metering.Invocations
                .Where(i => i.Method.Name == nameof(ITenantMeteringLedger.AppendAsync))
                .Select(i => (TenantMeteringEvent)i.Arguments[1])
                .ToList();
            var lost = Assert.Single(events, e => e.SourceEventId == "history-1");
            Assert.Equal(TenantMeteringStatus.Cancelled, lost.Status);
            Assert.Equal(0, lost.SandboxCpuMilliseconds);
            Assert.Equal(0, lost.SandboxPeakMemoryBytes);
            Assert.Equal(0, lost.SandboxIoReadBytes);
            Assert.Equal(0, lost.SandboxIoWriteBytes);
            // Every event carries its own attempt's identity; none is a second claim on history-1.
            Assert.Equal(events.Count, events.Select(e => e.SourceEventId).Distinct().Count());
            store.Verify(s => s.LogJobEndAsync(
                1L, "SUCCESS", It.IsAny<string>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<double>(),
                It.IsAny<string?>(), It.IsAny<bool?>()), Times.Never());
        }

        [Fact]
        public async Task LegacyUnboundJob_DoesNotWriteTenantUsage()
        {
            var job = new JobDefinition("LegacyJob", "SELECT 1;", 1, "HOUR", null, null, null);
            var (service, store, _) = Build([job], new ScriptExecutionResult(true, 1));

            service.Start();
            await WaitUntilAsync(() => Invoked(store, nameof(IJobHistoryStore.LogJobEndAsync)));
            service.Stop();

            store.Verify(s => s.SaveTenantUsageAsync(It.IsAny<TenantUsageRecord>()), Times.Never());
        }

        [Fact]
        public async Task MeteringFailure_DoesNotChangeSuccessfulExecutionOutcome()
        {
            var job = new JobDefinition(
                "MeterFailureJob", "SELECT 1;", 1, "HOUR", null, null, null,
                TenantId: "tenant-alpha");
            var (service, store, executor) = Build([job], new ScriptExecutionResult(true, 5));
            store.Setup(s => s.SaveTenantUsageAsync(It.IsAny<TenantUsageRecord>()))
                .ThrowsAsync(new InvalidOperationException("meter unavailable"));

            service.Start();
            await WaitUntilAsync(() => Invoked(store, nameof(IJobHistoryStore.SaveTenantUsageAsync)));
            service.Stop();

            executor.Verify(e => e.ExecuteTextAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
                It.IsAny<string>(), It.IsAny<long>()), Times.AtLeastOnce());
            store.Verify(s => s.LogJobEndAsync(
                1L, "SUCCESS", null, 5, It.IsAny<long>(), It.IsAny<double>(),
                It.IsAny<string?>(), It.IsAny<bool?>()), Times.AtLeastOnce());
        }

        [Fact]
        public async Task FailedJob_LogsFailureToHistory()
        {
            var jobs = new[] { new JobDefinition("FailJob", "BAD SQL;", 1, "HOUR", null, null, null) };
            var (service, store, _) = Build(jobs, new ScriptExecutionResult(false, 0, "Parse error"));

            service.Start();
            await WaitUntilAsync(() => Invoked(store, nameof(IJobHistoryStore.LogJobEndAsync)));
            service.Stop();

            store.Verify(s => s.LogJobEndAsync(1L, "FAILURE", "Parse error", It.IsAny<long>(), It.IsAny<long>(), It.IsAny<double>(), It.IsAny<string?>(), It.IsAny<bool?>()), Times.AtLeastOnce());
        }

        [Fact]
        public async Task ExceptionDuringJob_LogsFailureToHistory()
        {
            var jobs = new[] { new JobDefinition("ExJob", "SELECT 1;", 1, "HOUR", null, null, null) };

            var mockStore = new Mock<IJobHistoryStore>();
            // The job is still due when the scheduler re-reads it under the lease (RG10).
            mockStore.Setup(s => s.GetJobByIdAsync(It.IsAny<JobId>()))
                .ReturnsAsync((JobId id) => new JobDefinition("due", "SELECT 1;", 1, "HOUR", null, null, null, true));
            mockStore.Setup(s => s.InitializeAsync()).Returns(Task.CompletedTask);
            mockStore.Setup(s => s.GetActiveJobsAsync()).ReturnsAsync(jobs);
            mockStore.Setup(s => s.LogJobStartAsync(It.IsAny<JobId>())).ReturnsAsync(1L);
            mockStore.Setup(s => s.TryAcquireJobLeaseAsync(It.IsAny<JobId>(), It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(true);
            mockStore.Setup(s => s.AcquireJobLeaseAsync(It.IsAny<JobId>(), It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(1L);
            mockStore.Setup(s => s.TryUpdateJobLastRunFencedAsync(It.IsAny<JobId>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<long>())).ReturnsAsync(true);
            mockStore.Setup(s => s.TryRenewJobLeaseAsync(It.IsAny<JobId>(), It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(true);
            mockStore.Setup(s => s.ReleaseJobLeaseAsync(It.IsAny<JobId>(), It.IsAny<string>())).Returns(Task.CompletedTask);
            mockStore.Setup(s => s.LogJobEndAsync(It.IsAny<long>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<double>(), It.IsAny<string?>(), It.IsAny<bool?>())).Returns(Task.CompletedTask);
            mockStore.Setup(s => s.UpdateJobLastRunAsync(It.IsAny<JobId>(), It.IsAny<DateTime>(),
                It.IsAny<DateTime?>())).Returns(Task.CompletedTask);

            var mockExecutor = new Mock<IScriptExecutor>();
            mockExecutor.Setup(e => e.ExecuteTextAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<long>()))
                        .ThrowsAsync(new InvalidOperationException("DB connection lost"));

            var service = BuildService(mockStore, mockExecutor);

            service.Start();
            await WaitUntilAsync(() => Invoked(mockStore, nameof(IJobHistoryStore.LogJobEndAsync)));
            service.Stop();

            mockStore.Verify(s => s.LogJobEndAsync(1L, "FAILURE", "DB connection lost", It.IsAny<long>(), It.IsAny<long>(), It.IsAny<double>(), It.IsAny<string?>(), It.IsAny<bool?>()),
                Times.AtLeastOnce());
        }

        [Fact]
        public async Task JobHistory_IsWrittenAfterExecution()
        {
            var jobs = new[] { new JobDefinition("HistJob", "SELECT 1;", 1, "HOUR", null, null, null) };
            var (service, store, _) = Build(jobs, new ScriptExecutionResult(true, 10));

            service.Start();
            await WaitUntilAsync(() => Invoked(store, nameof(IJobHistoryStore.LogJobEndAsync)));
            service.Stop();

            // Both start and end should be logged
            store.Verify(s => s.LogJobStartAsync(It.IsAny<JobId>()), Times.AtLeastOnce());
            store.Verify(s => s.LogJobEndAsync(It.IsAny<long>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<double>(), It.IsAny<string?>(), It.IsAny<bool?>()), Times.AtLeastOnce());
        }

        [Fact]
        public async Task NextRunTimestamp_IsUpdatedAfterExecution()
        {
            var jobs = new[] { new JobDefinition("UpdateJob", "SELECT 1;", 1, "HOUR", null, null, null) };
            var (service, store, _) = Build(jobs, new ScriptExecutionResult(true, 0));

            service.Start();
            await WaitUntilAsync(() => Invoked(store, nameof(IJobHistoryStore.TryUpdateJobLastRunFencedAsync)));
            service.Stop();

            store.Verify(s => s.TryUpdateJobLastRunFencedAsync(It.IsAny<JobId>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<long>()),
                Times.AtLeastOnce());
        }

        [Fact]
        public async Task OverloadedNode_DoesNotClaimLeaseOrRunJob()
        {
            var jobs = new[] { new JobDefinition("HotNodeJob", "SELECT 1;", 1, "HOUR", null, null, null) };
            var overloaded = new FixedCapacityMonitor(isOverloaded: true);
            var (service, store, executor) = Build(
                jobs,
                new ScriptExecutionResult(true, 0),
                overloaded,
                new Dictionary<string, string?> { ["Scheduler:SleepIntervalSeconds"] = "1" });

            service.Start();
            await WaitForSecondPollAsync(store);
            service.Stop();

            store.Verify(s => s.AcquireJobLeaseAsync(
                It.IsAny<JobId>(), It.IsAny<string>(), It.IsAny<TimeSpan>()), Times.Never());
            executor.Verify(e => e.ExecuteTextAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<long>()),
                Times.Never());
        }

        [Fact]
        public async Task OverloadedNode_RefusesAManualTriggerInsteadOfDroppingIt()
        {
            var job = new JobDefinition("HotNodeManualJob", "SELECT 1;", 1, "HOUR", null, null, null);
            var (service, store, executor) = Build(
                [job], new ScriptExecutionResult(true, 0), new FixedCapacityMonitor(isOverloaded: true));
            store.Setup(s => s.GetJobByIdAsync(job.Id)).ReturnsAsync(job);

            Assert.Equal(ManualTriggerResult.NodeOverloaded,
                await service.TriggerJobWithOverridesAsync(job.Id, null));
            Assert.False(await service.TriggerJobAsync(job.Id));
            await service.StopAsync();

            store.Verify(s => s.AcquireJobLeaseAsync(
                It.IsAny<JobId>(), It.IsAny<string>(), It.IsAny<TimeSpan>()), Times.Never());
            Assert.False(Invoked(executor, nameof(IScriptExecutor.ExecuteTextAsync)));
        }

        [Fact]
        public async Task ManualTriggerAcceptedBeforeTheNodeOverloads_StillRuns()
        {
            var job = new JobDefinition("AdmittedManualJob", "SELECT 1;", 1, "HOUR", null, null, null);
            // Healthy when the trigger is accepted, overloaded by the time the queued run starts.
            var (service, store, executor) = Build(
                [job], new ScriptExecutionResult(true, 0), new ScriptedCapacityMonitor(false, true));
            store.Setup(s => s.GetJobByIdAsync(job.Id)).ReturnsAsync(job);

            Assert.Equal(ManualTriggerResult.Accepted,
                await service.TriggerJobWithOverridesAsync(job.Id, null));
            await WaitUntilAsync(() => Invoked(executor, nameof(IScriptExecutor.ExecuteTextAsync)));
            await service.StopAsync();

            store.Verify(s => s.LogJobStartAsync(job.Id), Times.Once());
        }

        [Fact]
        public async Task RepeatedFailures_DisablesJobAsQuarantined()
        {
            var job = new JobDefinition("FlakyJob", "BAD SQL;", 1, "HOUR", null, null, null);
            var (service, store, _) = Build(
                [job],
                new ScriptExecutionResult(false, 0, "Parse error"),
                config: new Dictionary<string, string?>
                {
                    ["Scheduler:SleepIntervalSeconds"] = "1",
                    ["Scheduler:QuarantineFailureThreshold"] = "2"
                });
            store.Setup(s => s.GetHistoryAsync(It.IsAny<JobId>(), 2))
                .ReturnsAsync([
                    new JobHistoryEntry(2, "FlakyJob", DateTime.Now, DateTime.Now, "FAILURE", "Parse error"),
                    new JobHistoryEntry(1, "FlakyJob", DateTime.Now.AddMinutes(-1), DateTime.Now, "FAILURE", "Parse error")
                ]);
            // The job was edited while it ran. Quarantine disables the stored job and keeps the edit,
            // rather than writing back the snapshot the run started with.
            var stored = job with { Script = "EDITED SQL;", Version = 7 };
            store.Setup(s => s.GetJobByIdAsync(job.Id)).ReturnsAsync(stored);
            store.Setup(s => s.TrySaveJobAsync(It.IsAny<JobDefinition>(), 7)).ReturnsAsync(true);

            service.Start();
            await WaitUntilAsync(() => Invoked(store, nameof(IJobHistoryStore.TrySaveJobAsync)));
            service.Stop();

            store.Verify(s => s.TrySaveJobAsync(
                It.Is<JobDefinition>(j => j.Name == "FlakyJob" && !j.IsEnabled && j.Script == "EDITED SQL;"), 7),
                Times.AtLeastOnce());
            store.Verify(s => s.SaveJobAsync(It.Is<JobDefinition>(j => !j.IsEnabled)), Times.Never());
            store.Verify(s => s.LogJobEndAsync(
                It.IsAny<long>(), "QUARANTINED", It.Is<string>(m => m!.Contains("consecutive failures")),
                It.IsAny<long>(), It.IsAny<long>(), It.IsAny<double>(), It.IsAny<string?>(), It.IsAny<bool?>()),
                Times.AtLeastOnce());
        }

        [Fact]
        public async Task RepeatedFailures_OnANodeThatLostTheLease_DoNotQuarantineTheJob()
        {
            // Another node reclaimed the lease while this one ran; the job's state is now the new
            // owner's to decide, and a write from here would overwrite it.
            var job = new JobDefinition("FencedJob", "BAD SQL;", 1, "HOUR", null, null, null);
            var (service, store, _) = Build(
                [job],
                new ScriptExecutionResult(false, 0, "Parse error"),
                config: new Dictionary<string, string?>
                {
                    ["Scheduler:SleepIntervalSeconds"] = "1",
                    ["Scheduler:QuarantineFailureThreshold"] = "2"
                });
            store.Setup(s => s.GetHistoryAsync(It.IsAny<JobId>(), 2))
                .ReturnsAsync([
                    new JobHistoryEntry(2, "FencedJob", DateTime.Now, DateTime.Now, "FAILURE", "Parse error"),
                    new JobHistoryEntry(1, "FencedJob", DateTime.Now.AddMinutes(-1), DateTime.Now, "FAILURE", "Parse error")
                ]);
            store.Setup(s => s.GetJobByIdAsync(job.Id)).ReturnsAsync(job);
            store.Setup(s => s.TrySaveJobAsync(It.IsAny<JobDefinition>(), It.IsAny<long>())).ReturnsAsync(true);
            store.Setup(s => s.TryUpdateJobLastRunFencedAsync(
                It.IsAny<JobId>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<long>())).ReturnsAsync(false);

            service.Start();
            await WaitUntilAsync(() => Invoked(store, nameof(IJobHistoryStore.TryUpdateJobLastRunFencedAsync)));
            await Task.Delay(500); // flaky-delay-ok: gives a wrongly-issued quarantine write time to land
            service.Stop();

            store.Verify(s => s.SaveJobAsync(It.Is<JobDefinition>(j => !j.IsEnabled)), Times.Never());
            store.Verify(s => s.TrySaveJobAsync(It.Is<JobDefinition>(j => !j.IsEnabled), It.IsAny<long>()), Times.Never());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResumeJob_UsesRecordedSessionAndNamedCheckpoint_UnlessTheNodeIsOverloaded(bool overloaded)
        {
            const string script = "SET PERSIST ON; resume_here: SELECT 1;";
            // A real identity, and the history row carries it: resume reads the run and then reaches
            // its job by id, so a run whose JobId was left unassigned would resolve to no job at all.
            var jobId = JobId.New();
            var job = new JobDefinition(
                "ResumeJob", script, 1, "HOUR", null, null, DateTime.Now.AddHours(1), Id: jobId);
            var history = new JobHistoryEntry(
                42, job.Name, DateTime.Now.AddMinutes(-1), DateTime.Now, "FAILURE", "boom",
                SessionId: "session-42", CheckpointLabel: "resume_here", JobId: jobId);

            var store = new Mock<IJobHistoryStore>();
            // The job is still due when the scheduler re-reads it under the lease (RG10).
            store.Setup(s => s.GetJobByIdAsync(It.IsAny<JobId>()))
                .ReturnsAsync((JobId id) => new JobDefinition("due", "SELECT 1;", 1, "HOUR", null, null, null, true));
            store.Setup(s => s.GetHistoryEntryAsync(42)).ReturnsAsync(history);
            store.Setup(s => s.GetJobByIdAsync(job.Id)).ReturnsAsync(job);
            store.Setup(s => s.LogJobStartAsync(job.Id)).ReturnsAsync(43L);
            store.Setup(s => s.AcquireJobLeaseAsync(job.Id, It.IsAny<string>(), It.IsAny<TimeSpan>()))
                .ReturnsAsync(1L);
            store.Setup(s => s.TryRenewJobLeaseAsync(job.Id, It.IsAny<string>(), It.IsAny<TimeSpan>()))
                .ReturnsAsync(true);
            store.Setup(s => s.ReleaseJobLeaseAsync(job.Id, It.IsAny<string>())).Returns(Task.CompletedTask);
            store.Setup(s => s.TryUpdateJobLastRunFencedAsync(
                job.Id, It.IsAny<DateTime>(), It.IsAny<DateTime?>(), 1L)).ReturnsAsync(true);

            var sessions = new Mock<ISessionStateManager>();
            sessions.Setup(s => s.LoadSession("session-42")).ReturnsAsync(new SessionState
            {
                SessionId = "session-42",
                GlobalVariables = new Dictionary<string, object?>
                {
                    ["@_LAST_CHECKPOINT_LABEL"] = "resume_here"
                }
            });

            var executor = new Mock<IScriptExecutor>();
            executor.Setup(e => e.ResumeTextAsync(
                    script, "session-42", It.IsAny<CancellationToken>(), job.Name, It.IsAny<long>(), null))
                .ReturnsAsync(new ScriptExecutionResult(true, 1, SessionId: "session-42"));

            var service = BuildService(store, executor, new FixedCapacityMonitor(overloaded), sessionManager: sessions);
            var result = await service.ResumeJobAsync(42);
            if (overloaded)
            {
                // Refused with a reason, not accepted and then dropped without a run.
                Assert.Equal(ResumeTriggerStatus.NodeOverloaded, result.Status);
                Assert.Contains("overloaded", result.Reason);
                await service.StopAsync();
                Assert.False(Invoked(executor, nameof(IScriptExecutor.ResumeTextAsync)));
                return;
            }

            await WaitUntilAsync(() => Invoked(executor, nameof(IScriptExecutor.ResumeTextAsync)));

            Assert.Equal(ResumeTriggerStatus.Accepted, result.Status);
            Assert.Equal("resume_here", result.CheckpointLabel);
            executor.Verify(e => e.ResumeTextAsync(
                script, "session-42", It.IsAny<CancellationToken>(), job.Name, It.IsAny<long>(), null), Times.Once());
        }

        [Fact]
        public void SubmittedRevisionText_RunsAsItsSubmitterNotTheJobOwner()
        {
            // Studio practice text is the learner's, not the operator's: running it as the job owner
            // would hand the learner the owner's rights (ST21b). The tenant stays the job's.
            var job = new JobDefinition(
                "PIPELINE:7", "SELECT 1;", 1, "DAY", null, null, null,
                CreatedBy: "user:operator", TenantId: "tenant-a", Id: JobId.From("job-pipeline-7"));
            var learner = new ETL_SQL.Core.Governance.ExecutionIdentity
            {
                EffectiveUser = "user:learner",
                RealUser = "user:learner",
                TenantId = "tenant-b",
                IsAdmin = false
            };

            var identity = SchedulerService.ResolveJobExecutionIdentity(job, submitterIdentity: learner);

            Assert.NotNull(identity);
            Assert.Equal("user:learner", identity!.EffectiveUser);
            Assert.Equal("user:learner", identity.RealUser);
            Assert.Equal("tenant-a", identity.TenantId);
            Assert.False(identity.IsAdmin);
        }

        [Fact]
        public async Task OwnedScheduledTriggeredAndResumedJobs_BindOwningExecutionIdentity()
        {
            var scheduledJob = new JobDefinition(
                "AliceScheduledJob", "SELECT 1;", 1, "HOUR", null, null, null,
                CreatedBy: "user:alice", TenantId: "tenant-a", Id: JobId.From("job-alice-sched"));

            var scheduledExecutor = new Mock<IScriptExecutor>();
            scheduledExecutor.Setup(e => e.ExecuteTextAsync(
                    scheduledJob.Script, It.IsAny<string>(), It.IsAny<CancellationToken>(),
                    scheduledJob.Name, It.IsAny<long>(),
                    It.IsAny<ETL_SQL.Core.Governance.ExecutionIdentity?>()))
                .ReturnsAsync(new ScriptExecutionResult(true, 1));

            var (schedService, _, _) = Build([scheduledJob], new ScriptExecutionResult(true, 0));
            var schedStore = new Mock<IJobHistoryStore>();
            // The job is still due when the scheduler re-reads it under the lease (RG10).
            schedStore.Setup(s => s.GetJobByIdAsync(It.IsAny<JobId>()))
                .ReturnsAsync((JobId id) => new JobDefinition("due", "SELECT 1;", 1, "HOUR", null, null, null, true));
            schedStore.Setup(s => s.InitializeAsync()).Returns(Task.CompletedTask);
            schedStore.Setup(s => s.GetActiveJobsAsync()).ReturnsAsync([scheduledJob]);
            schedStore.Setup(s => s.LogJobStartAsync(scheduledJob.Id)).ReturnsAsync(10L);
            schedStore.Setup(s => s.AcquireJobLeaseAsync(scheduledJob.Id, It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(1L);
            schedStore.Setup(s => s.TryUpdateJobLastRunFencedAsync(scheduledJob.Id, It.IsAny<DateTime>(), It.IsAny<DateTime?>(), 1L)).ReturnsAsync(true);
            schedStore.Setup(s => s.ReleaseJobLeaseAsync(scheduledJob.Id, It.IsAny<string>())).Returns(Task.CompletedTask);
            schedStore.Setup(s => s.GetHistoryAsync(scheduledJob.Id, It.IsAny<int>())).ReturnsAsync([]);
            schedStore.Setup(s => s.GetJobByIdAsync(scheduledJob.Id)).ReturnsAsync(scheduledJob);

            var ownedService = BuildService(schedStore, scheduledExecutor);
            ownedService.Start();
            await WaitUntilAsync(() => Invoked(scheduledExecutor, nameof(IScriptExecutor.ExecuteTextAsync)));
            await ownedService.StopAsync();

            scheduledExecutor.Verify(e => e.ExecuteTextAsync(
                scheduledJob.Script, It.IsAny<string>(), It.IsAny<CancellationToken>(),
                scheduledJob.Name, It.IsAny<long>(),
                It.Is<ETL_SQL.Core.Governance.ExecutionIdentity?>(id =>
                    id != null &&
                    id.EffectiveUser == "user:alice" &&
                    id.RealUser == "user:alice" &&
                    id.TenantId == "tenant-a" &&
                    !id.IsAdmin)), Times.AtLeastOnce());

            // Manual trigger by a different admin caller still runs under the job's owner (no privilege escalation).
            var triggerExecutor = new Mock<IScriptExecutor>();
            triggerExecutor.Setup(e => e.ExecuteTextAsync(
                    scheduledJob.Script, It.IsAny<string>(), It.IsAny<CancellationToken>(),
                    scheduledJob.Name, It.IsAny<long>(),
                    It.IsAny<ETL_SQL.Core.Governance.ExecutionIdentity?>()))
                .ReturnsAsync(new ScriptExecutionResult(true, 1));
            var triggerStore = new Mock<IJobHistoryStore>();
            // The job is still due when the scheduler re-reads it under the lease (RG10).
            triggerStore.Setup(s => s.GetJobByIdAsync(It.IsAny<JobId>()))
                .ReturnsAsync((JobId id) => new JobDefinition("due", "SELECT 1;", 1, "HOUR", null, null, null, true));
            triggerStore.Setup(s => s.InitializeAsync()).Returns(Task.CompletedTask);
            triggerStore.Setup(s => s.GetJobByIdAsync(scheduledJob.Id)).ReturnsAsync(scheduledJob);
            triggerStore.Setup(s => s.LogJobStartAsync(scheduledJob.Id)).ReturnsAsync(11L);
            triggerStore.Setup(s => s.AcquireJobLeaseAsync(scheduledJob.Id, It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(2L);
            triggerStore.Setup(s => s.TryUpdateJobLastRunFencedAsync(scheduledJob.Id, It.IsAny<DateTime>(), It.IsAny<DateTime?>(), 2L)).ReturnsAsync(true);
            triggerStore.Setup(s => s.ReleaseJobLeaseAsync(scheduledJob.Id, It.IsAny<string>())).Returns(Task.CompletedTask);
            triggerStore.Setup(s => s.GetHistoryAsync(scheduledJob.Id, It.IsAny<int>())).ReturnsAsync([]);

            var triggerService = BuildService(triggerStore, triggerExecutor);
            var adminTriggerer = new ETL_SQL.Core.Governance.ExecutionIdentity
            {
                EffectiveUser = "user:admin-bob",
                RealUser = "user:admin-bob",
                TenantId = "tenant-a",
                IsAdmin = true
            };
            var triggerResult = await triggerService.TriggerJobWithOverridesAsync(scheduledJob.Id, null, adminTriggerer);
            Assert.Equal(ManualTriggerResult.Accepted, triggerResult);
            await WaitUntilAsync(() => Invoked(triggerExecutor, nameof(IScriptExecutor.ExecuteTextAsync)));
            await triggerService.StopAsync();

            triggerExecutor.Verify(e => e.ExecuteTextAsync(
                scheduledJob.Script, It.IsAny<string>(), It.IsAny<CancellationToken>(),
                scheduledJob.Name, It.IsAny<long>(),
                It.Is<ETL_SQL.Core.Governance.ExecutionIdentity?>(id =>
                    id != null &&
                    id.EffectiveUser == "user:alice" &&
                    id.TenantId == "tenant-a" &&
                    !id.IsAdmin)), Times.Once());
        }

        [Fact]
        public async Task ToolLookupRefreshesVerifiedOwnerWithoutElevatingAnUnattendedRun()
        {
            var job = new JobDefinition("OwnerRun", "SELECT 1;", 1, "HOUR", null, null, null,
                CreatedBy: "user:alice", TenantId: "tenant-a", Id: JobId.From("job-alice-owner-run"));
            var store = new Mock<IJobHistoryStore>();
            // The job is still due when the scheduler re-reads it under the lease (RG10).
            store.Setup(s => s.GetJobByIdAsync(It.IsAny<JobId>()))
                .ReturnsAsync((JobId id) => new JobDefinition("due", "SELECT 1;", 1, "HOUR", null, null, null, true));
            var current = job;
            store.Setup(s => s.GetJobByIdAsync(job.Id)).ReturnsAsync(() => current);
            var lookup = new Mock<IScheduledToolPrincipalLookup>(MockBehavior.Strict);
            var signed = new ToolExecutionPrincipal("tenant-a", ToolPrincipalKind.User, "alice", ["removed-group"], true);
            ToolExecutionPrincipal? live = signed with { GroupIds = ["current-group"] };
            lookup.Setup(value => value.ResolveAsync("tenant-a", "user:alice", It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => live);
            var scheduler = BuildService(store, new Mock<IScriptExecutor>(), toolPrincipalLookup: lookup.Object);
            var caller = new ExecutionIdentity
            {
                EffectiveUser = "user:alice",
                RealUser = "user:alice",
                TenantId = "tenant-a",
                IsAdmin = false,
                ToolPrincipal = signed
            };

            Assert.Null((await scheduler.ResolveAttemptIdentityAsync(job, null, null, default))?.ToolPrincipal);
            lookup.VerifyNoOtherCalls();

            var refreshed = await scheduler.ResolveAttemptIdentityAsync(job, caller, null, default);
            Assert.Equal(live, refreshed?.ToolPrincipal);

            live = null;
            Assert.Null((await scheduler.ResolveAttemptIdentityAsync(job, caller, null, default))?.ToolPrincipal);

            current = job with { Version = job.Version + 1 };
            Assert.Null((await scheduler.ResolveAttemptIdentityAsync(job, caller, null, default))?.ToolPrincipal);
            lookup.Verify(value => value.ResolveAsync("tenant-a", "user:alice", It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [Fact]
        public async Task SandboxedTenantJob_DeclaredRuntime_ExercisesSuccessFailureCancellationAndUncappedSpill_SingleEventPerAttempt()
        {
            const string digest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            Directory.CreateDirectory(_throttleRoot);
            var ledgerDb = Path.Combine(_throttleRoot, $"metering-{Guid.NewGuid():N}.db");
            var ledger = new RelationalTenantMeteringLedger(new SqliteOrchestratorDialect($"Data Source={ledgerDb}"));
            var keyRoot = Path.Combine(_throttleRoot, "keys");
            Directory.CreateDirectory(keyRoot);
            await File.WriteAllTextAsync(Path.Combine(keyRoot, "tenant-alpha.key"), new string('k', 64));

            var options = new DockerSandboxExecutionOptions
            {
                Image = "registry.example/etl-sql@" + digest,
                ImageDigest = digest,
                Runtime = "runsc",
                HostPolicyVersion = "host-policy-v1",
                SessionRoot = Path.Combine(_throttleRoot, "sessions"),
                MachineKeyRoot = keyRoot,
                DedicatedTenantId = "tenant-alpha",
                DedicatedPoolId = "dedicated-tenant-alpha",
                HostCounterSampleInterval = TimeSpan.FromMilliseconds(5)
            };
            var artifacts = new FileSystemImmutableSandboxArtifactStore(
                new ImmutableSandboxArtifactStoreOptions { RootPath = Path.Combine(_throttleRoot, "artifacts") });
            var workspaces = new FileSystemSandboxWorkspaceProvider(
                new FileSystemSandboxWorkspaceOptions { RootPath = Path.Combine(_throttleRoot, "workspaces") });
            var admissions = new FairShareSandboxAdmissionController(
                new SandboxAdmissionControllerOptions
                {
                    PoolCapacities = new Dictionary<string, int> { ["dedicated-tenant-alpha"] = 2 }
                });
            var policies = new SandboxWorkloadPolicyResolver(new SandboxWorkloadPolicyCatalog
            {
                Profiles = new Dictionary<string, SandboxExecutionProfile>
                {
                    ["dedicated"] = new()
                    {
                        PoolId = "dedicated-tenant-alpha",
                        IsolationTier = SandboxIsolationTier.Dedicated,
                        Limits = new SandboxResourceLimits
                        {
                            MaxDuration = TimeSpan.FromMinutes(5),
                            MaxMemoryBytes = 512 * 1024 * 1024,
                            MaxScratchBytes = 1024 * 1024,
                            MaxProcesses = 32,
                            MaxCpuCores = 1.5,
                            MaxConnectorConcurrency = 8
                        }
                    }
                },
                Tenants = new Dictionary<string, SandboxTenantAdmissionPolicy>
                {
                    ["tenant-alpha"] = new()
                    {
                        DefaultProfile = "dedicated",
                        AllowedProfiles = ["dedicated"],
                        Weight = 1,
                        MaxConcurrentAttempts = 2,
                        MaxQueuedAttempts = 4
                    }
                }
            });

            var imageJson = "[\"registry.example/etl-sql@" + digest + "\"]";
            var runtimeJson = "{\"runsc\":{\"path\":\"runsc\"}}";
            var okEnvelope = "{\"type\":\"done\",\"exitCode\":0,\"rowsProcessed\":12,\"peakMemoryBytes\":8192," +
                             "\"cpuTimeSeconds\":1.25,\"statementMetrics\":[{\"statement\":\"SELECT 1\",\"spilled_bytes\":10,\"spill_read_bytes\":5}]," +
                             "\"totalSpillReadBytes\":4096,\"totalSpilledBytes\":8192}";
            var failEnvelope = "{\"type\":\"done\",\"exitCode\":1,\"rowsProcessed\":3,\"peakMemoryBytes\":4096," +
                               "\"cpuTimeSeconds\":0.25,\"totalSpillReadBytes\":100,\"totalSpilledBytes\":200,\"error\":\"script failed\"}";
            var cancelStartReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // SA31: the host's cgroup readings, deliberately unlike the envelopes' own claims. A
            // measured run does not exit until the host has read its counters at least once.
            (string Output, TaskCompletionSource Seen)? hostReading = null;
            SandboxCommandResult ReadHostCounters()
            {
                var reading = hostReading;
                if (reading is null) return new SandboxCommandResult(1, "", "container is not running");
                reading.Value.Seen.TrySetResult();
                return new SandboxCommandResult(0, reading.Value.Output, "");
            }
            Func<CancellationToken, Task<SandboxCommandResult>> MeasuredRun(string cgroup, SandboxCommandResult exit) =>
                async ct =>
                {
                    var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    hostReading = (cgroup, seen);
                    await seen.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                    hostReading = null;
                    return exit;
                };

            var runner = new ScriptedSandboxCommands(
                // Attempt 1 (Success with uncapped spill totals)
                _ => Task.FromResult(new SandboxCommandResult(0, imageJson, "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "29.6.2", "")),
                _ => Task.FromResult(new SandboxCommandResult(0, runtimeJson, "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "c1", "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "created", "")),
                MeasuredRun("usage_usec 2000000\n12000\n16384\n", new SandboxCommandResult(0, okEnvelope, "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "c1", "")),
                _ => Task.FromResult(new SandboxCommandResult(1, "", "No such object")),
                // Attempt 2 (Clean script failure with done envelope)
                _ => Task.FromResult(new SandboxCommandResult(0, imageJson, "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "29.6.2", "")),
                _ => Task.FromResult(new SandboxCommandResult(0, runtimeJson, "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "c2", "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "created", "")),
                MeasuredRun("usage_usec 500000\n6000\n", new SandboxCommandResult(1, failEnvelope, "script failed")),
                _ => Task.FromResult(new SandboxCommandResult(0, "c2", "")),
                _ => Task.FromResult(new SandboxCommandResult(1, "", "No such object")),
                // Attempt 3 (OOM kill without done envelope -> Ambiguous)
                _ => Task.FromResult(new SandboxCommandResult(0, imageJson, "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "29.6.2", "")),
                _ => Task.FromResult(new SandboxCommandResult(0, runtimeJson, "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "c3", "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "created", "")),
                _ => Task.FromResult(new SandboxCommandResult(137, "", "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "true|137", "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "c3", "")),
                _ => Task.FromResult(new SandboxCommandResult(1, "", "No such object")),
                // Attempt 4 (Cancellation while container is running -> Cancelled)
                _ => Task.FromResult(new SandboxCommandResult(0, imageJson, "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "29.6.2", "")),
                _ => Task.FromResult(new SandboxCommandResult(0, runtimeJson, "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "c4", "")),
                _ => Task.FromResult(new SandboxCommandResult(0, "created", "")),
                async ct =>
                {
                    cancelStartReached.TrySetResult();
                    var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var reg = ct.Register(() => wait.TrySetCanceled(ct));
                    await wait.Task;
                    return new SandboxCommandResult(0, "", "");
                },
                _ => Task.FromResult(new SandboxCommandResult(0, "c4", "")),
                _ => Task.FromResult(new SandboxCommandResult(1, "", "No such object")))
            {
                Sample = ReadHostCounters
            };

            var provider = new DockerSandboxExecutionProvider(options, runner, artifacts);
            var sandboxExecutor = new SandboxScheduledJobExecutor(
                new SandboxScheduledJobExecutorOptions { PolicyVersion = "v1", BindingVersion = "b1" },
                new SandboxTenantContextResolver("tenant-alpha"),
                policies,
                artifacts,
                new SandboxExecutionCoordinator(workspaces, admissions),
                provider);

            long nextHistoryId = 0;
            async Task RunJobOnceAsync(JobDefinition job, bool cancelDuringRun = false)
            {
                var store = new Mock<IJobHistoryStore>();
                // The job is still due when the scheduler re-reads it under the lease (RG10).
                store.Setup(s => s.GetJobByIdAsync(It.IsAny<JobId>()))
                    .ReturnsAsync((JobId id) => new JobDefinition("due", "SELECT 1;", 1, "HOUR", null, null, null, true));
                store.Setup(s => s.InitializeAsync()).Returns(Task.CompletedTask);
                store.Setup(s => s.GetActiveJobsAsync()).ReturnsAsync([job]);
                store.Setup(s => s.GetHistoryAsync(It.IsAny<JobId>(), It.IsAny<int>())).ReturnsAsync([]);
                store.Setup(s => s.LogJobStartAsync(It.IsAny<JobId>())).ReturnsAsync(() => Interlocked.Increment(ref nextHistoryId));
                store.Setup(s => s.TryAcquireJobLeaseAsync(It.IsAny<JobId>(), It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(true);
                store.Setup(s => s.AcquireJobLeaseAsync(It.IsAny<JobId>(), It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(1L);
                store.Setup(s => s.TryUpdateJobLastRunFencedAsync(It.IsAny<JobId>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<long>())).ReturnsAsync(true);
                store.Setup(s => s.TryRenewJobLeaseAsync(It.IsAny<JobId>(), It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(true);
                store.Setup(s => s.ReleaseJobLeaseAsync(It.IsAny<JobId>(), It.IsAny<string>())).Returns(Task.CompletedTask);
                store.Setup(s => s.LogJobEndAsync(It.IsAny<long>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<double>(), It.IsAny<string?>(), It.IsAny<bool?>())).Returns(Task.CompletedTask);
                store.Setup(s => s.SaveTenantUsageAsync(It.IsAny<TenantUsageRecord>())).Returns(Task.CompletedTask);
                store.Setup(s => s.UpdateJobLastRunAsync(It.IsAny<JobId>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>())).Returns(Task.CompletedTask);

                var service = BuildService(
                    store,
                    new Mock<IScriptExecutor>(),
                    sandboxExecutorInstance: sandboxExecutor,
                    meteringLedgerInstance: ledger);
                service.Start();
                if (cancelDuringRun)
                {
                    await cancelStartReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    service.Stop();
                    await WaitUntilAsync(() => store.Invocations.Any(i => i.Method.Name == nameof(IJobHistoryStore.LogJobEndAsync)));
                }
                else
                {
                    await WaitUntilAsync(() => store.Invocations.Any(i => i.Method.Name == nameof(IJobHistoryStore.LogJobEndAsync)));
                    service.Stop();
                }
            }

            var job = new JobDefinition(
                "SandboxWiredJob", "SELECT 1;", 1, "HOUR", null, null, null,
                Options: "{\"SandboxProfile\":\"dedicated\"}", TenantId: "tenant-alpha", MaxRetries: 0);

            await RunJobOnceAsync(job);
            await RunJobOnceAsync(job);
            await RunJobOnceAsync(job);
            await RunJobOnceAsync(job, cancelDuringRun: true);

            var tenant = TenantContext.FromVerifiedCredential("tenant-alpha");
            var records = (await ledger.ListAsync(tenant)).OrderBy(r => r.Event.SourceEventId).ToList();
            Assert.Equal(4, records.Count);
            Assert.All(records, r => Assert.Equal(TenantMeteringSource.Scheduler, r.Event.Source));

            var success = records.Single(r => r.Event.SourceEventId == "history-1").Event;
            Assert.Equal(TenantMeteringStatus.Succeeded, success.Status);
            Assert.Equal(12, success.Rows);
            // Host-measured, not the envelope's 1.25 s and 8192 bytes.
            Assert.Equal(2000, success.SandboxCpuMilliseconds);
            Assert.Equal(16384, success.SandboxPeakMemoryBytes);
            Assert.Equal(4096, success.SandboxIoReadBytes);
            Assert.Equal(8192, success.SandboxIoWriteBytes);
            Assert.Equal(1, success.ConcurrencyUnits);

            var failed = records.Single(r => r.Event.SourceEventId == "history-2").Event;
            Assert.Equal(TenantMeteringStatus.Failed, failed.Status);
            Assert.Equal(3, failed.Rows);
            Assert.Equal(500, failed.SandboxCpuMilliseconds);
            Assert.Equal(6000, failed.SandboxPeakMemoryBytes);
            Assert.Equal(100, failed.SandboxIoReadBytes);
            Assert.Equal(200, failed.SandboxIoWriteBytes);
            Assert.Equal(1, failed.ConcurrencyUnits);

            var oom = records.Single(r => r.Event.SourceEventId == "history-3").Event;
            Assert.Equal(TenantMeteringStatus.Ambiguous, oom.Status);
            Assert.Equal(0, oom.SandboxCpuMilliseconds);
            Assert.Equal(0, oom.SandboxPeakMemoryBytes);
            Assert.Equal(1, oom.ConcurrencyUnits);

            var cancelled = records.Single(r => r.Event.SourceEventId == "history-4").Event;
            Assert.Equal(TenantMeteringStatus.Cancelled, cancelled.Status);
            Assert.Equal(0, cancelled.SandboxCpuMilliseconds);
            Assert.Equal(0, cancelled.SandboxPeakMemoryBytes);
            Assert.Equal(1, cancelled.ConcurrencyUnits);
        }

        [Fact]
        public async Task SandboxedTenantJob_StatusFidelityAndPreStartAttribution_ArePreserved()
        {
            var job = new JobDefinition(
                "SandboxEdgeCases", "SELECT 1;", 1, "HOUR", null, null, null,
                TenantId: "tenant-alpha", MaxRetries: 0);

            // 1. Provider-reported cancellation (lease loss / host shutdown without _cancelRequested)
            var cancelledSandbox = new Mock<ISandboxScheduledJobExecutor>();
            cancelledSandbox.Setup(e => e.ExecuteAsync(
                    job, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), false,
                    It.IsAny<long>(), null, It.IsAny<CancellationToken>(), null))
                .ReturnsAsync(new ScriptExecutionResult(false, 0, "lease lost", WasCancelled: true, CountersAvailable: false));
            var cancelledMetering = new Mock<ITenantMeteringLedger>();
            cancelledMetering.Setup(l => l.AppendAsync(It.IsAny<TenantContext>(), It.IsAny<TenantMeteringEvent>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var (svcCancelled, _, _) = Build([job], new ScriptExecutionResult(false, 0), sandboxExecutor: cancelledSandbox, meteringLedger: cancelledMetering);
            svcCancelled.Start();
            await WaitUntilAsync(() => Invoked(cancelledMetering, nameof(ITenantMeteringLedger.AppendAsync)));
            svcCancelled.Stop();
            cancelledMetering.Verify(l => l.AppendAsync(
                It.IsAny<TenantContext>(),
                It.Is<TenantMeteringEvent>(u => u.Status == TenantMeteringStatus.Cancelled && u.ConcurrencyUnits == 1),
                CancellationToken.None), Times.Once());

            // 2. Teardown failure -> SandboxTeardownException maps to Ambiguous and stops retries
            var teardownSandbox = new Mock<ISandboxScheduledJobExecutor>();
            teardownSandbox.Setup(e => e.ExecuteAsync(
                    job, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), false,
                    It.IsAny<long>(), null, It.IsAny<CancellationToken>(), null))
                .ThrowsAsync(new SandboxTeardownException(new IOException("detach failed"), "adm-1"));
            var teardownMetering = new Mock<ITenantMeteringLedger>();
            teardownMetering.Setup(l => l.AppendAsync(It.IsAny<TenantContext>(), It.IsAny<TenantMeteringEvent>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var (svcTeardown, _, _) = Build([job], new ScriptExecutionResult(false, 0), sandboxExecutor: teardownSandbox, meteringLedger: teardownMetering);
            svcTeardown.Start();
            await WaitUntilAsync(() => Invoked(teardownMetering, nameof(ITenantMeteringLedger.AppendAsync)));
            svcTeardown.Stop();
            teardownMetering.Verify(l => l.AppendAsync(
                It.IsAny<TenantContext>(),
                It.Is<TenantMeteringEvent>(u => u.Status == TenantMeteringStatus.Ambiguous && u.ConcurrencyUnits == 1),
                CancellationToken.None), Times.Once());

            // 3. Pre-start failure (prepare/admission failure before container start) -> ConcurrencyUnits == 0
            var preStartSandbox = new Mock<ISandboxScheduledJobExecutor>();
            preStartSandbox.Setup(e => e.ExecuteAsync(
                    job, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), false,
                    It.IsAny<long>(), null, It.IsAny<CancellationToken>(), null))
                .ThrowsAsync(new InvalidOperationException("IOPS limit unsupported on host"));
            var preStartMetering = new Mock<ITenantMeteringLedger>();
            preStartMetering.Setup(l => l.AppendAsync(It.IsAny<TenantContext>(), It.IsAny<TenantMeteringEvent>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var (svcPreStart, _, _) = Build([job], new ScriptExecutionResult(false, 0), sandboxExecutor: preStartSandbox, meteringLedger: preStartMetering);
            svcPreStart.Start();
            await WaitUntilAsync(() => Invoked(preStartMetering, nameof(ITenantMeteringLedger.AppendAsync)));
            svcPreStart.Stop();
            preStartMetering.Verify(l => l.AppendAsync(
                It.IsAny<TenantContext>(),
                It.Is<TenantMeteringEvent>(u =>
                    u.Status == TenantMeteringStatus.Failed &&
                    u.ConcurrencyUnits == 0 &&
                    u.SandboxCpuMilliseconds == 0 &&
                    u.SandboxPeakMemoryBytes == 0 &&
                    u.SandboxIoReadBytes == 0 &&
                    u.SandboxIoWriteBytes == 0),
                CancellationToken.None), Times.Once());

            // 4. A failure after tenant code started is a used sandbox, whatever its exception type:
            //    charging it nothing would let a tenant hold sandboxes that are never metered.
            var midRunFailure = new IOException("provider lost the container");
            SandboxExecutionCoordinator.MarkTenantCodeStarted(midRunFailure);
            var midRunSandbox = new Mock<ISandboxScheduledJobExecutor>();
            midRunSandbox.Setup(e => e.ExecuteAsync(
                    job, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), false,
                    It.IsAny<long>(), null, It.IsAny<CancellationToken>(), null))
                .ThrowsAsync(midRunFailure);
            var midRunMetering = new Mock<ITenantMeteringLedger>();
            midRunMetering.Setup(l => l.AppendAsync(It.IsAny<TenantContext>(), It.IsAny<TenantMeteringEvent>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var (svcMidRun, _, _) = Build([job], new ScriptExecutionResult(false, 0), sandboxExecutor: midRunSandbox, meteringLedger: midRunMetering);
            svcMidRun.Start();
            await WaitUntilAsync(() => Invoked(midRunMetering, nameof(ITenantMeteringLedger.AppendAsync)));
            svcMidRun.Stop();
            midRunMetering.Verify(l => l.AppendAsync(
                It.IsAny<TenantContext>(),
                It.Is<TenantMeteringEvent>(u => u.ConcurrencyUnits == 1),
                CancellationToken.None), Times.Once());
        }

        private sealed class ScriptedSandboxCommands(params Func<CancellationToken, Task<SandboxCommandResult>>[] handlers) : ISandboxCommandRunner
        {
            private readonly Queue<Func<CancellationToken, Task<SandboxCommandResult>>> _handlers = new(handlers);

            /// <summary>Answers host counter reads (<c>docker exec</c>) outside the scripted order.</summary>
            public Func<SandboxCommandResult>? Sample { get; init; }

            public Task<SandboxCommandResult> RunAsync(
                string executable,
                IReadOnlyList<string> arguments,
                CancellationToken cancellationToken = default)
            {
                if (arguments.Count > 0 && arguments[0] == "exec")
                    return Task.FromResult(Sample?.Invoke() ?? new SandboxCommandResult(1, "", "No such container"));
                if (_handlers.Count == 0)
                    throw new InvalidOperationException($"Unexpected command: {executable} {string.Join(' ', arguments)}");
                return _handlers.Dequeue()(cancellationToken);
            }
        }

        private sealed class FixedCapacityMonitor(bool isOverloaded) : INodeCapacityMonitor
        {
            public NodeCapacitySnapshot Capture() => new(
                WorkingSetBytes: 128 * 1024 * 1024,
                GcHeapBytes: 64 * 1024 * 1024,
                TotalAvailableMemoryBytes: 1024L * 1024 * 1024,
                MemoryLoadPercent: isOverloaded ? 99 : 10,
                ProcessCpuPercent: isOverloaded ? 99 : 1,
                ProcessorCount: Environment.ProcessorCount,
                IsOverloaded: isOverloaded,
                CapturedAtUtc: DateTime.UtcNow);
        }

        /// <summary>Answers each capture from the next scripted sample; the last one repeats.</summary>
        private sealed class ScriptedCapacityMonitor(params bool[] overloadedSamples) : INodeCapacityMonitor
        {
            private int _next;

            public NodeCapacitySnapshot Capture()
            {
                var index = Math.Min(Interlocked.Increment(ref _next) - 1, overloadedSamples.Length - 1);
                return new FixedCapacityMonitor(overloadedSamples[index]).Capture();
            }
        }
    }
}
