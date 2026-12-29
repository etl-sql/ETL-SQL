using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// durable dispatch cold path: T2
    /// reservation, T3 confirmation under AS-2, T4 for one launch, and the single-use durable delivery gate.
    /// </summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        private static readonly string Binding = new('b', 64);

        private static async Task ActivateColdAsync(DispatchTestEnvironment env) =>
            Ack(await env.Store.ActivateAsync(ActivationLevels.As2, "test-operator", "cold dispatch", new[] { env.NodeAuthority }));

        private static async Task<(AdmitResult Admit, ColdLaunch Launch)> AdmittedColdAsync(DispatchTestEnvironment env, string name, string launchId = "launch-a")
        {
            var job = await env.CreateJobAsync(name);
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            return (admit, new ColdLaunch(admit.AttemptId, admit.AssignmentId, launchId, "owner-a", fence, Binding));
        }

        private static WorkerAttemptBinding BindingFor(ColdLaunch launch) =>
            new(Guid.ParseExact(launch.AttemptId, "N"), Guid.ParseExact(launch.AssignmentId, "N"));

        private static Task<string?> PhaseAsync(DispatchTestEnvironment env, string attemptId) =>
            env.TextAsync("SELECT phase FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", attemptId));

        [Theory]
        [InlineData("created")]
        [InlineData("reserved")]
        [InlineData("confirmed")]
        public async Task ColdMargin_ClosesOnlyAnUnreservedAttempt(string race)
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var (admit, launch) = await AdmittedColdAsync(env, "margin-" + race);
            var tooLong = ColdTiming.Default with { StartupUs = 86_400_000_000L };
            Refused(await env.Store.ReserveColdAsync(launch, "node-a#1", tooLong), DispatchCodes.LeaseMarginInsufficient);
            if (race != "created")
            {
                var winner = launch with { LaunchId = "winner" };
                var reservation = await env.Store.ReserveColdAsync(winner, "node-a#1");
                Ack(reservation);
                if (race == "confirmed")
                    Ack(await env.Store.ConfirmColdDeliveryAsync(winner, reservation.Value!.ReservationId, env.Node));
            }
            var closure = await env.Store.CloseInsufficientMarginAsync(launch, default);
            if (race == "created")
            {
                Ack(closure);
                Assert.Equal(AttemptPhases.ClosedUndelivered, closure.Value!.Phase);
                Assert.Equal(DispatchCodes.LeaseMarginInsufficient, await env.TextAsync(
                    "SELECT close_reason FROM dispatch_attempts WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
            }
            else
            {
                Refused(closure, DispatchCodes.WrongPhase);
                Assert.Equal(race == "reserved" ? "Reserved" : "DeliveryPossible", await PhaseAsync(env, admit.AttemptId));
            }
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM holds WHERE attempt_id = @a;", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task COLD_PreflightReadsConfiguredTimeoutsFromTheProvider()
        {
            await using var env = await NewEnvironmentAsync();
            var sqlite = env.Provider.Kind == DispatchProviderKind.Sqlite;
            var probe = sqlite
                ? DispatchStoreProvider.Sqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(env.ConnectionString)
                {
                    DefaultTimeout = 17
                }.ToString())
                : DispatchStoreProvider.Postgres(new Npgsql.NpgsqlConnectionStringBuilder(env.ConnectionString)
                {
                    CommandTimeout = 17,
                    Options = "-c lock_timeout=1250ms"
                }.ToString());

            var check = await ColdDispatchPreflight.CheckAsync(probe, TimeSpan.FromMinutes(10),
                TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30),
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
            Assert.True(check.Healthy);
            Assert.Equal(TimeSpan.FromMilliseconds(sqlite ? 22000 : 18250), check.CommitAllowance);
        }

        [Fact]
        public async Task COLD_ReserveThenConfirmGrantsOnce()
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var (admit, launch) = await AdmittedColdAsync(env, "cold-basic");

            var reservation = await env.Store.ReserveColdAsync(launch, "node-a#1");
            Ack(reservation);
            Assert.Equal("Reserved", await PhaseAsync(env, admit.AttemptId));
            Assert.Equal("cold-launcher", await env.TextAsync("SELECT producer_kind FROM producers WHERE producer_id = @p;", ("@p", reservation.Value!.ProducerId)));
            Refused(await env.Store.ReserveColdAsync(launch with { LaunchId = "launch-b" }, "node-a#1"), DispatchCodes.WrongPhase);

            var grant = await env.Store.ConfirmColdDeliveryAsync(launch, reservation.Value.ReservationId, env.Node);
            Ack(grant);
            Assert.Equal(reservation.Value.ProducerId, grant.Value!.ProducerId);
            Assert.Equal("DeliveryPossible", await PhaseAsync(env, admit.AttemptId));
            Assert.Equal("Consumed", await env.TextAsync("SELECT state FROM dispatch_reservations WHERE reservation_id = @r;", ("@r", reservation.Value.ReservationId)));
            Refused(await env.Store.ConfirmColdDeliveryAsync(launch, reservation.Value.ReservationId, env.Node), DispatchCodes.WrongPhase);
        }

        [Fact]
        public async Task COLD_ConfirmNeedsColdActivation()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, launch) = await AdmittedColdAsync(env, "cold-as1");
            var reservation = await env.Store.ReserveColdAsync(launch, "node-a#1");
            Ack(reservation);

            var grant = await env.Store.ConfirmColdDeliveryAsync(launch, reservation.Value!.ReservationId, env.Node);

            Assert.NotEqual(DispatchOutcomeKind.Acknowledged, grant.Kind);
            Assert.Equal("Reserved", await PhaseAsync(env, admit.AttemptId));
        }

        [Theory]
        [InlineData("launch")]
        [InlineData("binding")]
        [InlineData("reservation")]
        [InlineData("fence")]
        public async Task COLD_ConfirmRefusesAnythingButTheReservedLaunch(string which)
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var (admit, launch) = await AdmittedColdAsync(env, "cold-mismatch-" + which);
            var reservation = (await env.Store.ReserveColdAsync(launch, "node-a#1")).Value!;
            var (presented, reservationId) = which switch
            {
                "launch" => (launch with { LaunchId = "launch-other" }, reservation.ReservationId),
                "binding" => (launch with { BindingSha256 = new string('c', 64) }, reservation.ReservationId),
                "fence" => (launch with { LeaseFence = launch.LeaseFence + 1 }, reservation.ReservationId),
                _ => (launch, "reservation-other"),
            };

            Refused(await env.Store.ConfirmColdDeliveryAsync(presented, reservationId, env.Node), DispatchCodes.ReservationInvalid);
            Assert.Equal("Reserved", await PhaseAsync(env, admit.AttemptId));
        }

        [Fact]
        public async Task COLD_ConfirmRefusesAnExpiredReservation()
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var (admit, launch) = await AdmittedColdAsync(env, "cold-expired");
            var reservation = (await env.Store.ReserveColdAsync(launch, "node-a#1")).Value!;
            await env.ExecAsync("UPDATE dispatch_reservations SET expires_at_us = 1 WHERE reservation_id = @r;", ("@r", reservation.ReservationId));

            Refused(await env.Store.ConfirmColdDeliveryAsync(launch, reservation.ReservationId, env.Node), DispatchCodes.ReservationExpired);
            Assert.Equal("Reserved", await PhaseAsync(env, admit.AttemptId));
        }

        [Fact]
        public async Task COLD_ReserveRefusesWhenTheLeaseLeavesTooLittleTime()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, launch) = await AdmittedColdAsync(env, "cold-margin");
            var tooLong = new ColdTiming(ColdTiming.Default.ReservationUs, ColdTiming.Default.LeaseMarginUs, 24 * 3_600_000_000L, 0);

            Refused(await env.Store.ReserveColdAsync(launch, "node-a#1", tooLong), DispatchCodes.LeaseMarginInsufficient);
            Assert.Equal("Created", await PhaseAsync(env, admit.AttemptId));
        }

        // T3 is a final authorization: what changed since admission refuses it.
        [Fact]
        public async Task COLD_LiveLeaseCapCanRefuseAnOtherwiseFeasibleLaunch()
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var job = await env.CreateJobAsync("cold-live-margin");
            var lease = await env.Store.ClaimJobLeaseAsync(job, "owner-a", 80_000_000);
            Ack(lease);
            var admit = await env.AdmitAsync(job, lease.Value);
            var launch = new ColdLaunch(admit.AttemptId, admit.AssignmentId, "launch-a", "owner-a", lease.Value, Binding);
            var timing = ColdTiming.Assess(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
            Assert.NotNull(timing.Timing);

            Refused(await env.Store.ReserveColdAsync(launch, "node-a#1", timing.Timing),
                DispatchCodes.LeaseMarginInsufficient);
            Assert.Equal("Created", await PhaseAsync(env, admit.AttemptId));
            Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM dispatch_reservations WHERE attempt_id = @a;",
                ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task COLD_ConfirmRechecksEligibility()
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var (admit, launch) = await AdmittedColdAsync(env, "cold-disabled");
            var reservation = (await env.Store.ReserveColdAsync(launch, "node-a#1")).Value!;
            await env.ExecAsync("UPDATE jobs SET is_enabled = 0 WHERE id = (SELECT job_id FROM dispatch_attempts WHERE attempt_id = @a);", ("@a", admit.AttemptId));

            var grant = await env.Store.ConfirmColdDeliveryAsync(launch, reservation.ReservationId, env.Node);

            Assert.Equal(DispatchOutcomeKind.Refused, grant.Kind);
            Assert.Equal("Reserved", await PhaseAsync(env, admit.AttemptId));
        }

        // Record 42: a T4 by a launcher that holds no reservation changes nothing; the owner's T4 closes undelivered.
        [Fact]
        public async Task COLD_ALosingLauncherNeverClosesTheWinner()
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var (admit, launch) = await AdmittedColdAsync(env, "cold-competing");
            var reservation = (await env.Store.ReserveColdAsync(launch, "node-a#1")).Value!;

            Refused(await env.Store.CloseUnconfirmedReservationAsync(launch with { LaunchId = "launch-b" }, default),
                DispatchCodes.WrongTarget);
            Refused(await env.Store.CloseColdLaunchAsync(admit.AttemptId, "launch-b", "LAUNCHER_ENDED", retryable: false), DispatchCodes.WrongTarget);
            Assert.Equal("Reserved", await PhaseAsync(env, admit.AttemptId));

            Ack(await env.Store.CloseColdLaunchAsync(admit.AttemptId, launch.LaunchId, "LAUNCHER_ENDED", retryable: false));
            Assert.Equal("ClosedUndelivered", await PhaseAsync(env, admit.AttemptId));
            Assert.Equal("Closed", await env.TextAsync("SELECT state FROM dispatch_reservations WHERE reservation_id = @r;", ("@r", reservation.ReservationId)));
        }

        // After T3 the attempt may have been delivered: closing the launch holds it instead.
        [Fact]
        public async Task COLD_ClosingAfterConfirmationHolds()
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var (admit, launch) = await AdmittedColdAsync(env, "cold-after-t3");
            var reservation = (await env.Store.ReserveColdAsync(launch, "node-a#1")).Value!;
            Ack(await env.Store.ConfirmColdDeliveryAsync(launch, reservation.ReservationId, env.Node));

            Ack(await env.Store.CloseColdLaunchAsync(admit.AttemptId, launch.LaunchId, "RESULT_LOST", retryable: false));

            Assert.Equal("Ambiguous", await PhaseAsync(env, admit.AttemptId));
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM holds WHERE attempt_id = @a AND released_at_us IS NULL;", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task GATE_OpensOnceOnlyForItsOwnAttempt()
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var (admit, launch) = await AdmittedColdAsync(env, "gate-once");
            var reservation = (await env.Store.ReserveColdAsync(launch, "node-a#1")).Value!;
            var gate = new DurableDeliveryGate(env.Store, launch, reservation.ReservationId, env.Node);

            Assert.False(await gate.TryEnterDeliveryPossibleAsync(new WorkerAttemptBinding(Guid.NewGuid(), BindingFor(launch).AssignmentId), default));
            Assert.Null(gate.Outcome);
            Assert.Equal("Reserved", await PhaseAsync(env, admit.AttemptId));

            Assert.True(await gate.TryEnterDeliveryPossibleAsync(BindingFor(launch), default));
            Assert.False(await gate.TryEnterDeliveryPossibleAsync(BindingFor(launch), default));
            Assert.Equal("DeliveryPossible", await PhaseAsync(env, admit.AttemptId));
        }

        [Fact]
        public async Task GATE_StaysClosedWhenConfirmationIsRefused()
        {
            await using var env = await NewEnvironmentAsync();
            var (admit, launch) = await AdmittedColdAsync(env, "gate-refused");
            var reservation = (await env.Store.ReserveColdAsync(launch, "node-a#1")).Value!;
            var gate = new DurableDeliveryGate(env.Store, launch, reservation.ReservationId, env.Node);

            Assert.False(await gate.TryEnterDeliveryPossibleAsync(BindingFor(launch), default));
            Assert.NotEqual(DispatchOutcomeKind.Acknowledged, gate.Outcome!.Kind);
        }

        // Concurrent calls on one gate: at most one is true, and the store confirms once.
        [Fact]
        public async Task GATE_ConcurrentCallsOpenAtMostOnce()
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var (admit, launch) = await AdmittedColdAsync(env, "gate-concurrent");
            var reservation = (await env.Store.ReserveColdAsync(launch, "node-a#1")).Value!;
            var gate = new DurableDeliveryGate(env.Store, launch, reservation.ReservationId, env.Node);
            var confirmations = 0;
            env.Hooks.OnPoint = (t, p, _) =>
            {
                if (t == "T3" && p == DispatchHookPoint.AfterLock) Interlocked.Increment(ref confirmations);
                return Task.CompletedTask;
            };

            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => gate.TryEnterDeliveryPossibleAsync(BindingFor(launch), default))));

            env.Hooks.OnPoint = null;
            Assert.Single(results, opened => opened);
            Assert.Equal(1, confirmations);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_reservations WHERE attempt_id = @a AND state = 'Consumed';", ("@a", admit.AttemptId)));
        }

        [Fact]
        public async Task GATE_StoreContentionSaturatesThenReleasesEverySlot()
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var (admit, launch) = await AdmittedColdAsync(env, "gate-pressure");
            var reservation = (await env.Store.ReserveColdAsync(launch, "node-a#1")).Value!;
            var capacity = new WorkerGateCapacity(ColdWorkerLauncher.MaximumOutstandingGateInvocations);
            Assert.Equal(32, capacity.Capacity);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            env.Hooks.OnPoint = (transition, point, ct) =>
            {
                if (transition != "T3" || point != DispatchHookPoint.AfterLock) return Task.CompletedTask;
                acquired.TrySetResult();
                return release.Task.WaitAsync(ct);
            };

            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = 0;
            async Task<bool> CompeteAsync()
            {
                var lease = await capacity.TryAcquireAsync(TimeSpan.Zero, deadline.Token);
                Assert.NotNull(lease);
                try
                {
                    if (Interlocked.Increment(ref entered) == capacity.Capacity) ready.TrySetResult();
                    var gate = new DurableDeliveryGate(env.Store, launch, reservation.ReservationId, env.Node);
                    return await gate.TryEnterDeliveryPossibleAsync(BindingFor(launch), deadline.Token);
                }
                finally
                {
                    lease.Release();
                }
            }

            // SQLite can block synchronously while acquiring the writer lock. Keep the test coordinator free.
            Task<bool> Start() => Task.Factory.StartNew(CompeteAsync, deadline.Token,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

            var contenders = new System.Collections.Generic.List<Task<bool>> { Start() };
            bool[] outcomes;
            try
            {
                await acquired.Task.WaitAsync(deadline.Token);
                for (var i = 1; i < capacity.Capacity; i++) contenders.Add(Start());
                await ready.Task.WaitAsync(deadline.Token);
                Assert.Equal(32, capacity.Snapshot().Outstanding);
                Assert.Null(await capacity.TryAcquireAsync(TimeSpan.Zero, deadline.Token));
                Assert.Equal(1, capacity.Snapshot().Saturations);
            }
            finally
            {
                release.TrySetResult();
                outcomes = await Task.WhenAll(contenders);
                env.Hooks.OnPoint = null;
            }
            Assert.Single(outcomes, opened => opened);
            Assert.Equal(0, capacity.Snapshot().Outstanding);
            var recovered = await capacity.TryAcquireAsync(TimeSpan.Zero, deadline.Token);
            Assert.NotNull(recovered);
            Assert.True(recovered.Release());
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM dispatch_reservations WHERE attempt_id = @a AND state = 'Consumed';", ("@a", admit.AttemptId)));
        }

        // Single use is local: once used, the gate stays closed even after whatever refused it has cleared.
        [Fact]
        public async Task GATE_ARefusedGateNeverOpensLater()
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var (admit, launch) = await AdmittedColdAsync(env, "gate-refused-then-eligible");
            var reservation = (await env.Store.ReserveColdAsync(launch, "node-a#1")).Value!;
            var gate = new DurableDeliveryGate(env.Store, launch, reservation.ReservationId, env.Node);
            const string setEnabled = "UPDATE jobs SET is_enabled = @e WHERE id = (SELECT job_id FROM dispatch_attempts WHERE attempt_id = @a);";
            await env.ExecAsync(setEnabled, ("@e", 0), ("@a", admit.AttemptId));
            Assert.False(await gate.TryEnterDeliveryPossibleAsync(BindingFor(launch), default));
            Assert.Equal(DispatchOutcomeKind.Refused, gate.Outcome!.Kind);

            await env.ExecAsync(setEnabled, ("@e", 1), ("@a", admit.AttemptId));

            Assert.False(await gate.TryEnterDeliveryPossibleAsync(BindingFor(launch), default));
            Assert.Equal("Reserved", await PhaseAsync(env, admit.AttemptId));
        }

        // Record 42 B-I2: an unknown T3 commit is never a grant; the launch ends and recovery holds the attempt.
        [Fact]
        public async Task GATE_AnUnacknowledgedCommitIsNoGrant()
        {
            await using var env = await NewEnvironmentAsync();
            await ActivateColdAsync(env);
            var (admit, launch) = await AdmittedColdAsync(env, "gate-unknown");
            var reservation = (await env.Store.ReserveColdAsync(launch, "node-a#1")).Value!;
            var gate = new DurableDeliveryGate(env.Store, launch, reservation.ReservationId, env.Node);
            env.Hooks.OnPoint = (t, p, _) => t == "T3" && p == DispatchHookPoint.AfterCommit
                ? throw new InvalidOperationException("acknowledgement lost")
                : Task.CompletedTask;

            var opened = await gate.TryEnterDeliveryPossibleAsync(BindingFor(launch), default);

            env.Hooks.OnPoint = null;
            Assert.False(opened);
            Assert.Equal("DeliveryPossible", await PhaseAsync(env, admit.AttemptId));
            Ack(await env.Store.CloseColdLaunchAsync(admit.AttemptId, launch.LaunchId, "CONFIRMATION_UNACKNOWLEDGED", retryable: false));
            Assert.Equal("Ambiguous", await PhaseAsync(env, admit.AttemptId));
        }
    }
}
