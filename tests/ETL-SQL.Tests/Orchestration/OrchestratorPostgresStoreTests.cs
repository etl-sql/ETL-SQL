using System;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Quality;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ETL_SQL.Tests.Orchestration
{
    /// <summary>
    /// Practical HA P1.2: proves the provider-neutral Orchestrator store runs on a real PostgreSQL
    /// (Testcontainers, Docker-backed). Exercises the dialect-divergent paths — the case-insensitive
    /// <c>nocase</c> collation (COLLATE NOCASE lookups), the auto-increment identity + RETURNING
    /// (LogJobStart), the column sweep, leases, history, and optimistic concurrency.
    /// </summary>
    [Trait("Category", "Integration")]
    public sealed class OrchestratorPostgresStoreTests : IAsyncLifetime
    {
        private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:16-alpine").Build();

        public Task InitializeAsync() => _pg.StartAsync();

        public Task DisposeAsync() => _pg.DisposeAsync().AsTask();

        private RelationalJobHistoryStore NewStore() =>
            new(new NpgsqlOrchestratorDialect(_pg.GetConnectionString()));

        private RelationalSandboxAdmissionLedger NewAdmissionLedger() =>
            new(new NpgsqlOrchestratorDialect(_pg.GetConnectionString()));

        private RelationalTenantMeteringLedger NewMeteringLedger() =>
            new(new NpgsqlOrchestratorDialect(_pg.GetConnectionString()));

        private JobThrottle NewThrottle()
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Orchestrator:Database:Provider"] = "Postgres",
                    ["Orchestrator:Database:ConnectionString"] = _pg.GetConnectionString()
                })
                .Build();
            return new JobThrottle(
                Options.Create(new JobThrottleOptions
                {
                    MaxConcurrentJobs = 1,
                    PollInitialDelayMs = 20,
                    PollMaxDelayMs = 50,
                    PollJitterRatio = 0,
                    SlotLeaseSeconds = 2,
                    SlotHeartbeatSeconds = 1
                }),
                NullLogger<JobThrottle>.Instance,
                configuration);
        }

        private static JobDefinition Job(string name, bool enabled = true) =>
            new(name, "RUN SCRIPT 'x.etlsql';", 1, "DAY", "06:00", null, null, enabled);

        [Fact]
        public async Task ScheduledActivity_UsesTenantIdentityOffsetHistoryAndLeaseFencingOnPostgres()
        {
            var store = NewStore();
            await store.InitializeAsync();
            await store.SaveJobAsync(Job("same-name") with { TenantId = "tenant-a" });
            await store.SaveJobAsync(Job("same-name") with { TenantId = "tenant-b" });
            var alpha = (await store.GetJobAsync("tenant-a", "same-name"))!;
            var beta = (await store.GetJobAsync("tenant-b", "same-name"))!;
            var token = (await store.AcquireJobLeaseAsync(alpha.Id, "owner-a", TimeSpan.FromDays(3650)))!.Value;
            Assert.True(await store.TrySetScheduledJobRunStateAsync(alpha.Id, "owner-a", token, ScheduledJobRunState.Queued));
            var alphaHistory = await store.LogJobStartAsync(alpha.Id);
            var betaHistory = await store.LogJobStartAsync(beta.Id);
            await using var connection = new NpgsqlConnection(_pg.GetConnectionString());
            await connection.OpenAsync();
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    UPDATE job_history SET status = 'SUCCESS', end_time = '2026-10-06T20:00:00-04:00' WHERE id = @alpha;
                    UPDATE job_history SET status = 'FAILURE', end_time = '2026-10-07T01:00:00Z' WHERE id = @beta;
                    """;
                command.Parameters.AddWithValue("alpha", alphaHistory);
                command.Parameters.AddWithValue("beta", betaHistory);
                await command.ExecuteNonQueryAsync();
            }
            var asOf = DateTimeOffset.Parse("2026-10-07T12:00:00Z");
            var result = Assert.Single(await store.GetScheduledJobActivityAsync("tenant-a", asOf));
            Assert.Equal(alpha.Id, result.Job.Id);
            Assert.Equal(ScheduledJobRunState.Queued, result.RunState);
            Assert.True(result.CompletedToday);
            Assert.False(result.FailedToday);
            Assert.True(Assert.Single(await store.GetScheduledJobActivityAsync("tenant-b", asOf)).FailedToday);
            Assert.True(await store.TrySetScheduledJobRunStateAsync(alpha.Id, "owner-a", token, ScheduledJobRunState.Running));
            Assert.False(await store.TrySetScheduledJobRunStateAsync(alpha.Id, "stranger", token, ScheduledJobRunState.Idle));
            await using (var expire = connection.CreateCommand())
            {
                expire.CommandText = "UPDATE jobs SET lease_expires_at = '2000-01-01T00:00:00.0000000Z' WHERE id = @id";
                expire.Parameters.AddWithValue("id", alpha.Id.Value);
                await expire.ExecuteNonQueryAsync();
            }
            Assert.Equal(ScheduledJobRunState.Idle,
                Assert.Single(await store.GetScheduledJobActivityAsync("tenant-a", asOf)).RunState);
            var next = (await store.AcquireJobLeaseAsync(alpha.Id, "owner-b", TimeSpan.FromDays(3650)))!.Value;
            Assert.True(next > token);
            Assert.False(await store.TrySetScheduledJobRunStateAsync(alpha.Id, "owner-a", token, ScheduledJobRunState.Running));
            Assert.True(await store.TrySetScheduledJobRunStateAsync(alpha.Id, "owner-b", next, ScheduledJobRunState.Queued));
            await store.ReleaseJobLeaseAsync(alpha.Id, "owner-a");
            Assert.Equal(ScheduledJobRunState.Queued,
                Assert.Single(await store.GetScheduledJobActivityAsync("tenant-a", asOf)).RunState);
        }

        [Fact]
        public async Task SavedToolApprovalMigratesAndInvalidatesOnEditOrOwnershipTransfer()
        {
            var original = NewStore();
            await original.SaveJobAsync(Job("approved") with
            {
                Script = "SELECT 1;",
                TenantId = "tenant-a",
                CreatedBy = "user:owner"
            });
            await using (var connection = new NpgsqlConnection(_pg.GetConnectionString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "ALTER TABLE jobs DROP COLUMN tool_approved_version;";
                await command.ExecuteNonQueryAsync();
            }

            var store = NewStore();
            var current = (await store.GetJobAsync("tenant-a", "approved"))!;
            Assert.False(await store.HasToolApprovalAsync(current, default));
            Assert.True(await store.SetToolApprovalAsync(current, approved: true, default));
            Assert.True(await store.HasToolApprovalAsync(current, default));
            Assert.False(await store.HasToolApprovalAsync(current with { TenantId = "tenant-b" }, default));

            Assert.True(await store.TrySaveJobAsync(current with { Script = "SELECT 2;" }, current.Version));
            Assert.False(await store.HasToolApprovalAsync(current, default));
            Assert.False(await store.SetToolApprovalAsync(current, approved: true, default));

            current = (await store.GetJobAsync("tenant-a", "approved"))!;
            Assert.True(await store.SetToolApprovalAsync(current, approved: true, default));
            Assert.True(await store.SetObjectOwnerAsync(current.Id.Value, OrchestratorObjectKind.Job, "user:other"));
            Assert.True(await store.SetObjectOwnerAsync(current.Id.Value, OrchestratorObjectKind.Job, "user:owner"));
            Assert.False(await store.HasToolApprovalAsync(current, default));
        }

        [Fact]
        public async Task SaveAndGet_IsCaseInsensitive_OnPostgres()
        {
            var store = NewStore();
            await store.InitializeAsync();
            await store.SaveJobAsync(Job("CamelCaseJob"));

            // Proves the PostgreSQL nocase collation backs COLLATE NOCASE lookups.
            var byLower = await store.GetJobAsync((string?)null, "camelcasejob");
            Assert.NotNull(byLower);
            Assert.Equal("CamelCaseJob", byLower!.Name);
        }

        [Fact]
        public async Task History_UsesIdentityReturning_AndRoundTrips()
        {
            var store = NewStore();
            await store.InitializeAsync();
            await store.SaveJobAsync(Job("hist-job"));

            // LogJobStart inserts and returns the generated identity (RETURNING on Postgres).
            var id = await store.LogJobStartAsync("hist-job");
            Assert.True(id > 0);

            await store.LogJobEndAsync(id, "SUCCESS", rowsProcessed: 42, peakMemoryBytes: 1024, cpuTimeSeconds: 1.5);

            var history = (await store.GetHistoryAsync("hist-job")).ToList();
            var entry = Assert.Single(history);
            Assert.Equal(id, entry.Id);
            Assert.Equal("SUCCESS", entry.Status);
            Assert.Equal(42, entry.RowsProcessed);
        }

        [Fact]
        public async Task TenantQualityEvidence_IsPartitionedOnPostgres()
        {
            var store = NewStore();
            await store.InitializeAsync();
            await store.SaveJobAsync(Job("alpha-quality") with
            {
                DisplayName = "same-quality",
                TenantId = "tenant-alpha"
            });
            await store.SaveJobAsync(Job("beta-quality") with
            {
                DisplayName = "same-quality",
                TenantId = "tenant-beta"
            });
            var evidence = (ITenantJobEvidenceStore)store;
            var alpha = TenantContext.FromVerifiedCredential("tenant-alpha");
            var beta = TenantContext.FromVerifiedCredential("tenant-beta");
            await evidence.SetJobStateAsync(alpha, "alpha-quality", "dq:quarantine-manifest:same", "alpha");
            await evidence.SetJobStateAsync(beta, "beta-quality", "dq:quarantine-manifest:same", "beta");
            // Both jobs are tenant-bound, so their runs must be recorded against the resolved identity.
            // The name-addressed test helper deliberately refuses to invent an unbound twin here.
            var alphaRun = await store.LogJobStartAsync(
                (await store.GetJobAsync("tenant-alpha", "alpha-quality"))!.Id);
            var betaRun = await store.LogJobStartAsync(
                (await store.GetJobAsync("tenant-beta", "beta-quality"))!.Id);
            await store.LogJobEndAsync(alphaRun, "SUCCESS", rowsProcessed: 1, rowsQuarantined: 1, rowsValidated: 5_000_000_000);
            await store.LogJobEndAsync(betaRun, "SUCCESS", rowsProcessed: 2, rowsQuarantined: 2);
            await store.SaveJobDataQualityFailuresAsync(alphaRun,
                [new DataQualityRuleFailureMetric("same.table", "id", "NOT NULL", "QUARANTINE", 1)]);
            await store.SaveJobDataQualityFailuresAsync(betaRun,
                [new DataQualityRuleFailureMetric("same.table", "id", "NOT NULL", "QUARANTINE", 2)]);

            Assert.Single(await evidence.GetAllJobsAsync(alpha));
            Assert.Single(await evidence.GetJobStatesAsync(alpha));
            var alphaHistory = (await evidence.GetHistoryAsync(alpha)).Single();
            Assert.Equal(alphaRun, alphaHistory.Id);
            Assert.Equal(5_000_000_000, alphaHistory.RowsValidated);
            Assert.Null((await evidence.GetHistoryAsync(beta)).Single().RowsValidated);
            Assert.Equal(1, (await evidence.GetDataQualityFailuresForJobAsync(
                alpha, "alpha-quality")).Single().FailureCount);
            Assert.Null(await evidence.GetJobAsync(alpha, "beta-quality"));
            await Assert.ThrowsAsync<KeyNotFoundException>(() => evidence.SetJobStateAsync(
                alpha, "beta-quality", "dq:quarantine-manifest:same", "tampered"));
        }

        [Fact]
        public async Task Lease_AcquireRenewRelease_Coordinates()
        {
            var store = NewStore();
            await store.InitializeAsync();
            await store.SaveJobAsync(Job("lease-job"));

            Assert.True(await store.TryAcquireJobLeaseAsync("lease-job", "owner-A", TimeSpan.FromMinutes(5)));
            // A second owner cannot steal a live lease.
            Assert.False(await store.TryAcquireJobLeaseAsync("lease-job", "owner-B", TimeSpan.FromMinutes(5)));
            Assert.True(await store.TryRenewJobLeaseAsync("lease-job", "owner-A", TimeSpan.FromMinutes(5)));

            await store.ReleaseJobLeaseAsync("lease-job", "owner-A");
            Assert.True(await store.TryAcquireJobLeaseAsync("lease-job", "owner-B", TimeSpan.FromMinutes(5)));
        }

        [Fact]
        public async Task JobThrottle_CoordinatesAcrossPostgresInstances()
        {
            using var firstThrottle = NewThrottle();
            using var secondThrottle = NewThrottle();
            using var firstSlot = await firstThrottle.AcquireAsync("first");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var secondAcquire = secondThrottle.AcquireAsync("second", timeout.Token);
            await Task.Delay(2500, timeout.Token);
            Assert.False(secondAcquire.IsCompleted);

            firstSlot.Dispose();
            using var secondSlot = await secondAcquire;
            Assert.Equal(1, secondThrottle.GetMetrics().ActiveJobs);
        }

        [Fact]
        public async Task JobThrottle_ReclaimsExpiredRemotePostgresSlot()
        {
            using (var initializer = NewThrottle())
            using (var slot = await initializer.AcquireAsync("initialize"))
            {
            }
            await Task.Delay(150);

            await using (var connection = new Npgsql.NpgsqlConnection(_pg.GetConnectionString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = @"
                    INSERT INTO throttle_slots (process_id, job_name, acquired_at, machine_name)
                    VALUES (999999, 'abandoned', @at, 'remote-node');";
                command.Parameters.AddWithValue("at", DateTime.UtcNow.AddMinutes(-5).ToString("O"));
                await command.ExecuteNonQueryAsync();
            }

            using var throttle = NewThrottle();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var acquired = await throttle.AcquireAsync("replacement", timeout.Token);
            Assert.Equal(1, throttle.GetMetrics().ActiveJobs);
        }

        [Fact]
        public async Task FencingToken_AdvancesAndFencesStaleWriter_OnPostgres()
        {
            var store = NewStore();
            await store.InitializeAsync();
            await store.SaveJobAsync(Job("fence-job"));

            var stale = await store.AcquireJobLeaseAsync("fence-job", "owner-A", TimeSpan.FromMilliseconds(40));
            Assert.NotNull(stale);
            await Task.Delay(120); // flaky-delay-ok: wall-clock wait for the lease TTL to expire
            var fresh = await store.AcquireJobLeaseAsync("fence-job", "owner-B", TimeSpan.FromMinutes(5));
            Assert.True(fresh!.Value > stale!.Value);

            var nextRun = DateTime.UtcNow.AddHours(1);
            Assert.False(await store.TryUpdateJobLastRunFencedAsync("fence-job", DateTime.UtcNow, nextRun, stale.Value));
            Assert.True(await store.TryUpdateJobLastRunFencedAsync("fence-job", DateTime.UtcNow, nextRun, fresh.Value));
        }

        [Fact]
        public async Task ClusterLock_AcquireContendExpire_OnPostgres()
        {
            var store = NewStore();
            await store.InitializeAsync();

            Assert.True(await store.TryAcquireLockAsync("migrations", "node-A", TimeSpan.FromMinutes(5)));
            Assert.False(await store.TryAcquireLockAsync("migrations", "node-B", TimeSpan.FromMinutes(5)));
            Assert.Equal("node-A", await store.GetLockHolderAsync("migrations"));

            await store.ReleaseLockAsync("migrations", "node-A");
            Assert.True(await store.TryAcquireLockAsync("migrations", "node-B", TimeSpan.FromMinutes(5)));

            // Expiry-based steal.
            Assert.True(await store.TryAcquireLockAsync("ttl-lock", "node-A", TimeSpan.FromMilliseconds(40)));
            await Task.Delay(120); // flaky-delay-ok: wall-clock wait for the lease TTL to expire
            Assert.True(await store.TryAcquireLockAsync("ttl-lock", "node-B", TimeSpan.FromMinutes(5)));
        }

        [Fact]
        public async Task RunCancel_RecordedOnOneNodeIsReadOnAnother_OnPostgres()
        {
            var accepting = NewStore();
            await accepting.InitializeAsync();
            var running = NewStore();
            await running.InitializeAsync();

            await accepting.RequestRunCancelAsync(41, "user:operator");
            await accepting.RequestRunCancelAsync(41, "user:someone-else"); // repeating is harmless

            Assert.Equal([41L], await running.GetRequestedRunCancelsAsync([40, 41, 42]));
            Assert.Empty(await running.GetRequestedRunCancelsAsync([]));

            await running.ClearRunCancelAsync(41);
            Assert.Empty(await accepting.GetRequestedRunCancelsAsync([41]));
        }

        [Fact]
        public async Task WriteEpoch_CompareAndAdvance_OnPostgres()
        {
            var store = NewStore();
            await store.InitializeAsync();

            Assert.True(await store.TryClaimWriteEpochAsync("artifact", "Datasets/pg.parquet", 5));
            Assert.True(await store.TryClaimWriteEpochAsync("artifact", "Datasets/pg.parquet", 9)); // advance
            Assert.False(await store.TryClaimWriteEpochAsync("artifact", "Datasets/pg.parquet", 8)); // stale
            Assert.Equal(9, await store.GetWriteEpochAsync("artifact", "Datasets/pg.parquet"));
        }

        [Fact]
        public async Task NodeRegistry_Heartbeat_Upsert_AndExpiry_OnPostgres()
        {
            var store = NewStore();
            await store.InitializeAsync();

            // Upsert: register then renew preserves first-seen and keeps a single row (ON CONFLICT path).
            await store.RegisterOrRenewNodeAsync("pg-node", "Portal", TimeSpan.FromMinutes(5), "{\"v\":1}");
            var first = Assert.Single(await store.GetLiveNodesAsync());
            await store.RegisterOrRenewNodeAsync("pg-node", "Portal", TimeSpan.FromMinutes(5));
            var renewed = Assert.Single(await store.GetLiveNodesAsync());
            Assert.Equal(first.FirstSeenUtc, renewed.FirstSeenUtc);

            // TTL expiry + prune behave the same on Postgres (ISO-8601 string comparison).
            await store.RegisterOrRenewNodeAsync("pg-ttl", "Orchestrator", TimeSpan.FromMilliseconds(40));
            await Task.Delay(120); // flaky-delay-ok: wall-clock wait for the lease TTL to expire
            Assert.DoesNotContain(await store.GetLiveNodesAsync(), n => n.NodeId == "pg-ttl");
            Assert.True(await store.PruneExpiredNodesAsync() >= 1);
        }

        [Fact]
        public async Task OptimisticConcurrency_And_ActiveJobs()
        {
            var store = NewStore();
            await store.InitializeAsync();
            await store.SaveJobAsync(Job("cc-job"));

            var saved = await store.GetJobAsync((string?)null, "cc-job");
            Assert.NotNull(saved);

            // Stale version is rejected; current version succeeds. The saved definition carries the
            // surrogate id the update matches on — a freshly constructed one gets a new id, so it
            // would be refused for having no such row rather than for holding a stale version.
            Assert.False(await store.TrySaveJobAsync(saved!, saved.Version + 99));
            Assert.True(await store.TrySaveJobAsync(saved, saved.Version));

            await store.SaveJobAsync(Job("disabled-job", enabled: false));
            var active = (await store.GetActiveJobsAsync()).Select(j => j.Name).ToList();
            Assert.Contains("cc-job", active);
            Assert.DoesNotContain("disabled-job", active);
        }

        [Fact]
        public async Task SharedLineage_IsTenantPartitioned_OnPostgres()
        {
            var catalog = (ITenantLineageCatalogStore)NewStore();
            var alpha = TenantContext.FromVerifiedCredential("lineage-alpha");
            var beta = TenantContext.FromVerifiedCredential("lineage-beta");
            static ETL_SQL.Core.LineageEntry Entry(string owner) => new("same.table", "SELECT")
            {
                SourceTables = ["same.source"],
                Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["owner"] = owner
                }
            };

            await catalog.SaveLineageAsync(alpha, [Entry("alpha")], "same-job", null, DateTime.UtcNow);
            await catalog.SaveLineageAsync(beta, [Entry("beta")], "same-job", null, DateTime.UtcNow);

            var restarted = (ITenantLineageCatalogStore)NewStore();
            var alphaRows = (await restarted.GetHistoryForSourceAsync(alpha, "same.source")).ToList();
            var betaRows = (await restarted.GetHistoryForSourceAsync(beta, "same.source")).ToList();
            Assert.Single(alphaRows);
            Assert.Single(betaRows);
            Assert.Equal("alpha", alphaRows[0].Tags["owner"]);
            Assert.Equal("beta", betaRows[0].Tags["owner"]);
            Assert.DoesNotContain(alphaRows, row => row.TenantId == "lineage-beta");
        }

        [Fact]
        public async Task SharedTenantLifecycle_IsPartitionedAndDurableOnPostgres()
        {
            var store = NewStore();
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            var alpha = TenantContext.FromVerifiedCredential("tenant-alpha");
            var beta = TenantContext.FromVerifiedCredential("tenant-beta");
            static SharedTenantLifecycleCommand Provision(
                string operation, string reference, DateTimeOffset timestamp) => new(
                    operation, SharedTenantLifecycleKind.Provision, "platform-operator", reference,
                    "release-1", 3, 2048, 4, timestamp);

            await store.ApplySharedTenantLifecycleAsync(alpha, Provision("pg-alpha", "change-a", now));
            await store.ApplySharedTenantLifecycleAsync(beta, Provision("pg-beta", "change-b", now));
            await store.SaveJobAsync(new JobDefinition(
                "pg-alpha-job", "RUN SCRIPT 'x.etlsql';", 1, "DAY", null, null, null,
                TenantId: "tenant-alpha"));
            await store.SaveJobAsync(new JobDefinition(
                "pg-beta-job", "RUN SCRIPT 'x.etlsql';", 1, "DAY", null, null, null,
                TenantId: "tenant-beta"));

            var deleted = await NewStore().ApplySharedTenantLifecycleAsync(alpha, new(
                "pg-delete-alpha", SharedTenantLifecycleKind.Delete, "platform-operator", "change-d",
                "release-1", 3, 2048, 4, now.AddSeconds(1)));

            Assert.Equal("Deleted", deleted.State.State);
            // Both jobs are tenant-bound, so they must be looked up in their own partitions: a null
            // tenant reads the unbound partition, where neither job has ever existed and every
            // assertion about them passes or fails for reasons that have nothing to do with deletion.
            Assert.Null(await store.GetJobAsync("tenant-alpha", "pg-alpha-job"));
            Assert.NotNull(await store.GetJobAsync("tenant-beta", "pg-beta-job"));
            Assert.Equal("Active", (await NewStore().GetSharedTenantStateAsync(beta))!.State);
        }

        [Fact]
        public async Task TenantMeteringLedger_IsPartitionedIdempotentAndUsesInt64_OnPostgres()
        {
            var ledger = NewMeteringLedger();
            var alpha = TenantContext.FromVerifiedCredential("tenant-alpha");
            var beta = TenantContext.FromVerifiedCredential("tenant-beta");
            var large = (long)int.MaxValue + 100;
            TenantMeteringEvent Usage(long rows) => new()
            {
                SourceEventId = "attempt-1",
                Source = TenantMeteringSource.Sandbox,
                WorkloadClass = TenantWorkloadClass.Script,
                ConnectorClass = TenantConnectorClass.Database,
                Status = TenantMeteringStatus.Succeeded,
                Rows = rows,
                BytesRead = large,
                SandboxPeakMemoryBytes = large,
                ConcurrencyUnits = 1,
                RecordedAtUtc = DateTimeOffset.UtcNow
            };

            await ledger.AppendAsync(alpha, Usage(large));
            await ledger.AppendAsync(alpha, Usage(1));
            await ledger.AppendAsync(beta, Usage(7));

            var alphaRow = Assert.Single(await ledger.ListAsync(alpha));
            var betaRow = Assert.Single(await ledger.ListAsync(beta));
            Assert.Equal(large, alphaRow.Event.Rows);
            Assert.Equal(large, alphaRow.Event.BytesRead);
            Assert.Equal(7, betaRow.Event.Rows);
            Assert.DoesNotContain((await ledger.ListAsync(alpha)), row => row.TenantId == "tenant-beta");
        }

        [Fact]
        public async Task SandboxAdmissionLedger_FencesCapacityAndRetainedState_OnPostgres()
        {
            var first = NewAdmissionLedger();
            var second = NewAdmissionLedger();
            var policy = new ResolvedSandboxAdmissionPolicy
            {
                PoolId = "pg-shared-hardened",
                TenantWeight = 1,
                MaxConcurrentAttempts = 1,
                MaxQueuedAttempts = 8
            };
            await first.EnqueueAsync(
                "pg-admission-a", TenantContext.FromVerifiedCredential("tenant-a"), policy);
            await first.EnqueueAsync(
                "pg-admission-b", TenantContext.FromVerifiedCredential("tenant-b"), policy);

            var claims = await Task.WhenAll(
                first.TryActivateAsync(
                    "pg-admission-a", "pg-node-a", 1, TimeSpan.FromMinutes(5)),
                second.TryActivateAsync(
                    "pg-admission-b", "pg-node-b", 1, TimeSpan.FromMinutes(5)));

            Assert.Single(claims, token => token.HasValue);
            var firstWon = claims[0].HasValue;
            var activeId = firstWon ? "pg-admission-a" : "pg-admission-b";
            var queuedId = firstWon ? "pg-admission-b" : "pg-admission-a";
            var owner = firstWon ? "pg-node-a" : "pg-node-b";
            var token = claims.First(value => value.HasValue)!.Value;
            Assert.True(await first.TryRetainAsync(
                activeId, owner, token, "runtime detach unconfirmed"));
            Assert.Null(await second.TryActivateAsync(
                queuedId, "pg-node-c", 1, TimeSpan.FromMinutes(5)));

            var restarted = NewAdmissionLedger();
            var retained = await restarted.ReadAsync(activeId);
            Assert.Equal(SandboxAdmissionState.Retained, retained!.State);
            Assert.True(await restarted.ReleaseRetainedAsync(activeId, token));
            Assert.NotNull(await restarted.TryActivateAsync(
                queuedId, "pg-node-c", 1, TimeSpan.FromMinutes(5)));
        }

        [Fact]
        public async Task SandboxAdmissionLedger_KeepsFairShareClusterGlobal_OnPostgres()
        {
            // The HA provider is where "one node's ordering is not the cluster's ordering" actually
            // bites: two orchestrator nodes share one authority and neither sees the other's queue.
            var nodeA = NewAdmissionLedger();
            var nodeB = NewAdmissionLedger();
            var policy = new ResolvedSandboxAdmissionPolicy
            {
                PoolId = "pg-fair-share",
                TenantWeight = 1,
                MaxConcurrentAttempts = 4,
                MaxQueuedAttempts = 8
            };
            foreach (var id in new[] { "pg-fair-a1", "pg-fair-a2", "pg-fair-a3" })
            {
                await nodeA.EnqueueAsync(
                    id, TenantContext.FromVerifiedCredential("tenant-fair-a"), policy);
            }
            await nodeB.EnqueueAsync(
                "pg-fair-b1", TenantContext.FromVerifiedCredential("tenant-fair-b"), policy);

            var lease = TimeSpan.FromMinutes(5);
            var firstToken = (await nodeA.TryActivateAsync("pg-fair-a1", "pg-node-a", 2, lease))!.Value;
            Assert.NotNull(await nodeA.TryActivateAsync("pg-fair-a2", "pg-node-a", 2, lease));
            Assert.Null(await nodeB.TryActivateAsync("pg-fair-b1", "pg-node-b", 2, lease));
            Assert.Null(await nodeA.TryActivateAsync("pg-fair-a3", "pg-node-a", 2, lease));

            Assert.True(await nodeA.TryCompleteAsync("pg-fair-a1", "pg-node-a", firstToken));

            // The freed slot must go to the tenant that has had less of the pool, even though the node
            // holding the busy tenant's backlog asks first.
            Assert.Null(await nodeA.TryActivateAsync("pg-fair-a3", "pg-node-a", 2, lease));
            Assert.NotNull(await nodeB.TryActivateAsync("pg-fair-b1", "pg-node-b", 2, lease));
            Assert.Equal(
                "pg-fair-a3",
                (await nodeA.PeekEligibleAsync("pg-fair-share")).EligibleAdmissionId);
        }

        [Fact]
        public async Task BundleStore_IsIsolatedByTenant_AndReassignsDefaultRows_OnPostgres()
        {
            var store = NewStore();
            await store.InitializeAsync();
            ITenantBundleStore tenantStore = store;

            var tenantA = TenantContext.FromVerifiedCredential("pg-tenant-a");
            var tenantB = TenantContext.FromVerifiedCredential("pg-tenant-b");

            var aV1 = await tenantStore.PublishBundleAsync(tenantA, new BundlePublishRequest(
                "shared_pg_bundle",
                "main.etlsql",
                [new BundlePublishFile("main.etlsql", "SELECT 'a-1';", "sha256:pg-a1", 13, "application/etlsql")],
                [new BundleDependencyInfo("shared_pg_bundle", 0, "main.etlsql", "lib/a.etlsql")],
                "sha256:pg-a1",
                "MACHINE",
                null,
                "alice",
                null), BundlePublishAuthority.Unchecked);

            var bV1 = await tenantStore.PublishBundleAsync(tenantB, new BundlePublishRequest(
                "shared_pg_bundle",
                "main.etlsql",
                [new BundlePublishFile("main.etlsql", "SELECT 'b-1';", "sha256:pg-b1", 13, "application/etlsql")],
                [new BundleDependencyInfo("shared_pg_bundle", 0, "main.etlsql", "lib/b.etlsql")],
                "sha256:pg-b1",
                "MACHINE",
                null,
                "bob",
                null), BundlePublishAuthority.Unchecked);

            Assert.Equal(1, aV1.Version);
            Assert.Equal(1, bV1.Version);

            await tenantStore.PublishBundleAsync(tenantA, new BundlePublishRequest(
                "pg_alpha_only",
                "main.etlsql",
                [new BundlePublishFile("main.etlsql", "SELECT 'alpha';", "sha256:pg-ao", 15, "application/etlsql")],
                [],
                "sha256:pg-ao",
                "MACHINE",
                null,
                "alice",
                null), BundlePublishAuthority.Unchecked);

            var aFile = await tenantStore.GetFileAsync(tenantA, "shared_pg_bundle", 1, "main.etlsql");
            var bFile = await tenantStore.GetFileAsync(tenantB, "shared_pg_bundle", 1, "main.etlsql");
            Assert.Contains("a-1", aFile!.Content, StringComparison.Ordinal);
            Assert.Contains("b-1", bFile!.Content, StringComparison.Ordinal);
            Assert.Null(await tenantStore.GetLatestVersionAsync(tenantB, "pg_alpha_only"));
            Assert.Single(await tenantStore.GetBundlesAsync(tenantB));

            // Seed legacy 'default' bundle rows directly and verify FK-safe operator reassignment on PostgreSQL.
            await using (var conn = new NpgsqlConnection(_pg.GetConnectionString()))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO bundle_versions (tenant_id, bundle_name, version, entry_path, content_hash, published_at)
                    VALUES ('default', 'pg_legacy_bundle', 1, 'main.etlsql', 'sha256:leg', '2026-10-01T00:00:00Z');
                    INSERT INTO bundle_files (tenant_id, bundle_name, version, virtual_path, content, content_hash, size_bytes, content_type)
                    VALUES ('default', 'pg_legacy_bundle', 1, 'main.etlsql', 'SELECT 99;', 'sha256:leg', 10, 'application/etlsql');
                    INSERT INTO bundle_dependencies (tenant_id, bundle_name, version, from_path, to_path)
                    VALUES ('default', 'pg_legacy_bundle', 1, 'main.etlsql', 'lib/util.etlsql');";
                await cmd.ExecuteNonQueryAsync();
            }

            Assert.Null(await tenantStore.GetLatestVersionAsync(tenantA, "pg_legacy_bundle"));
            Assert.Null(await tenantStore.GetLatestVersionAsync(tenantB, "pg_legacy_bundle"));

            var reassigned = await tenantStore.ReassignDefaultBundlesAsync(tenantA, "pg_legacy_bundle");
            Assert.Equal(1, reassigned);
            Assert.NotNull(await tenantStore.GetFileAsync(tenantA, "pg_legacy_bundle", 1, "main.etlsql"));
            Assert.Single(await tenantStore.GetDependenciesAsync(tenantA, "pg_legacy_bundle", 1));
            Assert.Null(await tenantStore.GetLatestVersionAsync(tenantB, "pg_legacy_bundle"));
        }

        [Fact]
        public async Task BundleOwner_IsTheOneFirstPublisher_AndMovesWithTheBundle_OnPostgres()
        {
            var store = NewStore();
            await store.InitializeAsync();
            var tenant = TenantContext.FromVerifiedCredential("pg-tenant-owner");

            static BundlePublishRequest Bundle(string name, string hash) => new(
                name, "main.etlsql", [new BundlePublishFile("main.etlsql", "SELECT 1;", hash, 9, "application/etlsql")],
                [], hash, "MACHINE", null, "alice", null)
            { Values = [new BundlePublishValue("dw", hash)] };

            var winners = (await Task.WhenAll(Enumerable.Range(1, 6).Select(i => Task.Run(async () =>
            {
                try
                {
                    await store.PublishBundleAsync(Bundle(i % 2 == 0 ? "pg_owned" : "PG_OWNED", $"h{i}"), BundlePublishAuthority.New($"group:{i}"));
                    return $"group:{i}";
                }
                catch (BundleOwnershipChangedException)
                {
                    return null;
                }
            })))).Where(owner => owner is not null).ToList();

            var before = await store.GetObjectOwnershipAsync(null, OrchestratorObjectKind.Bundle, "pg_owned");
            Assert.Equal(Assert.Single(winners), before!.Owner);
            Assert.Single(await store.GetVersionsAsync("pg_owned"));

            await store.ReassignDefaultBundlesAsync(tenant, "pg_owned", includeUnbound: true);

            var after = await store.GetObjectOwnershipAsync("pg-tenant-owner", OrchestratorObjectKind.Bundle, "pg_owned");
            Assert.Equal((before.ObjectId, before.Owner), (after!.ObjectId, after.Owner));
            Assert.Null(await store.GetObjectOwnershipAsync(null, OrchestratorObjectKind.Bundle, "pg_owned"));

            var value = Assert.Single(await store.GetBundleValuesAsync("pg-tenant-owner", "PG_owned", 1));
            for (var version = 2; version <= 6; version++)
                await store.PublishBundleAsync(tenant, Bundle("pg_owned", $"v{version}")
                    with
                { Values = [new BundlePublishValue("dw", "unused", value.Id), new BundlePublishValue("mail", $"m{version}")] }, BundlePublishAuthority.Unchecked);
            Assert.Empty(await store.GetBundleValuesAsync("pg-tenant-owner", "pg_owned", 1));
            var last = await store.GetBundleValuesAsync("pg-tenant-owner", "pg_owned", 6);
            Assert.Equal([value, last[1]], last);
            Assert.Equal("m6", last[1].Content);
        }
    }
}
