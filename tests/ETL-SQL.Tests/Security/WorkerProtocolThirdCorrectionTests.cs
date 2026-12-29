using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using Microsoft.Extensions.Configuration;
using Xunit;
using Xunit.Abstractions;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Permanent regressions for the third AT correction: the local deadline-to-write race (AT-C5A) and
/// the bound on outstanding gate work (AT-C5B). This part uses only the public launcher API, so it
/// also reproduces both defects against e0c957b86; the internal part
/// (<c>WorkerProtocolThirdCorrectionTests.Internals.cs</c>) observes the write and the capacity directly.
/// </summary>
[Collection(WorkerProcessProtocolCollection.Name)]
public sealed partial class WorkerProtocolThirdCorrectionTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-atc3-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _held = [];
    private readonly ITestOutputHelper _output;

    public WorkerProtocolThirdCorrectionTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        // Gates first: each releases its blocked threads and callbacks and sees them end.
        for (var at = _held.Count - 1; at >= 0; at--) _held[at].Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _output.WriteLine($"cleanup: temporary directory kept ({ex.GetType().Name})");
        }
    }

    private T Hold<T>(T item) where T : IDisposable
    {
        _held.Add(item);
        return item;
    }

    // ── fixtures ────────────────────────────────────────────────────────────────────────────────

    private static string Bin => AppContext.BaseDirectory;
    private static string ProbeApphost => OperatingSystem.IsWindows() ? "etl-sql-worker-channel-probe.exe" : "etl-sql-worker-channel-probe";

    private WorkerAssignment HostAssignment(string runDirectory)
    {
        Directory.CreateDirectory(runDirectory);
        var path = Path.Combine(runDirectory, "job.etlsql");
        var bytes = Encoding.UTF8.GetBytes("SELECT 1 AS Val;\n");
        File.WriteAllBytes(path, bytes);
        var route = new WorkerRoute
        {
            Scope = WorkerRouteScope.Unscoped,
            JobName = "synthetic-job",
            AttemptId = Guid.NewGuid(),
            OccurrenceId = WorkerTestBindings.OccurrenceId,
            ScriptPath = path,
            ScriptBytes = bytes,
        };
        var context = new WorkerIssuanceContext
        {
            Policy = EffectiveEnterprisePolicy.Standalone,
            ServiceRequiresToolUseGrants = true,
            ParentConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Session:Root"] = Path.Combine(_dir, "sessions"),
                ["Session:TenantRoot"] = Path.Combine(_dir, "tenant-sessions"),
            }).Build(),
            Layers = [],
        };
        return WorkerAssignmentFactory.Create(route, context, DateTimeOffset.UtcNow);
    }

    private ColdWorkerLaunchRequest FakeRequest(string run, TimeSpan gateTimeout)
    {
        var probe = Hold(WorkerExecutableSelection.Resolve(Bin, ProbeApphost, "etl-sql-worker-channel-probe.dll"));
        return new()
        {
            Executable = probe,
            Assignment = HostAssignment(Path.Combine(_dir, run)),
            ExpectedBuild = probe.Build,
            StartupTimeout = TimeSpan.FromSeconds(30),
            AcceptanceTimeout = TimeSpan.FromSeconds(30),
            ResultTimeout = TimeSpan.FromSeconds(30),
            DeliveryTimeout = TimeSpan.FromSeconds(5),
            GateTimeout = gateTimeout,
            ExitTimeout = TimeSpan.FromSeconds(5),
            TerminationTimeout = TimeSpan.FromSeconds(10),
            DiagnosticsDrainTimeout = TimeSpan.FromSeconds(2),
            AdditionalEnvironment = new Dictionary<string, string>
            {
                ["ETLSQL_FAKE_WORKER"] = "complete",
                ["ETLSQL_FAKE_BUILD"] = probe.Build,
                ["ETLSQL_FAKE_TEST_PID"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
        };
    }

    /// <summary>
    /// A hostile but deterministic gate. It records each call, then (when <paramref name="blockCallback"/>)
    /// registers a callback on its token that blocks until the test releases it, waits until its
    /// token is cancelled (or the test releases it), and answers <paramref name="answer"/>. The token's
    /// wait handle is set before any callback runs, so the gate's thread answers while its own
    /// callback still blocks whatever thread cancelled the token. Disposing releases everything and
    /// waits for each call to end, so no test leaves a gate thread or callback running.
    /// </summary>
    private sealed class HostileGate(bool answer, bool blockCallback, bool answerOnlyWhenReleased = false) : IWorkerDeliveryGate, IDisposable
    {
        private static readonly TimeSpan Cap = TimeSpan.FromMinutes(2);
        private readonly ManualResetEventSlim _release = new(false);
        private readonly List<Task> _answered = [];
        private readonly Lock _lock = new();
        private int _calls;
        private int _callbacksEntered;

        public int Calls => Volatile.Read(ref _calls);
        public int CallbacksEntered => Volatile.Read(ref _callbacksEntered);
        public List<WorkerAttemptBinding> Bindings { get; } = [];
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.Set();

        public Task<bool> TryEnterDeliveryPossibleAsync(WorkerAttemptBinding binding, CancellationToken cancellationToken)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                _answered.Add(done.Task);
                Bindings.Add(binding);
            }
            Interlocked.Increment(ref _calls);
            try
            {
                if (blockCallback)
                {
                    // Registered after the launcher's own registrations, so it runs first when the token is cancelled.
                    _release.Wait(TimeSpan.FromMilliseconds(300));
                    cancellationToken.Register(() =>
                    {
                        Interlocked.Increment(ref _callbacksEntered);
                        _release.Wait(Cap);
                    });
                }
                Entered.TrySetResult();
                if (answerOnlyWhenReleased)
                    _release.Wait(Cap);
                else
                    WaitHandle.WaitAny([cancellationToken.WaitHandle, _release.WaitHandle], Cap);
                return Task.FromResult(answer);
            }
            finally
            {
                done.TrySetResult();
            }
        }

        public void Dispose()
        {
            _release.Set();
            Task[] calls;
            lock (_lock) calls = [.. _answered];
            if (!Task.WaitAll(calls, TimeSpan.FromSeconds(30)))
                throw new InvalidOperationException("a gate call did not end after release");
        }
    }

    // ── AT-C5A: deadline and write authority (public API) ───────────────────────────────────────

    /// <summary>
    /// The gate answers yes only after its deadline, while its own cancellation callback blocks the
    /// thread that cancelled it. At e0c957b86 the launcher's deadline notification ran behind that
    /// callback, the late yes won, and the assignment was delivered.
    /// </summary>
    [Fact]
    public async Task ATC5A_AYesAfterTheDeadlineWhileTheGateCallbackBlocksDeliversNothing()
    {
        var gate = Hold(new HostileGate(answer: true, blockCallback: true));
        var clock = Stopwatch.StartNew();
        var outcome = await ColdWorkerLauncher.RunAsync(FakeRequest("c5a-late", TimeSpan.FromSeconds(1)), gate).WaitAsync(Bound);
        clock.Stop();
        _output.WriteLine($"observed: {outcome.Observation} {outcome.Reason} in {clock.Elapsed.TotalSeconds:F1}s calls={gate.Calls}");
        Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.DeliveryGateTimeout, outcome.Reason);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"returned after {clock.Elapsed.TotalSeconds:F1}s"); // flaky-time-bound-ok: the delivery deadline is 1 s; a launcher waiting on the blocked callback never returns until released
    }

    /// <summary>
    /// The caller cancels while the gate's cancellation callback blocks. At e0c957b86 the caller's own
    /// <c>Cancel()</c> ran the gate's callback and was held by it.
    /// </summary>
    [Fact]
    public async Task ATC5A_ABlockingGateCallbackDoesNotHoldTheCallersCancellation()
    {
        var gate = Hold(new HostileGate(answer: true, blockCallback: true));
        using var cancel = new CancellationTokenSource();
        var run = ColdWorkerLauncher.RunAsync(FakeRequest("c5a-cancel", TimeSpan.FromSeconds(60)), gate, cancel.Token);
        // Entered is signalled only after the gate has registered its blocking callback.
        await gate.Entered.Task.WaitAsync(Bound);
        var cancelling = Task.Factory.StartNew(cancel.Cancel, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var heldFor = Stopwatch.StartNew();
        bool returnedPromptly;
        try
        {
            await cancelling.WaitAsync(TimeSpan.FromSeconds(3));
            returnedPromptly = true;
        }
        catch (TimeoutException)
        {
            returnedPromptly = false;
        }
        heldFor.Stop();
        // Free a blocked caller before asserting, so the test ends cleanly either way.
        gate.Release();
        await cancelling.WaitAsync(Bound);
        var outcome = await run.WaitAsync(Bound);
        _output.WriteLine($"Cancel() returned={returnedPromptly} after {heldFor.Elapsed.TotalSeconds:F1}s; observed: {outcome.Observation} {outcome.Reason} cancelled={outcome.Cancelled}");
        Assert.True(returnedPromptly, "the caller's Cancel() was held by the gate's callback");
        Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation);
        Assert.True(outcome.Cancelled);
    }

    /// <summary>A gate that answers promptly still delivers and completes.</summary>
    [Fact]
    public async Task ATC5A_PositiveControl_ATimelyYesDelivers()
    {
        var gate = Hold(new HostileGate(answer: true, blockCallback: false, answerOnlyWhenReleased: true));
        gate.Release();
        var outcome = await ColdWorkerLauncher.RunAsync(FakeRequest("c5a-ok", TimeSpan.FromSeconds(30)), gate).WaitAsync(Bound);
        Assert.Equal(ColdWorkerObservation.Completed, outcome.Observation);
        Assert.Equal(1, gate.Calls);
    }

    // ── AT-C5B: outstanding gate work across launches (public API) ──────────────────────────────

    /// <summary>
    /// Launches whose gates never return, two more than the process-wide capacity. At e0c957b86 every
    /// launch started another underlying gate call (and its thread), without limit. Now no more than
    /// the capacity are ever outstanding, the rest fail closed without calling the gate, the slots
    /// stay occupied after the callers returned, and they are freed only when the calls end.
    /// </summary>
    [Fact]
    public async Task ATC5B_GatesThatNeverReturnCannotExceedTheProcessCapacity()
    {
        var capacity = ColdWorkerLauncher.MaximumOutstandingGateInvocations;
        var before = ColdWorkerLauncher.GateCapacity;
        var gates = new List<HostileGate>();
        var outcomes = new List<ColdWorkerOutcome>();
        for (var launch = 0; launch < capacity + 2; launch++)
        {
            var gate = Hold(new HostileGate(answer: true, blockCallback: false, answerOnlyWhenReleased: true));
            gates.Add(gate);
            outcomes.Add(await ColdWorkerLauncher.RunAsync(FakeRequest($"c5b-{launch}", TimeSpan.FromMilliseconds(300)), gate).WaitAsync(Bound));
        }
        var calls = 0;
        foreach (var gate in gates) calls += gate.Calls;
        var held = ColdWorkerLauncher.GateCapacity;
        _output.WriteLine($"capacity={capacity} outstanding-before={before.Outstanding} calls={calls} outstanding-after-return={held.Outstanding} saturations={held.Saturations - before.Saturations}");
        Assert.True(calls <= capacity - before.Outstanding, $"{calls} underlying gate calls with {capacity - before.Outstanding} free slots");
        Assert.All(outcomes, outcome => Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation));
        Assert.Equal(ColdWorkerReasons.DeliveryGateSaturated, outcomes[^1].Reason);
        // Retained after every caller returned, and released only by the calls' actual end.
        Assert.Equal(before.Outstanding + calls, held.Outstanding);
        foreach (var gate in gates) gate.Dispose();
        var deadline = Stopwatch.StartNew();
        while (ColdWorkerLauncher.GateCapacity.Outstanding > before.Outstanding && deadline.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Yield();
        Assert.Equal(before.Outstanding, ColdWorkerLauncher.GateCapacity.Outstanding);
    }
}
