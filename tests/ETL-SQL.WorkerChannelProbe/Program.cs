using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance.WorkerProtocol;

namespace ETL_SQL.WorkerChannelProbe;

/// <summary>
/// <c>probe</c>: take the control channel, write a <c>ready</c> frame, start a grandchild that
/// inherits this process's standard handles, wait for one frame from the parent, answer with the
/// grandchild's process id and exit while the grandchild still runs.
/// <c>grandchild</c>: write to standard output, read standard input to its end, report both on
/// standard output, then stay alive until the test process ends (the test kills it sooner), so the
/// test can observe that a live descendant holds no control pipe.
/// <c>worker</c>: a non-cooperative v2 worker for launcher tests (see <see cref="FakeWorker"/>).
/// </summary>
internal static class Program
{
    private const int FrameLimit = 1024;

    private static async Task<int> Main(string[] args)
    {
        // The launcher starts every worker with exactly "worker"; the behavior comes from the environment.
        if (args is [WorkerProtocolConstants.WorkerCommand])
            return await FakeWorker.RunAsync();
        if (args is ["stderr-writer", var writerTestPid, var writerMarker])
            return StderrWriter(int.Parse(writerTestPid, System.Globalization.CultureInfo.InvariantCulture), writerMarker);
        if (args.Length != 2 || !int.TryParse(args[1], System.Globalization.CultureInfo.InvariantCulture, out var testProcessId))
            return 64;
        if (args[0] == "grandchild")
            return Grandchild(testProcessId);
        if (args[0] != "probe")
            return 64;

        using var channel = WorkerControlChannel.TakeOwnership();
        // Managed standard output now reaches standard error, never the channel.
        Console.WriteLine("probe-console-out");

        await WorkerFrameCodec.WriteAsync(channel.Output, Encoding.UTF8.GetBytes("ready"), FrameLimit, CancellationToken.None);

        var grandchild = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            ArgumentList = { "grandchild", testProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) },
        })!;

        var go = await WorkerFrameCodec.ReadAsync(channel.Input, FrameLimit, TimeSpan.FromSeconds(30), CancellationToken.None);
        if (go.Status != WorkerFrameReadStatus.Frame || Encoding.UTF8.GetString(go.Body!) != "go")
            return 65;
        await WorkerFrameCodec.WriteAsync(channel.Output,
            Encoding.UTF8.GetBytes("grandchild:" + grandchild.Id), FrameLimit, CancellationToken.None);
        return 0;
    }

    internal static int Grandchild(int testProcessId)
    {
        Console.Out.WriteLine("grandchild-console-out");
        Console.Out.Flush();
        // The null device: end of input at once, never a byte of the parent's assignment.
        var input = Console.OpenStandardInput().ReadByte();
        Console.Out.WriteLine(input == -1 ? "grandchild-stdin-eof" : "grandchild-stdin-data");
        Console.Out.Flush();
        StayAlive(testProcessId);
        return 0;
    }

    /// <summary>
    /// <c>stderr-writer</c>: a descendant holding the inherited diagnostic stream that keeps writing to
    /// it. It records in <paramref name="marker"/> when a write fails, which shows that the parent's
    /// read end of that stream was released. Bound to the test process like the grandchild.
    /// </summary>
    internal static int StderrWriter(int testProcessId, string marker)
    {
        File.WriteAllText(marker + ".pid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var test = Process.GetProcessById(testProcessId);
        // The raw handle, not the console stream: the console stream ignores a broken pipe.
        using var stderr = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(
            OperatingSystem.IsWindows() ? GetStdHandle(-12) : (IntPtr)2, ownsHandle: false), FileAccess.Write, 1);
        var line = Encoding.ASCII.GetBytes("descendant-diagnostic" + Environment.NewLine);
        // flaky-wait-budget-ok: an upper bound on a descendant the test expects to stop within seconds, when its first write fails; it only keeps an orphan from living forever
        var deadline = DateTime.UtcNow.AddMinutes(5);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                stderr.Write(line);
                stderr.Flush();
            }
            catch (IOException)
            {
                File.WriteAllText(marker, "released");
                return 0;
            }
            // Paced by the test process: a write every 100 ms until it ends.
            if (test.WaitForExit(100)) return 0;
        }
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int standardHandle);

    /// <summary>Lifetime bound to the test process, so a crashed test never leaves this behind for long.</summary>
    internal static void StayAlive(int testProcessId)
    {
        using var test = Process.GetProcessById(testProcessId);
        test.WaitForExit(TimeSpan.FromMinutes(5));
    }
}

/// <summary>
/// A v2 worker that speaks the protocol and then misbehaves in one fixed way, chosen by
/// <c>ETLSQL_FAKE_WORKER</c>. It takes the control channel exactly as the real worker does, so
/// what it starts inherits no control pipe. It writes its own process id to
/// <c>ETLSQL_FAKE_MARKER</c>, so the test can see which binary ran and kill it if needed.
/// </summary>
internal static class FakeWorker
{
    internal static async Task<int> RunAsync()
    {
        var behavior = Environment.GetEnvironmentVariable("ETLSQL_FAKE_WORKER") ?? string.Empty;
        var build = Environment.GetEnvironmentVariable("ETLSQL_FAKE_BUILD") ?? string.Empty;
        var testProcessId = int.Parse(Environment.GetEnvironmentVariable("ETLSQL_FAKE_TEST_PID") ?? "0",
            System.Globalization.CultureInfo.InvariantCulture);
        if (Environment.GetEnvironmentVariable("ETLSQL_FAKE_MARKER") is { Length: > 0 } marker)
            await File.WriteAllTextAsync(marker, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        using var channel = WorkerControlChannel.TakeOwnership();
        await WorkerFrameCodec.WriteAsync(channel.Output,
            new WorkerHelloFrame(WorkerProtocolConstants.ProtocolVersion, build).Serialize(),
            WorkerProtocolConstants.HelloMaximumBytes);

        if (behavior == "never-read")
        {
            // Never reads the assignment: a parent writing more than the pipe holds blocks.
            Program.StayAlive(testProcessId);
            return 0;
        }

        var read = await WorkerFrameCodec.ReadAsync(channel.Input, WorkerProtocolConstants.AssignmentMaximumBytes, TimeSpan.FromMinutes(2));
        if (read.Status != WorkerFrameReadStatus.Frame || WorkerAssignmentReader.TryReadCorrelation(read.Body!) is not { } ids)
            return 70;

        switch (behavior)
        {
            case "complete":
                // Cooperative: accepted, result, then the channel ends cleanly.
                await Report(channel, WorkerReportFrame.Accepted(ids.AttemptId, ids.AssignmentId));
                await Report(channel, WorkerReportFrame.Result(ids.AttemptId, ids.AssignmentId, 0, null, WorkerAuditReport.Clean));
                return 0;
            case "trailing-after-result":
                await Report(channel, WorkerReportFrame.Accepted(ids.AttemptId, ids.AssignmentId));
                await Report(channel, WorkerReportFrame.Result(ids.AttemptId, ids.AssignmentId, 0, null, WorkerAuditReport.Clean));
                await channel.Output.WriteAsync(new byte[] { 0, 0, 0, 1, (byte)'x' });
                await channel.Output.FlushAsync();
                return 0;
            case "trailing-after-rejected":
                await Report(channel, WorkerReportFrame.Rejected(WorkerRejectionCode.Configuration, ids.AttemptId, ids.AssignmentId));
                await channel.Output.WriteAsync(new byte[] { 0, 0, 0, 1, (byte)'x' });
                await channel.Output.FlushAsync();
                return 2;
            case "accept-then-hang":
                await Report(channel, WorkerReportFrame.Accepted(ids.AttemptId, ids.AssignmentId));
                Program.StayAlive(testProcessId);
                return 0;
            case "result-then-hang":
                // A correlated result, then the channel is held open: no end of stream follows.
                await Report(channel, WorkerReportFrame.Accepted(ids.AttemptId, ids.AssignmentId));
                await Report(channel, WorkerReportFrame.Result(ids.AttemptId, ids.AssignmentId, 0, null, WorkerAuditReport.Clean));
                Program.StayAlive(testProcessId);
                return 0;
            case "stderr-held":
                // A descendant keeps the diagnostic stream open after this worker exits.
                await Report(channel, WorkerReportFrame.Accepted(ids.AttemptId, ids.AssignmentId));
                await Report(channel, WorkerReportFrame.Result(ids.AttemptId, ids.AssignmentId, 0, null, WorkerAuditReport.Clean));
                using (var descendant = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = false,
                    ArgumentList = { "grandchild", testProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                })!)
                {
                    // The test ends the descendant itself; the launcher only bounds its wait for it.
                    if (Environment.GetEnvironmentVariable("ETLSQL_FAKE_MARKER") is { Length: > 0 } descendantMarker)
                        await File.WriteAllTextAsync(descendantMarker + ".descendant",
                            descendant.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                return 0;
            case "stderr-held-writing":
                // A descendant keeps the diagnostic stream open and writing after this worker exits.
                await Report(channel, WorkerReportFrame.Accepted(ids.AttemptId, ids.AssignmentId));
                await Report(channel, WorkerReportFrame.Result(ids.AttemptId, ids.AssignmentId, 0, null, WorkerAuditReport.Clean));
                using (Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = false,
                    ArgumentList =
                    {
                        "stderr-writer", testProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        Environment.GetEnvironmentVariable("ETLSQL_FAKE_RELEASE_MARKER") ?? string.Empty,
                    },
                })!)
                {
                }
                return 0;
            default:
                return 71;
        }
    }

    private static Task Report(WorkerControlChannel channel, WorkerReportFrame frame) =>
        WorkerFrameCodec.WriteAsync(channel.Output, frame.Serialize(), frame.MaximumBytes);
}
