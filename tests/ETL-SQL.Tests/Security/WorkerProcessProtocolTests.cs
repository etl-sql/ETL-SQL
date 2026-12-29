using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// this subsystem end to end: the real <c>ETL-SQL worker</c> executable behind a hostile parent
/// harness and behind the dormant <see cref="ColdWorkerLauncher"/>, plus the channel probe
///. Synthetic values only; every process is killed
/// on exit.
/// </summary>
[Collection(WorkerProcessProtocolCollection.Name)]
public sealed class WorkerProcessProtocolTests : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(90);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-at-" + Guid.NewGuid().ToString("N"));
    private readonly System.Collections.Concurrent.ConcurrentBag<Process> _processes = [];
    private readonly ITestOutputHelper _output;

    public WorkerProcessProtocolTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        _worker?.Dispose();
        foreach (var process in _processes)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _output.WriteLine($"cleanup: process already gone ({ex.GetType().Name})");
            }
            process.Dispose();
        }
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _output.WriteLine($"cleanup: temporary directory kept ({ex.GetType().Name})");
        }
    }

    private static string WorkerExecutable => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ETL-SQL.exe" : "ETL-SQL");

    private static string ProbeExecutable =>
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "etl-sql-worker-channel-probe.exe" : "etl-sql-worker-channel-probe");

    private WorkerExecutableSelection? _worker;

    /// <summary>The real worker in the test output directory, selected and held as the service would (contract).</summary>
    private WorkerExecutableSelection Worker => _worker ??= WorkerExecutableSelection.Resolve(AppContext.BaseDirectory);

    // ── fixtures ────────────────────────────────────────────────────────────────────────────────

    private const string Script = "SELECT 1 AS Val;\n";

    private (string Path, byte[] Bytes) WriteScript(string text = Script, string name = "job.etlsql")
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = Encoding.UTF8.GetBytes(text);
        File.WriteAllBytes(path, bytes);
        return (path, bytes);
    }

    private WorkerRoute Route(string scriptPath, byte[] bytes, string? tenant = null, string? envelopePath = null, string? key = null) => new()
    {
        Scope = tenant is null ? WorkerRouteScope.Unscoped : WorkerRouteScope.ForTenant(tenant),
        Identity = tenant is null ? null : new ExecutionIdentity { EffectiveUser = "synthetic-user", RealUser = "synthetic-user", IsAdmin = false, TenantId = tenant },
        JobName = "synthetic-job",
        AttemptId = Guid.NewGuid(),
        OccurrenceId = WorkerTestBindings.OccurrenceId,
        ScriptPath = scriptPath,
        ScriptBytes = bytes,
        EnvelopePath = envelopePath,
        EnvelopeBytes = WorkerTestBindings.EnvelopeBytesAt(envelopePath),
        IdentityKey = key,
    };

    /// <summary>The parent's own inputs: sessions under this test's directory, grants required.</summary>
    private WorkerIssuanceContext Context() => new()
    {
        Policy = EffectiveEnterprisePolicy.Standalone,
        ServiceRequiresToolUseGrants = true,
        ParentConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Session:Root"] = Path.Combine(_dir, "sessions"),
            ["Session:TenantRoot"] = Path.Combine(_dir, "tenant-root"),
        }).Build(),
        Layers = [],
    };

    private WorkerAssignment Assignment(WorkerRoute route) =>
        WorkerAssignmentFactory.Create(route, Context(), DateTimeOffset.UtcNow);

    private WorkerAssignment HostAssignment(out string scriptPath, string text = Script)
    {
        var (path, bytes) = WriteScript(text);
        scriptPath = path;
        return Assignment(Route(path, bytes));
    }

    /// <summary>A tenant assignment with a signed per-run envelope written beside the script.</summary>
    private WorkerAssignment TenantAssignment(string assignmentTenant, string envelopeTenant, string? envelopeJob = "synthetic-job",
        byte[]? envelopeScript = null)
    {
        var (path, bytes) = WriteScript();
        var key = ProcessCallerIdentityEnvelope.CreateRunKey();
        var identity = new ExecutionIdentity { EffectiveUser = "synthetic-user", RealUser = "synthetic-user", IsAdmin = false, TenantId = envelopeTenant };
        var envelopePath = Path.Combine(_dir, "caller.tok");
        File.WriteAllText(envelopePath, ProcessCallerIdentityEnvelope.Create(identity, envelopeJob,
            ProcessCallerIdentityEnvelope.ComputeScriptHash(envelopeScript ?? bytes), key));
        return Assignment(Route(path, bytes, assignmentTenant, envelopePath, key));
    }

    private sealed class Gate(bool permit) : IWorkerDeliveryGate
    {
        public int Calls;
        public Task<bool> TryEnterDeliveryPossibleAsync(WorkerAttemptBinding binding, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(permit);
        }
    }

    private sealed class ThrowingGate : IWorkerDeliveryGate
    {
        public Task<bool> TryEnterDeliveryPossibleAsync(WorkerAttemptBinding binding, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("synthetic gate failure");
    }

    private ColdWorkerLaunchRequest Request(WorkerAssignment assignment, WorkerLaunchMode mode = WorkerLaunchMode.LocalProcess) => new()
    {
        Executable = Worker,
        Assignment = assignment,
        Mode = mode,
        ExpectedBuild = Worker.Build,
        StartupTimeout = Generous,
        AcceptanceTimeout = Generous,
        ResultTimeout = TimeSpan.FromMinutes(3),
    };

    // ── hostile parent harness ──────────────────────────────────────────────────────────────────

    private sealed record RawRun(int ExitCode, IReadOnlyList<byte[]> Frames, WorkerFrameReadStatus Last, string StandardError);

    private Process StartRaw(string executable, IEnumerable<string> args, bool marker = true, string? markerValue = null)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = _dir,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        if (marker) psi.Environment[WorkerProtocolConstants.ProtocolMarkerEnvironmentName] = markerValue ?? WorkerTestBindings.MarkerForBody([]);
        var process = Process.Start(psi)!;
        _processes.Add(process);
        return process;
    }

    /// <summary>
    /// Starts <c>ETL-SQL worker</c>, reads <c>hello</c>, writes <paramref name="input"/> verbatim,
    /// closes its input (unless told not to) and collects every frame until end of stream.
    /// </summary>
    private async Task<RawRun> RunRawAsync(byte[] input, bool closeInput = true)
    {
        var process = StartRaw(WorkerExecutable, [WorkerProtocolConstants.WorkerCommand], markerValue: WorkerTestBindings.MarkerForBody(input));
        var stderr = process.StandardError.ReadToEndAsync();
        var control = process.StandardOutput.BaseStream;
        var frames = new List<byte[]>();

        var hello = await WorkerFrameCodec.ReadAsync(control, WorkerProtocolConstants.HelloMaximumBytes, Generous);
        Assert.Equal(WorkerFrameReadStatus.Frame, hello.Status);
        frames.Add(hello.Body!);

        try
        {
            if (input.Length > 0) await process.StandardInput.BaseStream.WriteAsync(input);
            await process.StandardInput.BaseStream.FlushAsync();
            if (closeInput) process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The worker refused and exited before reading everything: the frames tell why.
            _output.WriteLine("input: the worker closed its end before all input was written");
        }

        WorkerFrameReadStatus last;
        while (true)
        {
            var read = await WorkerFrameCodec.ReadAsync(control, WorkerProtocolConstants.ResultMaximumBytes, TimeSpan.FromMinutes(3));
            last = read.Status;
            if (read.Status != WorkerFrameReadStatus.Frame) break;
            frames.Add(read.Body!);
        }
        using var exit = new CancellationTokenSource(Generous);
        await process.WaitForExitAsync(exit.Token);
        return new RawRun(process.ExitCode, frames, last, await stderr);
    }

    private static byte[] Frame(byte[] body)
    {
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    private static WorkerReportFrame AssertRejected(RawRun run, WorkerRejectionCode code, WorkerAssignment? correlatedTo)
    {
        Assert.Equal(2, run.Frames.Count);
        Assert.Equal(WorkerProtocolConstants.ProtocolVersion, WorkerHelloFrame.Parse(run.Frames[0]).Protocol);
        var rejected = WorkerReportFrame.Parse(run.Frames[1]);
        Assert.Equal(WorkerProtocolConstants.KindRejected, rejected.Kind);
        Assert.Equal(WorkerProtocolException.Format(code), rejected.RejectionCode);
        if (correlatedTo is null)
            Assert.Null(rejected.Correlation);
        else
            Assert.Equal(new WorkerFrameCorrelation(correlatedTo.AttemptId, correlatedTo.AssignmentId,
                WorkerProtocolConstants.PhaseDeliveryPossible, 1), rejected.Correlation);
        Assert.Equal(WorkerFrameReadStatus.EndOfStream, run.Last);
        Assert.Equal(2, run.ExitCode);
        // The fixed line, and nothing that echoes the input.
        Assert.Contains($"ETL-SQL worker assignment rejected ({WorkerProtocolException.Format(code)}).", run.StandardError, StringComparison.Ordinal);
        return rejected;
    }

    private static byte[] Mutate(byte[] json, Action<JsonObject> mutate)
    {
        var node = JsonNode.Parse(json)!.AsObject();
        mutate(node);
        return Encoding.UTF8.GetBytes(node.ToJsonString());
    }

    // ── Q-A1: the accepted path ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Launcher_HostJobCompletesWithACorrelatedResult()
    {
        var assignment = HostAssignment(out var scriptPath);
        var gate = new Gate(permit: true);
        var outcome = await ColdWorkerLauncher.RunAsync(Request(assignment), gate);

        Assert.True(outcome.Observation == ColdWorkerObservation.Completed, $"{outcome.Observation} {outcome.Reason} {outcome.RejectionCode}\n{outcome.StandardError}");
        Assert.Equal(1, gate.Calls);
        Assert.Equal(0, outcome.ResultExitCode);
        Assert.Equal(0, outcome.ProcessExitCode);
        using var envelope = JsonDocument.Parse(outcome.ResultEnvelopeJson!);
        Assert.Equal(JsonValueKind.Object, envelope.RootElement.ValueKind);
        // Executed, never rewritten.
        Assert.Equal(Encoding.UTF8.GetBytes(Script), File.ReadAllBytes(scriptPath));
    }

    [Fact]
    public async Task Launcher_AnOwnerlessHostJobCannotUseADirectSecret()
    {
        // A protocol worker's run is hosted: without an identity it is unscoped, never local.
        var assignment = HostAssignment(out _, "CREATE CONNECTION c AS CSV('SECRET:synthetic_p9c3_path');\nSELECT 1 AS Val;\n");
        var outcome = await ColdWorkerLauncher.RunAsync(Request(assignment), new Gate(permit: true));

        Assert.True(outcome.Observation == ColdWorkerObservation.Completed, $"{outcome.Observation} {outcome.Reason} {outcome.RejectionCode}\n{outcome.StandardError}");
        Assert.NotEqual(0, outcome.ResultExitCode);
        Assert.Contains("without an owner", outcome.StandardError + outcome.ResultEnvelopeJson);
    }

    [Fact]
    public async Task Launcher_TenantJobWithAMatchingEnvelopeIsAccepted()
    {
        var assignment = TenantAssignment("tenant-synthetic-a", "tenant-synthetic-a");
        var outcome = await ColdWorkerLauncher.RunAsync(Request(assignment), new Gate(permit: true));
        // Acceptance is the AT claim; the run's own outcome belongs to the engine.
        Assert.True(outcome.Observation is ColdWorkerObservation.Completed, $"{outcome.Observation} {outcome.RejectionCode}\n{outcome.StandardError}");
        // The envelope was consumed during admission.
        Assert.False(File.Exists(assignment.EnvelopePath));
    }

    [Fact]
    public async Task Worker_ScriptOutputNeverReachesTheControlChannel()
    {
        var assignment = HostAssignment(out _, "PRINT 'synthetic-console-line';\nSELECT 1 AS Val;\n");
        var run = await RunRawAsync(Frame(WorkerAssignmentWriter.Serialize(assignment)));
        // hello, accepted, result: nothing else, whatever the script printed.
        Assert.Equal(3, run.Frames.Count);
        Assert.Equal(WorkerProtocolConstants.KindAccepted, WorkerReportFrame.Parse(run.Frames[1]).Kind);
        Assert.Equal(WorkerProtocolConstants.KindResult, WorkerReportFrame.Parse(run.Frames[2]).Kind);
        Assert.Equal(WorkerFrameReadStatus.EndOfStream, run.Last);
    }

    // durable dispatch property 2: the launch marker is the parent's own; nothing passed through the request environment replaces it.
    [Theory]
    [InlineData("3;claims-min=2;occurrence=x;attempt=x;assignment=x;job=x")]
    [InlineData("garbage")]
    public async Task Launcher_TheLaunchMarkerCannotBeReplacedThroughTheRequestEnvironment(string injected)
    {
        var assignment = HostAssignment(out _);
        var request = Request(assignment) with
        {
            AdditionalEnvironment = new Dictionary<string, string> { [WorkerProtocolConstants.ProtocolMarkerEnvironmentName] = injected },
        };
        var outcome = await ColdWorkerLauncher.RunAsync(request, new Gate(permit: true));
        Assert.True(outcome.Observation == ColdWorkerObservation.Completed, $"{outcome.Observation}\n{outcome.StandardError}");
    }

    // ── The service channel ─────────────────────────────────────────────────────────────────────

    /// <summary>Serves nothing: reads until the worker closes its end, or the launcher stops it.</summary>
    private static async Task<bool> ReadToEndAsync(Stream channel, CancellationToken stop)
    {
        var read = await WorkerFrameCodec.ReadAsync(channel, 1024, Timeout.InfiniteTimeSpan, stop);
        return read.Status == WorkerFrameReadStatus.EndOfStream;
    }

    [Fact]
    public async Task Launcher_TheWorkerOpensItsServiceChannelAndClosesItBeforeItsResult()
    {
        var served = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = Request(HostAssignment(out _, "PRINT 'asks nothing of its parent';")) with
        {
            ServiceChannel = async (channel, stop) =>
            {
                var closed = await ReadToEndAsync(channel, stop);
                served.TrySetResult(closed);
                return closed;
            },
        };
        var outcome = await ColdWorkerLauncher.RunAsync(request, new Gate(permit: true));
        Assert.True(outcome.Observation == ColdWorkerObservation.Completed, $"{outcome.Observation} {outcome.Reason}\n{outcome.StandardError}");
        Assert.Equal(0, outcome.ResultExitCode);
        Assert.True(served.Task.IsCompletedSuccessfully && await served.Task);
    }

    [Fact]
    public async Task Launcher_AJobStatementInTheWorkerBecomesARequestToItsParent()
    {
        WorkerServiceRequestFrame? asked = null;
        var request = Request(HostAssignment(out _, "CREATE JOB Nightly FOR SCRIPT 'jobs/n.etlsql';")) with
        {
            ServiceChannel = async (channel, stop) =>
            {
                var read = await WorkerFrameCodec.ReadAsync(channel, WorkerServiceConstants.RequestMaximumBytes, Timeout.InfiniteTimeSpan, stop);
                if (read.Status != WorkerFrameReadStatus.Frame) return read.Status == WorkerFrameReadStatus.EndOfStream;
                asked = WorkerServiceRequestFrame.Parse(read.Body!);
                using var result = System.Text.Json.JsonDocument.Parse("""{"existed":false,"targetPath":"jobs/n.etlsql"}""");
                await WorkerFrameCodec.WriteAsync(channel, new WorkerServiceReply(WorkerServiceStatus.Succeeded, null, result.RootElement)
                    .Serialize(asked.AttemptId, asked.AssignmentId, asked.Sequence), WorkerServiceConstants.ReplyMaximumBytes, stop);
                return await ReadToEndAsync(channel, stop);
            },
        };
        var outcome = await ColdWorkerLauncher.RunAsync(request, new Gate(permit: true));
        Assert.True(outcome.Observation == ColdWorkerObservation.Completed, $"{outcome.Observation} {outcome.Reason}\n{outcome.StandardError}");
        Assert.Equal(0, outcome.ResultExitCode);
        Assert.Equal(ETL_SQL.Engine.Jobs.JobServiceContract.Create, asked?.Operation);
        Assert.Equal("Nightly", asked!.Arguments.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Launcher_AWorkersLineageIsSentToItsParentBeforeItsResult()
    {
        WorkerServiceRequestFrame? asked = null;
        var request = Request(HostAssignment(out _, "SELECT 1 AS a INTO #t; SELECT a AS b INTO #u FROM #t;")) with
        {
            ServiceChannel = async (channel, stop) =>
            {
                var read = await WorkerFrameCodec.ReadAsync(channel, WorkerServiceConstants.RequestMaximumBytes, Timeout.InfiniteTimeSpan, stop);
                if (read.Status != WorkerFrameReadStatus.Frame) return read.Status == WorkerFrameReadStatus.EndOfStream;
                asked = WorkerServiceRequestFrame.Parse(read.Body!);
                using var result = System.Text.Json.JsonDocument.Parse($$"""{"rows":{{asked.Arguments.GetProperty("rows").GetArrayLength()}}}""");
                await WorkerFrameCodec.WriteAsync(channel, new WorkerServiceReply(WorkerServiceStatus.Succeeded, null, result.RootElement)
                    .Serialize(asked.AttemptId, asked.AssignmentId, asked.Sequence), WorkerServiceConstants.ReplyMaximumBytes, stop);
                return await ReadToEndAsync(channel, stop);
            },
        };
        var outcome = await ColdWorkerLauncher.RunAsync(request, new Gate(permit: true));
        Assert.True(outcome.Observation == ColdWorkerObservation.Completed, $"{outcome.Observation} {outcome.Reason}\n{outcome.StandardError}");
        Assert.Equal(ETL_SQL.Engine.Jobs.LineageServiceContract.Save, asked?.Operation);
        Assert.Contains("#u", asked!.Arguments.GetRawText());
        Assert.DoesNotContain("lineage catalog", outcome.StandardError);
    }

    // An operation that may still be working makes a reported success unproven.
    [Fact]
    public async Task Launcher_AServiceSessionThatDidNotEndCleanlyLeavesNoResult()
    {
        var request = Request(HostAssignment(out _)) with
        {
            ServiceChannel = async (channel, stop) =>
            {
                await ReadToEndAsync(channel, stop);
                return false;
            },
        };
        var outcome = await ColdWorkerLauncher.RunAsync(request, new Gate(permit: true));
        Assert.Equal(ColdWorkerObservation.AcceptedNoResult, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.ServiceSessionUnsettled, outcome.Reason);
    }

    [Fact]
    public async Task Launcher_ARejectedWorkerIsNeverServed()
    {
        var assignment = HostAssignment(out var scriptPath);
        File.AppendAllText(scriptPath, "-- changed after issue\n");
        var calls = 0;
        var outcome = await ColdWorkerLauncher.RunAsync(Request(assignment) with
        {
            ServiceChannel = (_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(true); },
        }, new Gate(permit: true));
        Assert.Equal(ColdWorkerObservation.Rejected, outcome.Observation);
        Assert.Equal(0, calls);
    }

    // With no channel offered, a name planted in the request environment is not one.
    [Fact]
    public async Task Launcher_AChannelCannotBePlantedThroughTheRequestEnvironment()
    {
        using var planted = WorkerServiceListener.Create();
        var request = Request(HostAssignment(out _)) with
        {
            AdditionalEnvironment = new Dictionary<string, string> { [WorkerServiceConstants.AddressEnvironmentName] = planted.Address },
        };
        using var stop = new CancellationTokenSource();
        var accepting = planted.AcceptAsync(0, stop.Token);
        var outcome = await ColdWorkerLauncher.RunAsync(request, new Gate(permit: true));
        Assert.True(outcome.Observation == ColdWorkerObservation.Completed, $"{outcome.Observation}\n{outcome.StandardError}");
        Assert.Equal(0, outcome.ResultExitCode);
        Assert.Equal(0, planted.Connections);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accepting);
    }

    [Fact]
    public async Task Worker_ExecutesTheVerifiedBytesAndNeverSealsTheFile()
    {
        // A literal USE PASSWORD would be sealed (rewritten) by an ordinary first run.
        const string text = "USE PASSWORD = 'synthetic-pass-1';\nSELECT 1 AS Val;\n";
        var assignment = HostAssignment(out var scriptPath, text);
        var outcome = await ColdWorkerLauncher.RunAsync(Request(assignment), new Gate(permit: true));
        Assert.True(outcome.Observation == ColdWorkerObservation.Completed, $"{outcome.Observation}\n{outcome.StandardError}");
        Assert.Equal(Encoding.UTF8.GetBytes(text), File.ReadAllBytes(scriptPath));
    }

    // ── Q-A2 / isolation qualification: refusals before acceptance, with no effects ───────────────────────────────

    [Fact]
    public async Task Worker_ZeroInputIsRejectedAsFrame()
    {
        var run = await RunRawAsync([]);
        AssertRejected(run, WorkerRejectionCode.Frame, null);
    }

    [Theory]
    [InlineData(new byte[] { 0, 0 })]
    [InlineData(new byte[] { 0, 0, 0, 9, (byte)'{' })]
    [InlineData(new byte[] { 0, 0, 0, 0 })]
    [InlineData(new byte[] { 0x7F, 0xFF, 0xFF, 0xFF })]
    [InlineData(new byte[] { 0, 0x80, 0, 1 })]
    public async Task Worker_MalformedFramingIsRejectedAsFrame(byte[] input)
    {
        var run = await RunRawAsync(input);
        AssertRejected(run, WorkerRejectionCode.Frame, null);
    }

    [Fact]
    public async Task Worker_ExtraInputAfterTheAssignmentIsRejected()
    {
        var assignment = HostAssignment(out _);
        var run = await RunRawAsync([.. Frame(WorkerAssignmentWriter.Serialize(assignment)), 0x00]);
        AssertRejected(run, WorkerRejectionCode.ExtraInput, assignment);
    }

    [Fact]
    public async Task Worker_ASecondFrameIsRejectedAsExtraInput()
    {
        var assignment = HostAssignment(out _);
        var body = WorkerAssignmentWriter.Serialize(assignment);
        var run = await RunRawAsync([.. Frame(body), .. Frame(body)]);
        AssertRejected(run, WorkerRejectionCode.ExtraInput, assignment);
    }

    [Fact]
    public async Task Worker_NotJsonIsRejectedAsSyntax()
    {
        var run = await RunRawAsync(Frame("not json"u8.ToArray()));
        AssertRejected(run, WorkerRejectionCode.Syntax, null);
    }

    public static TheoryData<string, WorkerRejectionCode> HostileConfigurations() => new()
    {
        { "contract-previous", WorkerRejectionCode.ContractVersion },
        { "contract-next", WorkerRejectionCode.ContractVersion },
        { "digest", WorkerRejectionCode.Configuration },
        { "lower-grants", WorkerRejectionCode.Configuration },
        { "unknown-path", WorkerRejectionCode.Configuration },
        { "policy", WorkerRejectionCode.PolicyUnsupported },
        { "protocol", WorkerRejectionCode.KindOrProtocol },
        { "master-password-member", WorkerRejectionCode.Syntax },
    };

    [Theory]
    [MemberData(nameof(HostileConfigurations))]
    public async Task Worker_HostileAssignmentIsRejectedBeforeAnyEffect(string label, WorkerRejectionCode code)
    {
        var assignment = HostAssignment(out var scriptPath);
        var body = Mutate(WorkerAssignmentWriter.Serialize(assignment), node =>
        {
            var configuration = node["configuration"]!.AsObject();
            switch (label)
            {
                case "contract-previous": configuration["contractVersion"] = WorkerSettingCatalog.ContractVersion - 1; break;
                case "contract-next": configuration["contractVersion"] = WorkerSettingCatalog.ContractVersion + 1; break;
                case "digest": configuration["digest"] = new string('a', 64); break;
                case "lower-grants":
                    var grants = configuration["settings"]!.AsArray().Select(s => s!.AsObject())
                        .Single(s => s["path"]!.GetValue<string>() == WorkerAssignmentFactory.RequireUseGrantsPath);
                    grants["value"] = "false";
                    break;
                case "unknown-path":
                    configuration["settings"]!.AsArray().Add(new JsonObject
                    {
                        ["path"] = "Security:MasterPassword",
                        ["state"] = "Values",
                        ["source"] = "Operator",
                        ["value"] = "synthetic",
                        ["elements"] = new JsonArray(),
                    });
                    break;
                case "policy": node["policy"]!["status"] = "enterprise"; break;
                case "protocol": node["protocol"] = 1; break;
                case "master-password-member": node["masterPassword"] = "synthetic"; break;
                default: throw new InvalidOperationException(label);
            }
        });
        var before = Directory.GetFileSystemEntries(_dir).OrderBy(p => p, StringComparer.Ordinal).ToList();
        var run = await RunRawAsync(Frame(body));
        AssertRejected(run, code, assignment);
        Assert.DoesNotContain("synthetic", run.StandardError.Replace("synthetic-job", "", StringComparison.Ordinal), StringComparison.Ordinal);
        // isolation qualification: no file appeared or changed in the run directory.
        Assert.Equal(before, Directory.GetFileSystemEntries(_dir).OrderBy(p => p, StringComparer.Ordinal).ToList());
        Assert.Equal(Encoding.UTF8.GetBytes(Script), File.ReadAllBytes(scriptPath));
    }

    [Fact]
    public async Task Worker_ExpiredAssignmentIsRejectedAsFreshness()
    {
        var (path, bytes) = WriteScript();
        var route = Route(path, bytes);
        var stale = WorkerAssignmentFactory.Create(route, Context(), DateTimeOffset.UtcNow.AddMinutes(-5));
        AssertRejected(await RunRawAsync(Frame(WorkerAssignmentWriter.Serialize(stale))), WorkerRejectionCode.Freshness, stale);
    }

    // ── AT-6 / Q-A5: the script is read once and must be exactly the declared bytes ─────────────

    [Theory]
    [InlineData("swapped")]
    [InlineData("appended")]
    [InlineData("truncated")]
    [InlineData("missing")]
    [InlineData("directory")]
    public async Task Worker_ScriptThatIsNotTheDeclaredBytesIsRejected(string change)
    {
        var assignment = HostAssignment(out var scriptPath);
        switch (change)
        {
            case "swapped": File.WriteAllText(scriptPath, "SELECT 2 AS Val;\n"); break;
            case "appended": File.AppendAllText(scriptPath, "--"); break;
            case "truncated": File.WriteAllBytes(scriptPath, Encoding.UTF8.GetBytes(Script)[..4]); break;
            case "missing": File.Delete(scriptPath); break;
            case "directory": File.Delete(scriptPath); Directory.CreateDirectory(scriptPath); break;
        }
        AssertRejected(await RunRawAsync(Frame(WorkerAssignmentWriter.Serialize(assignment))), WorkerRejectionCode.Script, assignment);
    }

    // ── AT-4: identity is the verified envelope, never an echoed value ──────────────────────────

    [Fact]
    public async Task Worker_EnvelopeForAnotherTenantIsRejected()
    {
        var assignment = TenantAssignment("tenant-synthetic-b", "tenant-synthetic-a");
        AssertRejected(await RunRawAsync(Frame(WorkerAssignmentWriter.Serialize(assignment))), WorkerRejectionCode.Identity, assignment);
    }

    [Fact]
    public async Task Worker_EnvelopeForOtherScriptBytesIsRejected()
    {
        var assignment = TenantAssignment("tenant-synthetic-a", "tenant-synthetic-a", envelopeScript: "SELECT 2;"u8.ToArray());
        AssertRejected(await RunRawAsync(Frame(WorkerAssignmentWriter.Serialize(assignment))), WorkerRejectionCode.Identity, assignment);
    }

    [Fact]
    public async Task Worker_EnvelopeForAnotherJobIsRejected()
    {
        var assignment = TenantAssignment("tenant-synthetic-a", "tenant-synthetic-a", envelopeJob: "other-job");
        AssertRejected(await RunRawAsync(Frame(WorkerAssignmentWriter.Serialize(assignment))), WorkerRejectionCode.Identity, assignment);
    }

    [Fact]
    public async Task Worker_WrongIdentityKeyIsRejected()
    {
        var assignment = TenantAssignment("tenant-synthetic-a", "tenant-synthetic-a") with { IdentityKey = ProcessCallerIdentityEnvelope.CreateRunKey() };
        AssertRejected(await RunRawAsync(Frame(WorkerAssignmentWriter.Serialize(assignment))), WorkerRejectionCode.Identity, assignment);
    }

    // ── Q-A3 / policy: no fallback to legacy startup ───────────────────────────────────────

    [Theory]
    [InlineData("run", "job.etlsql")]
    [InlineData("run", "job.etlsql", "--inputs-stdin")]
    [InlineData("runner")]
    [InlineData("worker", "--inputs-stdin")]
    [InlineData("--version")]
    public async Task Process_ProtocolMarkerWithAnyOtherCommandLineRefuses(params string[] args)
    {
        WriteScript();
        var process = StartRaw(WorkerExecutable, args);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var exit = new CancellationTokenSource(Generous);
        await process.WaitForExitAsync(exit.Token);
        Assert.Equal(2, process.ExitCode);
        Assert.Equal(string.Empty, await stdout);
        Assert.Equal(WorkerProtocolConstants.DowngradeRefusedMessage, (await stderr).Trim());
    }

    // ── launcher gates: refused before launch or before delivery ────────────────────────────────

    [Theory]
    [InlineData(WorkerLaunchMode.Docker)]
    [InlineData(WorkerLaunchMode.Remote)]
    public async Task Launcher_UnsupportedLaunchModesAreRefusedBeforeLaunch(WorkerLaunchMode mode)
    {
        var gate = new Gate(permit: true);
        var outcome = await ColdWorkerLauncher.RunAsync(Request(HostAssignment(out _), mode), gate);
        Assert.Equal(ColdWorkerObservation.NotLaunched, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.LaunchModeUnsupported, outcome.Reason);
        Assert.Equal(0, gate.Calls);
        Assert.Null(outcome.ProcessExitCode);
    }

    [Fact]
    public async Task Launcher_BuildMismatchIsRefusedBeforeLaunch()
    {
        // The held file's build is not the build the service expects.
        var gate = new Gate(permit: true);
        var outcome = await ColdWorkerLauncher.RunAsync(Request(HostAssignment(out _)) with { ExpectedBuild = "0.0.0-legacy" }, gate);
        Assert.Equal(ColdWorkerObservation.NotLaunched, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.WorkerBuildMismatch, outcome.Reason);
        Assert.Equal(0, gate.Calls);
    }

    [Fact]
    public async Task Launcher_HelloFromAnotherBuildIsNotDelivered()
    {
        // The file check passes (the probe's own build); the running fake worker reports another build.
        using var probe = ProbeSelection();
        var gate = new Gate(permit: true);
        var outcome = await ColdWorkerLauncher.RunAsync(
            Request(HostAssignment(out _)) with
            {
                Executable = probe,
                ExpectedBuild = probe.Build,
                AdditionalEnvironment = new Dictionary<string, string> { ["ETLSQL_FAKE_WORKER"] = "complete", ["ETLSQL_FAKE_BUILD"] = "0.0.0-other" },
            }, gate);
        Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.WorkerBuildMismatch, outcome.Reason);
        Assert.Equal(0, gate.Calls);
    }

    [Fact]
    public void Launcher_MissingExecutableIsRefusedAtSelection()
    {
        // No free path reaches the launcher: an installation root without the worker selects nothing.
        var empty = Path.Combine(_dir, "empty");
        WorkerTestInstallation.CreateDirectory(empty);
        Assert.Equal(WorkerExecutableRefusals.Missing,
            Assert.Throws<WorkerExecutableRefusedException>(() => WorkerExecutableSelection.Resolve(empty)).Reason);
    }

    [Fact]
    public async Task Launcher_ReleasedSelectionIsRefusedBeforeLaunch()
    {
        var selection = WorkerExecutableSelection.Resolve(AppContext.BaseDirectory);
        selection.Dispose();
        var gate = new Gate(permit: true);
        var outcome = await ColdWorkerLauncher.RunAsync(Request(HostAssignment(out _)) with { Executable = selection }, gate);
        Assert.Equal(ColdWorkerObservation.NotLaunched, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.ExecutableMissing, outcome.Reason);
        Assert.Equal(0, gate.Calls);
    }

    /// <summary>The channel probe's fake worker, selected from the test output directory like the real one.</summary>
    private static WorkerExecutableSelection ProbeSelection() =>
        WorkerExecutableSelection.Resolve(AppContext.BaseDirectory, Path.GetFileName(ProbeExecutable), "etl-sql-worker-channel-probe.dll");

    [Fact]
    public async Task Launcher_RefusedGateWritesNoAssignmentByte()
    {
        var gate = new Gate(permit: false);
        var outcome = await ColdWorkerLauncher.RunAsync(Request(HostAssignment(out _)), gate);
        Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.DeliveryRefused, outcome.Reason);
        Assert.Equal(1, gate.Calls);
        Assert.Null(outcome.ResultExitCode);
    }

    [Fact]
    public async Task Launcher_FailingGateIsNotDelivered()
    {
        var outcome = await ColdWorkerLauncher.RunAsync(Request(HostAssignment(out _)), new ThrowingGate());
        Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.DeliveryRefused, outcome.Reason);
    }

    [Fact]
    public async Task Launcher_WorkerRejectionIsReportedWithItsCode()
    {
        var assignment = HostAssignment(out var scriptPath);
        File.WriteAllText(scriptPath, "SELECT 2 AS Val;\n");
        var outcome = await ColdWorkerLauncher.RunAsync(Request(assignment), new Gate(permit: true));
        Assert.Equal(ColdWorkerObservation.Rejected, outcome.Observation);
        Assert.Equal(WorkerProtocolException.Format(WorkerRejectionCode.Script), outcome.RejectionCode);
        Assert.Equal(2, outcome.ProcessExitCode);
    }

    [Fact]
    public async Task Launcher_AssignmentOverTheLimitIsNotLaunched()
    {
        var assignment = HostAssignment(out _) with
        {
            Variables = [new("@big", new string('x', WorkerProtocolConstants.AssignmentMaximumBytes))],
        };
        var outcome = await ColdWorkerLauncher.RunAsync(Request(assignment), new Gate(permit: true));
        Assert.Equal(ColdWorkerObservation.NotLaunched, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.AssignmentInvalid, outcome.Reason);
    }

    [Fact]
    public async Task Launcher_StandardErrorIsCapturedWithinItsBound()
    {
        // Script output reaches standard error; the parent keeps at most the configured prefix and
        // still drains the rest, so a noisy worker neither grows the parent nor blocks on a full pipe.
        var lines = string.Concat(Enumerable.Range(0, 400).Select(i => $"PRINT 'synthetic-noise-{i:D4}-{new string('x', 64)}';\n"));
        var assignment = HostAssignment(out _, lines + "SELECT 1 AS Val;\n");
        var outcome = await ColdWorkerLauncher.RunAsync(Request(assignment) with { StandardErrorLimitBytes = 512 }, new Gate(permit: true));
        Assert.True(outcome.Observation == ColdWorkerObservation.Completed, $"{outcome.Observation}\n{outcome.StandardError}");
        Assert.True(outcome.StandardErrorTruncated);
        Assert.True(Encoding.UTF8.GetByteCount(outcome.StandardError) <= 512);
        Assert.Equal(0, outcome.ResultExitCode);
    }

    [Fact]
    public async Task Launcher_ChildEnvironmentCarriesTheMarkerAndNoV1Transport()
    {
        // The worker's environment is observable only from inside it; the launcher's start info is
        // what it hands the OS, so the variables it removes are asserted through a probe script.
        Environment.SetEnvironmentVariable(ProcessCallerIdentityEnvelope.EnvKey, "synthetic-parent-key");
        try
        {
            var assignment = HostAssignment(out _, "SELECT ENV('" + ProcessCallerIdentityEnvelope.EnvKey + "') AS K;\n");
            var outcome = await ColdWorkerLauncher.RunAsync(Request(assignment), new Gate(permit: true));
            Assert.True(outcome.Observation == ColdWorkerObservation.Completed, $"{outcome.Observation}\n{outcome.StandardError}");
            Assert.DoesNotContain("synthetic-parent-key", outcome.StandardError, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-parent-key", outcome.ResultEnvelopeJson ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ProcessCallerIdentityEnvelope.EnvKey, null);
        }
    }

    // ── AT-3 / Q-AT1: channel ownership across descendants and concurrent launches ─────────────

    private sealed record ProbeRun(IReadOnlyList<string> Frames, bool ControlEndedWhileGrandchildAlive, bool InputBrokenAfterExit, string StandardError);

    private async Task<ProbeRun> RunProbeAsync(Func<Process, Task>? beforeGo = null)
    {
        var process = StartRaw(ProbeExecutable, ["probe", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)], marker: false);
        var stderrText = new StringBuilder();
        var grandchildReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrTask = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                lock (stderrText) stderrText.AppendLine(line);
                if (line.StartsWith("grandchild-stdin-", StringComparison.Ordinal)) grandchildReported.TrySetResult();
            }
        });
        var control = process.StandardOutput.BaseStream;
        var frames = new List<string>();

        var ready = await WorkerFrameCodec.ReadAsync(control, 1024, Generous);
        Assert.Equal(WorkerFrameReadStatus.Frame, ready.Status);
        frames.Add(Encoding.UTF8.GetString(ready.Body!));
        if (beforeGo is not null) await beforeGo(process);
        await WorkerFrameCodec.WriteAsync(process.StandardInput.BaseStream, "go"u8.ToArray(), 1024);

        var answer = await WorkerFrameCodec.ReadAsync(control, 1024, Generous);
        Assert.Equal(WorkerFrameReadStatus.Frame, answer.Status);
        var text = Encoding.UTF8.GetString(answer.Body!);
        frames.Add(text);
        var grandchild = Process.GetProcessById(int.Parse(text["grandchild:".Length..], System.Globalization.CultureInfo.InvariantCulture));
        _processes.Add(grandchild);

        // The probe exits; if the grandchild held the write end, this would wait for it (60 s).
        var end = await WorkerFrameCodec.ReadAsync(control, 1024, TimeSpan.FromSeconds(20));
        using (var exit = new CancellationTokenSource(Generous))
            await process.WaitForExitAsync(exit.Token);
        var endedWhileAlive = end.Status == WorkerFrameReadStatus.EndOfStream && !grandchild.HasExited;

        // And nobody can read the parent's input any more: the grandchild never held the read end.
        // A pipe write blocks once the buffer is full while any reader remains, so the probe gets a
        // deadline: blocked means a descendant still holds the read end, and the test fails, not hangs.
        async Task<bool> WriteUntilBrokenAsync()
        {
            try
            {
                for (var i = 0; i < 64; i++)
                {
                    await process.StandardInput.BaseStream.WriteAsync(new byte[4096]);
                    await process.StandardInput.BaseStream.FlushAsync();
                }
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }
        var inputProbe = WriteUntilBrokenAsync();
        bool inputBroken;
        try
        {
            inputBroken = await inputProbe.WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException)
        {
            _output.WriteLine("input: the write blocked, so a reader of the parent's input still exists");
            inputBroken = false;
        }

        // Let the grandchild report what its standard handles were before it is ended.
        await grandchildReported.Task.WaitAsync(Generous);
        grandchild.Kill(entireProcessTree: true);
        // Ending the grandchild releases any write still blocked above.
        await inputProbe.WaitAsync(Generous);
        await stderrTask;
        lock (stderrText) return new ProbeRun(frames, endedWhileAlive, inputBroken, stderrText.ToString());
    }

    [Fact]
    public async Task Channel_DescendantsHoldNeitherControlPipe()
    {
        var run = await RunProbeAsync();
        Assert.Equal("ready", run.Frames[0]);
        Assert.StartsWith("grandchild:", run.Frames[1], StringComparison.Ordinal);
        Assert.True(run.ControlEndedWhileGrandchildAlive, "the control channel stayed open while the grandchild ran");
        Assert.True(run.InputBrokenAfterExit, "the parent's input pipe still had a reader after the probe exited");
        // Console output from both processes reached standard error, and the grandchild's standard
        // input was the null device.
        Assert.Contains("probe-console-out", run.StandardError, StringComparison.Ordinal);
        Assert.Contains("grandchild-console-out", run.StandardError, StringComparison.Ordinal);
        Assert.Contains("grandchild-stdin-eof", run.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Channel_ConcurrentLaunchesKeepTheirChannelsPrivate()
    {
        const int count = 6;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = new Process[count];
        var remaining = count;
        var probes = Enumerable.Range(0, count).Select(index => Task.Run(() => RunProbeAsync(process =>
        {
            workers[index] = process;
            if (Interlocked.Decrement(ref remaining) == 0) ready.TrySetResult();
            return (index == 0 ? ready.Task : release.Task).WaitAsync(Generous);
        }))).ToArray();

        ProbeRun[] runs;
        // A leaked handle can disappear when a sibling exits. Keep every sibling alive
        // until the first probe has checked both EOF and the broken input pipe.
        try
        {
            await probes[0].WaitAsync(Generous);
            Assert.All(workers.Skip(1), worker => Assert.False(worker.HasExited));
        }
        finally
        {
            release.TrySetResult();
            runs = await Task.WhenAll(probes).WaitAsync(Generous);
        }
        Assert.All(runs, run =>
        {
            Assert.Equal(2, run.Frames.Count);
            Assert.Equal("ready", run.Frames[0]);
            Assert.Contains("grandchild-stdin-eof", run.StandardError, StringComparison.Ordinal);
            Assert.True(run.ControlEndedWhileGrandchildAlive);
            Assert.True(run.InputBrokenAfterExit);
        });
    }

    [Fact]
    public async Task Launcher_ConcurrentAttemptsEachGetTheirOwnCorrelatedResult()
    {
        var assignments = Enumerable.Range(0, 3).Select(i =>
        {
            // One run directory per attempt, as the parent stages them: each run opens its own audit spool there.
            var (path, bytes) = WriteScript(Script, Path.Combine($"run{i}", "job.etlsql"));
            return Assignment(Route(path, bytes));
        }).ToList();
        var outcomes = await Task.WhenAll(assignments.Select(a => ColdWorkerLauncher.RunAsync(Request(a), new Gate(permit: true))));
        Assert.All(outcomes, outcome => Assert.True(outcome.Observation == ColdWorkerObservation.Completed, $"{outcome.Observation}\n{outcome.StandardError}"));
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WorkerProcessProtocolCollection
{
    public const string Name = "Worker process protocol";
}
