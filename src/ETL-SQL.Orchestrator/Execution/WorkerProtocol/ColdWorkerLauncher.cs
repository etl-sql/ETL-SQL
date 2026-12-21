using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance.WorkerProtocol;

namespace ETL_SQL.Orchestrator.Execution.WorkerProtocol;

/// <summary>How a worker is launched. Only a local process is supported by this subsystem.</summary>
public enum WorkerLaunchMode
{
    LocalProcess,
    /// <summary>Refused until this subsystem adds the attached-stream Docker transport (policy).</summary>
    Docker,
    /// <summary>Refused: there is no remote launcher.</summary>
    Remote,
}

/// <summary>Identifies the attempt whose delivery the gate decides.</summary>
public readonly record struct WorkerAttemptBinding(Guid AttemptId, Guid AssignmentId);

/// <summary>
/// The durable send authority. Implemented by this subsystem as the
/// exclusive <c>Ready → DeliveryPossible</c> transition, committed against the live job row
/// before the first assignment byte. this subsystem supplies no implementation: without a gate the
/// launcher cannot deliver, and hosted dispatch stays disabled.
/// </summary>
public interface IWorkerDeliveryGate
{
    /// <summary>
    /// True only when this caller has durably won the right to write the assignment. False (or an
    /// exception) means no byte is written and the attempt is proven not delivered.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The launcher calls this on a thread of its own, after taking one of the process's
    /// <see cref="ColdWorkerLauncher.MaximumOutstandingGateInvocations"/> gate slots, and keeps the slot
    /// until this call and the task it returns have both ended and, when it cancelled
    /// <paramref name="cancellationToken"/>, every callback that cancellation ran has returned. It waits at most
    /// <see cref="ColdWorkerLaunchRequest.GateTimeout"/> on its own monotonic clock, or until its caller
    /// cancels. Then it stops waiting and signals <paramref name="cancellationToken"/> from another
    /// thread, so callbacks registered on that token can neither delay nor block the launcher. An
    /// answer at or after the deadline authorizes nothing: no byte is written and the outcome stays
    /// <see cref="ColdWorkerObservation.NotDelivered"/> (<see cref="ColdWorkerReasons.DeliveryGateTimeout"/>
    /// or <see cref="ColdWorkerReasons.Cancelled"/>).
    /// </para>
    /// <para>
    /// The launcher cannot end an implementation that ignores the token, and does not claim to.
    /// Durable authority is this subsystem's reservation and confirmation (contract): a yes from this call
    /// gives only one launch, on its original channel, a single local decision to begin writing.
    /// </para>
    /// </remarks>
    Task<bool> TryEnterDeliveryPossibleAsync(WorkerAttemptBinding binding, CancellationToken cancellationToken);
}

/// <summary>
/// What the parent observed about one cold attempt. These are transport facts, not dispositions:
/// this subsystem maps them to durable phases, holds and retry eligibility. Only
/// <see cref="NotLaunched"/> and <see cref="NotDelivered"/> prove that no assignment byte was written.
/// </summary>
public enum ColdWorkerObservation
{
    /// <summary>Refused before any process was created.</summary>
    NotLaunched,
    /// <summary>
    /// A process was started but this launcher wrote no assignment byte (phase at most Ready). That is
    /// all it establishes: it does not close a durable attempt, clear a reconciliation hold, authorize
    /// another launcher, show that a later store transaction did not commit, or permit a retry.
    /// </summary>
    NotDelivered,
    /// <summary>A valid, correlated <c>rejected</c> frame arrived before <c>accepted</c>.</summary>
    Rejected,
    /// <summary>
    /// Assignment bytes may have been written, and no valid correlated <c>accepted</c> or
    /// <c>rejected</c> followed: an interrupted write, end of stream, timeout, malformed or
    /// uncorrelated frame.
    /// </summary>
    DeliveryUncertain,
    /// <summary><c>accepted</c> was observed and no valid correlated <c>result</c> followed.</summary>
    AcceptedNoResult,
    /// <summary>A valid correlated <c>result</c> frame.</summary>
    Completed,
}

/// <summary>Fixed reasons for <see cref="ColdWorkerObservation.NotLaunched"/>, <see cref="ColdWorkerObservation.NotDelivered"/> and downgraded outcomes.</summary>
public static class ColdWorkerReasons
{
    public const string PlatformUnsupported = "PLATFORM_UNSUPPORTED";
    public const string LaunchModeUnsupported = "LAUNCH_MODE_UNSUPPORTED";
    public const string ExecutableMissing = "EXECUTABLE_MISSING";
    public const string WorkerBuildMismatch = "WORKER_BUILD_MISMATCH";
    public const string AssignmentInvalid = "ASSIGNMENT_INVALID";
    public const string LaunchFailed = "LAUNCH_FAILED";
    public const string WorkerIdentityMismatch = "WORKER_IDENTITY_MISMATCH";
    public const string HelloInvalid = "HELLO_INVALID";
    public const string DeliveryRefused = "DELIVERY_REFUSED";
    /// <summary>The gate did not answer before the local deadline. No byte was written; whether the gate committed is DD's to reconcile.</summary>
    public const string DeliveryGateTimeout = "DELIVERY_GATE_TIMEOUT";
    /// <summary>No gate slot was free within the gate budget, so the gate was not called. No byte was written.</summary>
    public const string DeliveryGateSaturated = "DELIVERY_GATE_SATURATED";
    /// <summary>The assignment write did not finish in time: bytes may have reached the worker.</summary>
    public const string DeliveryWriteTimeout = "DELIVERY_WRITE_TIMEOUT";
    /// <summary>A terminal frame was not followed by a clean end of the control stream in time.</summary>
    public const string TerminalUnconfirmed = "TERMINAL_UNCONFIRMED";
    /// <summary>The worker reported a result, but its service channel did not end cleanly first: an operation may still be working.</summary>
    public const string ServiceSessionUnsettled = "SERVICE_SESSION_UNSETTLED";
    public const string Cancelled = "CANCELLED";
}

/// <param name="Observation">What the parent observed; see <see cref="ColdWorkerObservation"/>.</param>
/// <param name="Cancelled">The caller cancelled; <paramref name="Observation"/> is the stage reached, never better.</param>
/// <param name="ProcessExited">The worker process was seen to exit within the termination bound (independent of diagnostics and handle release).</param>
/// <param name="StandardErrorComplete">Diagnostics were drained to their end within the drain bound.</param>
/// <param name="DiagnosticsReleased">
/// The launcher stopped reading diagnostics and released its end of the stream before returning: at
/// once when they ended, otherwise by cancelling the read after the drain bound (a descendant may
/// still hold the stream). False only when even the cancelled read did not end in a second drain bound.
/// </param>
/// <param name="ResultAudit">
/// The worker's own report on its audit spool, from a <see cref="ColdWorkerObservation.Completed"/> result (PA P6 c2).
/// Worker-reported: a fault means an audit gap; no fault proves nothing about completeness (L-6).
/// </param>
public sealed record ColdWorkerOutcome(
    ColdWorkerObservation Observation,
    string? Reason = null,
    string? RejectionCode = null,
    int? ResultExitCode = null,
    string? ResultEnvelopeJson = null,
    int? ProcessExitCode = null,
    string StandardError = "",
    bool StandardErrorTruncated = false,
    bool Cancelled = false,
    bool ProcessExited = false,
    bool StandardErrorComplete = false,
    bool DiagnosticsReleased = false,
    WorkerAuditReport? ResultAudit = null)
{
    /// <summary>Worker-reported changes for terminal validation against the parent's recorded base.</summary>
    internal WorkerJobStateDelta? ResultState { get; init; }

    /// <summary>Digest of the canonical correlated result, for the terminal receipt.</summary>
    internal string? ResultSha256 { get; init; }
    internal string? RejectionSha256 { get; init; }

    /// <summary>The diagnostics stream ended by itself, so no process that inherited it is left.</summary>
    internal bool DiagnosticsEnded { get; init; }
}

public sealed record ColdWorkerLaunchRequest
{
    /// <summary>The worker executable, selected from the installation root and held (contract). The caller disposes it after the launch.</summary>
    public required WorkerExecutableSelection Executable { get; init; }
    public required WorkerAssignment Assignment { get; init; }
    public WorkerLaunchMode Mode { get; init; } = WorkerLaunchMode.LocalProcess;

    /// <summary>The build the worker must report, before launch and in <c>hello</c>. Defaults to this service's build.</summary>
    public string ExpectedBuild { get; init; } = ColdWorkerLauncher.ServiceBuild;

    /// <summary>
    /// Non-secret variables the launcher adds after stripping parent secrets (this subsystem owns the
    /// full child-environment profile). Configuration never travels here.
    /// </summary>
    public IReadOnlyDictionary<string, string> AdditionalEnvironment { get; init; } = new Dictionary<string, string>();

    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Longest wait for the durable gate to answer.</summary>
    public TimeSpan GateTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Longest the assignment write may take, including a worker that never reads.</summary>
    public TimeSpan DeliveryTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan AcceptanceTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan ResultTimeout { get; init; } = TimeSpan.FromHours(1);
    /// <summary>After a terminal frame: longest wait for the control stream to end and the worker to exit.</summary>
    public TimeSpan ExitTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>After killing the worker tree: longest wait to see it exit.</summary>
    public TimeSpan TerminationTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>
    /// After the worker exits: longest wait for its diagnostics stream to end, and again for the read
    /// to stop once the launcher cancels it.
    /// </summary>
    public TimeSpan DiagnosticsDrainTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public int StandardErrorLimitBytes { get; init; } = 1024 * 1024;

    /// <summary>
    /// Serves this worker's service channel, or null for a worker that gets none. It is called once, only
    /// after <c>accepted</c> and only for a connection from the launched process. It ends when the worker closes the
    /// channel or the token stops it, and returns false when an operation may still be working, which makes a reported
    /// result <see cref="ColdWorkerReasons.ServiceSessionUnsettled"/>.
    /// </summary>
    internal Func<Stream, CancellationToken, Task<bool>>? ServiceChannel { get; init; }

    /// <summary>
    /// Optional callback invoked immediately after the child process starts and before any
    /// assignment byte is written. If it throws, the child is terminated and the launch fails closed.
    /// </summary>
    internal Action<Process>? OnProcessStartedBeforeAssignment { get; init; }

    /// <summary>
    /// Optional callback invoked during teardown with <c>true</c> only when both process exit and
    /// diagnostics stream drainage are confirmed.
    /// </summary>
    internal Action<bool>? OnProcessCompleted { get; init; }
}

/// <summary>
/// The parent side of the cold worker protocol (this subsystem). Dormant: no hosted path calls it until
/// this subsystem (durable delivery gate), dispatch and CUT. It launches <c>ETL-SQL worker</c> as a
/// local process, owns the anonymous pipes created for that one process, and reports what it
/// observed. It never retries, persists or classifies dispositions.
/// </summary>
/// <remarks>
/// Every wait is bounded, cancellation included: <see cref="RunAsync"/> returns an outcome and never
/// throws for a slow, silent or hostile worker. Teardown always runs: the tree is killed unless the
/// worker ended its control stream cleanly after a terminal frame, the exit is awaited for a bounded
/// time, and diagnostics are drained for a bounded time and marked incomplete otherwise. An outcome
/// is never better than what was proven: an uncertain write is <see cref="ColdWorkerObservation.DeliveryUncertain"/>,
/// never <see cref="ColdWorkerObservation.NotDelivered"/>.
/// </remarks>
public static class ColdWorkerLauncher
{
    /// <summary>
    /// Most delivery-gate invocations that may be outstanding at once in this process, across all
    /// launches (AT-C5B). An invocation is outstanding until the gate's own call has ended and, when the
    /// launcher cancelled its token, every callback that ran has returned. Each holds at most one
    /// dedicated thread while its gate blocks and one pool thread while its cancellation callbacks
    /// block. The bound is far above the concurrency a durable gate needs, since a well-behaved gate
    /// answers in one short store transaction, and low enough that gates or callbacks which never
    /// return cannot accumulate threads, tasks, token sources or registrations without limit. Not
    /// configurable (records 21 §6, 23).
    /// </summary>
    public const int MaximumOutstandingGateInvocations = 32;

    /// <summary>Value-free state of the process-wide gate capacity.</summary>
    public static WorkerGateCapacitySnapshot GateCapacity => WorkerGateCapacity.Shared.Snapshot();

    public static string ServiceBuild { get; } =
        typeof(ColdWorkerLauncher).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";

    private enum Stage
    {
        BeforeWrite,
        WriteStarted,
        Accepted,
    }

    public static Task<ColdWorkerOutcome> RunAsync(
        ColdWorkerLaunchRequest request, IWorkerDeliveryGate gate, CancellationToken cancellationToken = default) =>
        RunAsync(request, gate, LaunchSeams.Default, cancellationToken);

    /// <summary>Test seams: the gate capacity to use, and an observer wrapped around the assignment channel.</summary>
    internal sealed record LaunchSeams(WorkerGateCapacity Capacity, Func<Stream, Stream>? WrapAssignmentChannel = null)
    {
        internal static LaunchSeams Default { get; } = new(WorkerGateCapacity.Shared);
    }

    internal static async Task<ColdWorkerOutcome> RunAsync(
        ColdWorkerLaunchRequest request, IWorkerDeliveryGate gate, LaunchSeams seams, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(request.Executable);

        if (request.Mode != WorkerLaunchMode.LocalProcess)
            return new(ColdWorkerObservation.NotLaunched, ColdWorkerReasons.LaunchModeUnsupported);
        if (!WorkerControlChannel.IsSupportedPlatform)
            return new(ColdWorkerObservation.NotLaunched, ColdWorkerReasons.PlatformUnsupported);
        var executable = request.Executable;
        if (executable.IsDisposed)
            return new(ColdWorkerObservation.NotLaunched, ColdWorkerReasons.ExecutableMissing);
        if (!string.Equals(executable.Build, request.ExpectedBuild, StringComparison.Ordinal))
            return new(ColdWorkerObservation.NotLaunched, ColdWorkerReasons.WorkerBuildMismatch);
        if (cancellationToken.IsCancellationRequested)
            return new(ColdWorkerObservation.NotLaunched, ColdWorkerReasons.Cancelled, Cancelled: true);

        byte[] assignmentBody;
        try
        {
            assignmentBody = WorkerAssignmentWriter.Serialize(request.Assignment);
        }
        catch (WorkerProtocolException)
        {
            return new(ColdWorkerObservation.NotLaunched, ColdWorkerReasons.AssignmentInvalid);
        }

        WorkerServiceListener? service = null;
        try
        {
            if (request.ServiceChannel is not null) service = WorkerServiceListener.Create();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(ColdWorkerObservation.NotLaunched, ColdWorkerReasons.LaunchFailed);
        }
        using var serviceLifetime = service;

        var process = new Process { StartInfo = BuildStartInfo(request, executable, service?.Address) };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                return new(ColdWorkerObservation.NotLaunched, ColdWorkerReasons.LaunchFailed);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            process.Dispose();
            return new(ColdWorkerObservation.NotLaunched, ColdWorkerReasons.LaunchFailed);
        }

        try
        {
            request.OnProcessStartedBeforeAssignment?.Invoke(process);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
            return new(ColdWorkerObservation.NotLaunched, ColdWorkerReasons.LaunchFailed);
        }

        // The launcher owns every task it starts for this process, and teardown ends each of them.
        using var stderrRelease = new CancellationTokenSource();
        using var writeRelease = new CancellationTokenSource();
        var stderr = new BoundedCapture(request.StandardErrorLimitBytes);
        var diagnostics = process.StandardError.BaseStream;
        var stderrPump = stderr.PumpAsync(diagnostics, stderrRelease.Token);
        var control = process.StandardOutput.BaseStream;
        var outbound = process.StandardInput.BaseStream;
        var channel = seams.WrapAssignmentChannel?.Invoke(outbound) ?? outbound;

        ColdWorkerOutcome outcome;
        var stage = new StageBox();
        try
        {
            outcome = executable.IsRunningImage(process)
                ? await ExchangeAsync(request, gate, seams.Capacity, executable, process, service, assignmentBody, control, channel, stage,
                        writeRelease.Token, cancellationToken)
                    .ConfigureAwait(false)
                : new(ColdWorkerObservation.NotDelivered, ColdWorkerReasons.WorkerIdentityMismatch);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = stage.Value switch
            {
                Stage.BeforeWrite => new(ColdWorkerObservation.NotDelivered, ColdWorkerReasons.Cancelled),
                Stage.WriteStarted => new(ColdWorkerObservation.DeliveryUncertain, ColdWorkerReasons.Cancelled),
                _ => new(ColdWorkerObservation.AcceptedNoResult, ColdWorkerReasons.Cancelled),
            };
        }
        if (cancellationToken.IsCancellationRequested)
            outcome = outcome with { Cancelled = true };

        // An unfinished assignment write is abandoned now: teardown follows and nothing is retried.
        writeRelease.Cancel();
        return await TearDownAsync(request, process, outbound, control, diagnostics, stderr, stderrPump, stderrRelease, outcome)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Always runs, always bounded. A worker that ended cleanly after a terminal frame is given
    /// <see cref="ColdWorkerLaunchRequest.ExitTimeout"/> to exit; any other worker is killed with its
    /// tree at once. Diagnostics get <see cref="ColdWorkerLaunchRequest.DiagnosticsDrainTimeout"/> to
    /// end; a stream a surviving descendant still holds is then released by cancelling the read, for
    /// at most the same bound again, and the process is disposed before returning, whatever the
    /// descendant does. Nothing of the attempt is left running in the launcher.
    /// </summary>
    private static async Task<ColdWorkerOutcome> TearDownAsync(
        ColdWorkerLaunchRequest request, Process process, Stream outbound, Stream control, Stream diagnostics,
        BoundedCapture stderr, Task stderrPump, CancellationTokenSource stderrRelease, ColdWorkerOutcome outcome)
    {
        _ = TryClose(outbound);
        var settled = outcome.Observation is ColdWorkerObservation.Completed or ColdWorkerObservation.Rejected;
        var exited = settled && await WaitForExitAsync(process, request.ExitTimeout).ConfigureAwait(false);
        if (!exited)
        {
            _ = Kill(process);
            exited = await WaitForExitAsync(process, request.TerminationTimeout).ConfigureAwait(false);
        }
        int? exitCode = null;
        if (exited)
        {
            try { exitCode = process.ExitCode; }
            catch (InvalidOperationException) { exitCode = null; }
        }

        var drained = await Task.WhenAny(stderrPump, Task.Delay(request.DiagnosticsDrainTimeout)).ConfigureAwait(false) == stderrPump;
        var (text, truncated) = stderr.Seal();
        var released = drained;
        if (!drained)
        {
            stderrRelease.Cancel();
            released = await Task.WhenAny(stderrPump, Task.Delay(request.DiagnosticsDrainTimeout)).ConfigureAwait(false) == stderrPump;
        }
        // The parent's ends of the pipes, closed explicitly: disposing the process leaves streams the
        // caller has read open. A read the platform could not cancel keeps its handle until it
        // returns; DiagnosticsReleased says so.
        _ = TryClose(diagnostics);
        _ = TryClose(control);
        process.Dispose();
        try { request.OnProcessCompleted?.Invoke(exited && drained); } catch { }

        return outcome with
        {
            ProcessExitCode = exitCode,
            ProcessExited = exited,
            StandardError = text,
            StandardErrorTruncated = truncated || !drained,
            StandardErrorComplete = drained && !truncated,
            DiagnosticsReleased = released,
            DiagnosticsEnded = drained,
        };
    }

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan bound)
    {
        using var wait = new CancellationTokenSource(bound);
        try
        {
            await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private sealed class StageBox
    {
        public Stage Value { get; set; } = Stage.BeforeWrite;
    }

    private static async Task<ColdWorkerOutcome> ExchangeAsync(
        ColdWorkerLaunchRequest request, IWorkerDeliveryGate gate, WorkerGateCapacity capacity, WorkerExecutableSelection executable, Process process,
        WorkerServiceListener? service, byte[] assignmentBody, Stream control, Stream outbound, StageBox stage, CancellationToken writeRelease,
        CancellationToken cancellationToken)
    {
        var assignment = request.Assignment;

        // Ready: a valid hello from this build, within the startup timeout.
        var hello = await WorkerFrameCodec.ReadAsync(control, WorkerProtocolConstants.HelloMaximumBytes,
            request.StartupTimeout, cancellationToken).ConfigureAwait(false);
        if (hello.Status != WorkerFrameReadStatus.Frame)
            return new(ColdWorkerObservation.NotDelivered, ColdWorkerReasons.HelloInvalid);
        try
        {
            var frame = WorkerHelloFrame.Parse(hello.Body!);
            if (frame.Protocol != WorkerProtocolConstants.ProtocolVersion)
                return new(ColdWorkerObservation.NotDelivered, ColdWorkerReasons.HelloInvalid);
            if (!string.Equals(frame.Build, request.ExpectedBuild, StringComparison.Ordinal))
                return new(ColdWorkerObservation.NotDelivered, ColdWorkerReasons.WorkerBuildMismatch);
        }
        catch (WorkerProtocolException)
        {
            return new(ColdWorkerObservation.NotDelivered, ColdWorkerReasons.HelloInvalid);
        }
        // The runtime has loaded the worker's assembly by now: it must be the file selected.
        if (!executable.HasMappedAssembly(process))
            return new(ColdWorkerObservation.NotDelivered, ColdWorkerReasons.WorkerIdentityMismatch);

        // DeliveryPossible: only the durable gate (this subsystem) may authorize the first byte (AT-C5A,
        // AT-C5B). The launcher's own monotonic deadline bounds the whole step, capacity wait included.
        var invocation = Guid.NewGuid();
        var budget = GateBudget(request.GateTimeout);
        var decision = new ColdWorkerDeliveryDecision(
            Stopwatch.GetTimestamp() + (long)(budget.TotalSeconds * Stopwatch.Frequency),
            invocation, outbound, () => stage.Value = Stage.WriteStarted);
        var verdict = await DecideDeliveryAsync(budget, gate, capacity, assignment, decision, cancellationToken).ConfigureAwait(false);
        switch (verdict)
        {
            case DeliveryVerdict.Cancelled:
                cancellationToken.ThrowIfCancellationRequested();
                return new(ColdWorkerObservation.NotDelivered, ColdWorkerReasons.Cancelled);
            case DeliveryVerdict.TimedOut:
                return new(ColdWorkerObservation.NotDelivered, ColdWorkerReasons.DeliveryGateTimeout);
            case DeliveryVerdict.Refused:
                return new(ColdWorkerObservation.NotDelivered, ColdWorkerReasons.DeliveryRefused);
            case DeliveryVerdict.Pending:
                return new(ColdWorkerObservation.NotDelivered, ColdWorkerReasons.DeliveryGateSaturated);
        }
        // The decision to write has won (and marked the write started): the single-use authority for
        // this invocation and channel is the only way to the first byte.
        if (decision.TakeWriteAuthority() is not { } authority || !authority.TryConsume(invocation, outbound))
            return new(ColdWorkerObservation.DeliveryUncertain);

        // From the write decision on, nothing proves non-delivery any more (stage is WriteStarted).
        Task write;
        try
        {
            write = WriteAndEndAsync(outbound, assignmentBody, writeRelease);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return new(ColdWorkerObservation.DeliveryUncertain);
        }
        var writeBound = Task.Delay(request.DeliveryTimeout, cancellationToken);
        if (await Task.WhenAny(write, writeBound).ConfigureAwait(false) != write)
        {
            // A worker that never reads blocks the write; the kill in teardown releases it.
            Observe(write);
            cancellationToken.ThrowIfCancellationRequested();
            return new(ColdWorkerObservation.DeliveryUncertain, ColdWorkerReasons.DeliveryWriteTimeout);
        }
        if (write.IsFaulted)
        {
            Observe(write);
            return new(ColdWorkerObservation.DeliveryUncertain);
        }

        // accepted or rejected, correlated to this attempt.
        var report = await ReadReportAsync(control, WorkerProtocolConstants.RejectedMaximumBytes, request.AcceptanceTimeout,
            cancellationToken).ConfigureAwait(false);
        if (report is null)
            return new(ColdWorkerObservation.DeliveryUncertain);
        if (report.Kind == WorkerProtocolConstants.KindRejected
            && Matches(report.Correlation, assignment, WorkerProtocolConstants.PhaseDeliveryPossible, 1))
        {
            // Rejected settles the attempt only as the last thing the worker says.
            return await EndsCleanlyAsync(control, request, cancellationToken).ConfigureAwait(false)
                ? new(ColdWorkerObservation.Rejected, RejectionCode: report.RejectionCode)
                {
                    RejectionSha256 = WorkerExecutionBindings.Sha256(report.Serialize())
                }
                : new(ColdWorkerObservation.DeliveryUncertain, ColdWorkerReasons.TerminalUnconfirmed);
        }
        if (report.Kind != WorkerProtocolConstants.KindAccepted
            || !Matches(report.Correlation, assignment, WorkerProtocolConstants.PhaseAccepted, 1))
            return new(ColdWorkerObservation.DeliveryUncertain);

        // Accepted: the worker may now execute; only a valid correlated result settles it.
        stage.Value = Stage.Accepted;
        if (service is null || request.ServiceChannel is not { } serve)
            return await ReadResultAsync(request, control, cancellationToken).ConfigureAwait(false);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var serving = ServeAsync(service, process.Id, serve, stop.Token);
        try
        {
            var outcome = await ReadResultAsync(request, control, cancellationToken).ConfigureAwait(false);
            // The worker closes the service channel before it reports, so by now serving has ended or is about to.
            return outcome.Observation != ColdWorkerObservation.Completed || await EndsWithinAsync(serving, request.ExitTimeout).ConfigureAwait(false)
                ? outcome
                : new(ColdWorkerObservation.AcceptedNoResult, ColdWorkerReasons.ServiceSessionUnsettled);
        }
        finally
        {
            // No operation starts after this point, whatever ended the exchange.
            await stop.CancelAsync().ConfigureAwait(false);
            await EndsWithinAsync(serving, request.TerminationTimeout).ConfigureAwait(false);
        }
    }

    /// <summary>Serves the launched process's service channel. False when its operations cannot be taken as settled; never throws.</summary>
    private static async Task<bool> ServeAsync(
        WorkerServiceListener service, int workerProcessId, Func<Stream, CancellationToken, Task<bool>> serve, CancellationToken stop)
    {
        try
        {
            var channel = await service.AcceptAsync(workerProcessId, stop).ConfigureAwait(false);
            await using (channel.ConfigureAwait(false))
                return await serve(channel, stop).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!stop.IsCancellationRequested)
                Trace.TraceWarning($"A worker's service channel failed: {ex.GetType().Name}.");
            return false;
        }
    }

    private static async Task<bool> EndsWithinAsync(Task<bool> serving, TimeSpan bound) =>
        await Task.WhenAny(serving, Task.Delay(bound)).ConfigureAwait(false) == serving && await serving.ConfigureAwait(false);

    private static async Task<ColdWorkerOutcome> ReadResultAsync(
        ColdWorkerLaunchRequest request, Stream control, CancellationToken cancellationToken)
    {
        var assignment = request.Assignment;
        var result = await ReadReportAsync(control, WorkerProtocolConstants.ResultMaximumBytes, request.ResultTimeout,
            cancellationToken).ConfigureAwait(false);
        if (result is null || result.Kind != WorkerProtocolConstants.KindResult
            || !Matches(result.Correlation, assignment, WorkerProtocolConstants.PhaseAccepted, 2))
            return new(ColdWorkerObservation.AcceptedNoResult);
        if (!await EndsCleanlyAsync(control, request, cancellationToken).ConfigureAwait(false))
            return new(ColdWorkerObservation.AcceptedNoResult, ColdWorkerReasons.TerminalUnconfirmed);
        return new(ColdWorkerObservation.Completed, ResultExitCode: result.ExitCode, ResultEnvelopeJson: result.EnvelopeJson,
            ResultAudit: result.Audit)
        {
            ResultState = result.State,
            ResultSha256 = WorkerExecutionBindings.Sha256(result.Serialize())
        };
    }

    /// <summary>
    /// Settles the launch's local delivery decision: <see cref="DeliveryVerdict.Pending"/> means no gate
    /// slot was free in time and the gate was never called. The gate runs on a thread of its own
    /// holding a capacity slot (<see cref="WorkerGateInvocation"/>) until its underlying invocation and
    /// the launcher's cleanup of it have both ended; its answer, the local deadline and the caller's
    /// cancellation race only inside <see cref="ColdWorkerDeliveryDecision"/>. The gate's token is
    /// cancelled from the thread pool after the launcher has stopped waiting, so callbacks registered on
    /// it run there, never on the launcher's or the caller's thread, and the launch returns without
    /// waiting for them; the slot is held until they have all ended.
    /// </summary>
    private static async Task<DeliveryVerdict> DecideDeliveryAsync(
        TimeSpan budget, IWorkerDeliveryGate gate, WorkerGateCapacity capacity, WorkerAssignment assignment,
        ColdWorkerDeliveryDecision decision, CancellationToken cancellationToken)
    {
        await using var expiry = new Timer(static state => ((ColdWorkerDeliveryDecision)state!).Expire(), decision,
            budget, Timeout.InfiniteTimeSpan);
        using var cancelled = cancellationToken.UnsafeRegister(static state => ((ColdWorkerDeliveryDecision)state!).Cancel(), decision);

        var lease = await capacity.TryAcquireAsync(budget, cancellationToken).ConfigureAwait(false);
        if (lease is null) return DeliveryVerdict.Pending;
        if (decision.Verdict != DeliveryVerdict.Pending)
        {
            // Expired or cancelled while waiting for a slot: the gate is not called.
            lease.Release();
            return decision.Verdict;
        }

        // The invocation owns the slot and the gate's token source until both the gate's own invocation
        // and the launcher's cleanup of it have ended (AT-C5B): the last of the two frees them.
        var invocationLifetime = new WorkerGateInvocation(lease, new CancellationTokenSource());
        var binding = new WorkerAttemptBinding(assignment.AttemptId, assignment.AssignmentId);
        var gateToken = invocationLifetime.Token;
        var underlying = Task.Factory.StartNew(() => gate.TryEnterDeliveryPossibleAsync(binding, gateToken), CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).Unwrap();
        // The answer is offered to the decision; then the gate's own invocation counts as ended,
        // whatever the launch did meanwhile.
        _ = underlying.ContinueWith(static (task, state) =>
            {
                var (owner, lifetime) = ((ColdWorkerDeliveryDecision, WorkerGateInvocation))state!;
                try
                {
                    owner.Answer(task.IsCompletedSuccessfully && task.Result);
                }
                finally
                {
                    _ = task.Exception;
                    lifetime.UnderlyingEnded();
                }
            }, (decision, invocationLifetime), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        var verdict = await decision.Settled.ConfigureAwait(false);
        if (verdict is DeliveryVerdict.TimedOut or DeliveryVerdict.Cancelled)
        {
            // The gate's callbacks run on this pool thread, never the launcher's or the caller's: the
            // launch returns now, and the slot stays held until they have all ended.
            ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                var (lifetime, owner) = ((WorkerGateInvocation, WorkerGateCapacity))state!;
                try
                {
                    lifetime.Cancel();
                }
                catch (AggregateException)
                {
                    // The gate's own callbacks threw; counted, never surfaced to the launch.
                    owner.RecordCallbackFault();
                }
                finally
                {
                    // Every callback has run by now; one that never returns keeps this pool thread,
                    // the source and the slot.
                    lifetime.CleanupEnded();
                }
            }, (invocationLifetime, capacity), preferLocal: false);
        }
        else
        {
            // Only the gate's ended invocation settles a write or a refusal: nothing signals its token.
            invocationLifetime.CleanupEnded();
        }
        return verdict;
    }

    /// <summary>The gate budget, clamped to what a timer accepts (zero to about 49 days).</summary>
    private static TimeSpan GateBudget(TimeSpan requested) =>
        requested < TimeSpan.Zero ? TimeSpan.Zero
        : requested > MaximumGateBudget ? MaximumGateBudget
        : requested;

    private static readonly TimeSpan MaximumGateBudget = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private static async Task WriteAndEndAsync(Stream outbound, byte[] assignmentBody, CancellationToken release)
    {
        await WorkerFrameCodec.WriteAsync(outbound, assignmentBody, WorkerProtocolConstants.AssignmentMaximumBytes, release)
            .ConfigureAwait(false);
        // Exactly one assignment: end the worker's input.
        await outbound.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>A terminal frame counts only when the control stream then ends cleanly, in time.</summary>
    private static async Task<bool> EndsCleanlyAsync(Stream control, ColdWorkerLaunchRequest request, CancellationToken cancellationToken) =>
        await WorkerFrameCodec.ExpectEndOfStreamAsync(control, request.ExitTimeout, cancellationToken).ConfigureAwait(false)
        == WorkerStreamEnd.EndOfStream;

    /// <summary>Observes an abandoned task's eventual fault so it is never unobserved.</summary>
    private static void Observe(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private static async Task<WorkerReportFrame?> ReadReportAsync(Stream control, int maximum, TimeSpan deadline, CancellationToken cancellationToken)
    {
        var read = await WorkerFrameCodec.ReadAsync(control, maximum, deadline, cancellationToken).ConfigureAwait(false);
        if (read.Status != WorkerFrameReadStatus.Frame) return null;
        try
        {
            return WorkerReportFrame.Parse(read.Body!);
        }
        catch (WorkerProtocolException)
        {
            return null;
        }
    }

    private static bool Matches(WorkerFrameCorrelation? correlation, WorkerAssignment assignment, string phase, long sequence) =>
        correlation is { } value
        && value.AttemptId == assignment.AttemptId
        && value.AssignmentId == assignment.AssignmentId
        && string.Equals(value.Phase, phase, StringComparison.Ordinal)
        && value.Sequence == sequence;

    private static ProcessStartInfo BuildStartInfo(
        ColdWorkerLaunchRequest request, WorkerExecutableSelection executable, string? serviceAddress)
    {
        var psi = new ProcessStartInfo(executable.LaunchFileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = executable.Root,
        };
        // The command takes no options: every input is in the assignment.
        psi.ArgumentList.Add(WorkerProtocolConstants.WorkerCommand);

        ProcessJobExecutor.RemoveInheritedParentSecrets(psi);
        // v1 transport variables never reach a v2 worker.
        foreach (var name in new[]
                 {
                     ProcessJobExecutor.OrchestratorWorkerEnvironmentName,
                     ETL_SQL.Core.Governance.ProcessCallerIdentityEnvelope.EnvRequired,
                     ETL_SQL.Core.Governance.ProcessCallerIdentityEnvelope.EnvFile,
                     ETL_SQL.Core.Governance.ProcessCallerIdentityEnvelope.EnvJobId,
                     ETL_SQL.Core.Governance.ProcessCallerIdentityEnvelope.EnvKey,
                 })
            psi.Environment.Remove(name);
        foreach (var (name, value) in request.AdditionalEnvironment)
            psi.Environment[name] = value;
        // Set last, from the parent's own assignment: nothing in AdditionalEnvironment can replace the marker
        //.
        psi.Environment[WorkerProtocolConstants.ProtocolMarkerEnvironmentName] = WorkerLaunchMarker.For(request.Assignment).Format();
        // Likewise the service channel's address: this launch's own, or none.
        psi.Environment.Remove(WorkerServiceConstants.AddressEnvironmentName);
        if (serviceAddress is not null) psi.Environment[WorkerServiceConstants.AddressEnvironmentName] = serviceAddress;
        return psi;
    }

    /// <summary>Ends the worker and its descendants; false when it had already exited.</summary>
    private static bool Kill(Process process)
    {
        try
        {
            if (process.HasExited) return false;
            process.Kill(entireProcessTree: true);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Closes the parent's end of one of the worker's pipes; false when the pipe was already broken.</summary>
    private static bool TryClose(Stream stream)
    {
        try
        {
            stream.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Drains a stream, keeping at most a bounded prefix. <see cref="Seal"/> takes the
    /// text at the drain deadline; anything the pump reads afterwards is discarded.
    /// </summary>
    private sealed class BoundedCapture(int limit)
    {
        private readonly MemoryStream _kept = new();
        private readonly Lock _gate = new();
        private bool _sealed;
        private bool _truncated;

        public (string Text, bool Truncated) Seal()
        {
            lock (_gate)
            {
                _sealed = true;
                return (System.Text.Encoding.UTF8.GetString(_kept.GetBuffer(), 0, (int)_kept.Length), _truncated);
            }
        }

        /// <summary>Reads to the end of <paramref name="stream"/>, or until <paramref name="release"/> ends the read.</summary>
        public async Task PumpAsync(Stream stream, CancellationToken release)
        {
            var buffer = new byte[8192];
            try
            {
                int read;
                while ((read = await stream.ReadAsync(buffer, release).ConfigureAwait(false)) > 0)
                {
                    lock (_gate)
                    {
                        if (_sealed) continue;
                        var room = Math.Max(0, limit - (int)_kept.Length);
                        if (room > 0) _kept.Write(buffer, 0, Math.Min(room, read));
                        if (read > room) _truncated = true;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // The stream broke before its end: what was captured is kept and marked incomplete.
                lock (_gate) _truncated = true;
            }
        }
    }
}
