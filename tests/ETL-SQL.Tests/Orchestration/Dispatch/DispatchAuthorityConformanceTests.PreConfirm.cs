using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

public abstract partial class DispatchAuthorityConformanceTests
{
    [Fact]
    public async Task COLD_ParentPipeLossAfterHelloLeavesARecoverableUndeliveredAttempt()
    {
        await using var env = await NewEnvironmentAsync();
        await ActivateColdAsync(env);
        var job = await env.CreateJobAsync("cold-after-hello", maxRetries: 2);
        var fence = await env.LeaseAsync(job);
        var admit = await env.AdmitAsync(job, fence);
        var launch = new ColdLaunch(admit.AttemptId, admit.AssignmentId, "launch", "owner-a", fence, Binding);
        var reserved = await env.Store.ReserveColdAsync(launch, "node-a#1");
        Ack(reserved);
        var reservation = reserved.Value!;
        var marker = new WorkerLaunchMarker(WorkerExecutionBindings.ClaimsVersion, admit.OccurrenceId,
            Guid.ParseExact(admit.AttemptId, "N"), Guid.ParseExact(admit.AssignmentId, "N"), Binding);

        // Model the two observable consequences of parent loss, control EOF and no renewal.
        await ObserveEmptyWorkerExitAsync(marker);
        Refused(await env.Store.RecoverJobAsync(job), DispatchCodes.LeaseHeld);
        await env.ExecAsync("UPDATE jobs SET dd_lease_expires_us = 1 WHERE id = @j;", ("@j", job));
        var recovered = await env.Store.RecoverJobAsync(job);
        Ack(recovered);
        Assert.Equal(1, recovered.Value);
        Assert.Equal(AttemptPhases.ClosedUndelivered, await PhaseAsync(env, admit.AttemptId));
        Assert.Equal("Closed", await env.TextAsync(
            "SELECT state FROM dispatch_reservations WHERE reservation_id = @r;", ("@r", reservation.ReservationId)));
        Assert.Equal(0, await OpenHoldsOfAsync(env, job));
        Assert.Equal(1, await env.CountAsync("""
            SELECT COUNT(*) FROM producers WHERE attempt_id = @a AND producer_id = @p
              AND producer_kind = 'cold-launcher' AND local_retired_at_us IS NULL;
            """, ("@a", admit.AttemptId), ("@p", reservation.ProducerId)));
        Refused(await env.Store.ConfirmColdDeliveryAsync(launch, reservation.ReservationId, env.Node), DispatchCodes.WrongPhase);
        var again = await env.Store.RecoverJobAsync(job);
        Ack(again);
        Assert.Equal(0, again.Value);
    }

    private static async Task ObserveEmptyWorkerExitAsync(WorkerLaunchMarker marker)
    {
        var limit = TimeSpan.FromSeconds(30);
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, WorkerExecutableSelection.ApphostFileName))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(WorkerProtocolConstants.WorkerCommand);
        ProcessJobExecutor.RemoveInheritedParentSecrets(start);
        start.Environment[WorkerProtocolConstants.ProtocolMarkerEnvironmentName] = marker.Format();
        using var worker = Process.Start(start)!;
        try
        {
            var error = worker.StandardError.ReadToEndAsync();
            var output = worker.StandardOutput.BaseStream;
            var hello = await WorkerFrameCodec.ReadAsync(output, WorkerProtocolConstants.HelloMaximumBytes, limit);
            Assert.Equal(WorkerFrameReadStatus.Frame, hello.Status);
            Assert.Equal(WorkerProtocolConstants.ProtocolVersion, WorkerHelloFrame.Parse(hello.Body!).Protocol);
            worker.StandardInput.Close();
            var answer = await WorkerFrameCodec.ReadAsync(output, WorkerProtocolConstants.ResultMaximumBytes, limit);
            Assert.Equal(WorkerFrameReadStatus.Frame, answer.Status);
            var rejection = WorkerReportFrame.Parse(answer.Body!);
            Assert.Equal(WorkerProtocolConstants.KindRejected, rejection.Kind);
            Assert.Null(rejection.Correlation);
            Assert.Equal(WorkerProtocolException.Format(WorkerRejectionCode.Frame), rejection.RejectionCode);
            using var timeout = new CancellationTokenSource(limit);
            await worker.WaitForExitAsync(timeout.Token);
            Assert.Equal(2, worker.ExitCode);
            await error.WaitAsync(limit);
        }
        finally
        {
            if (!worker.HasExited) worker.Kill(entireProcessTree: true);
        }
    }
}
