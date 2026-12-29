using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
/// Permanent regressions for the AT correction (blockers B1..B6). Each case keeps the failing input
/// of the baseline reproduction against 7b32eff28 and asserts the secure outcome; the positive
/// controls show the corrected checks still admit what the parent legitimately produces.
/// </summary>
[Collection(WorkerProcessProtocolCollection.Name)]
public sealed class WorkerProtocolCorrectionTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-atc-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _held = [];
    private readonly ITestOutputHelper _output;

    public WorkerProtocolCorrectionTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        foreach (var held in _held) held.Dispose();
        foreach (var marker in Directory.EnumerateFiles(_dir, "*.pid*", SearchOption.AllDirectories))
        {
            if (!int.TryParse(File.ReadAllText(marker), out var pid)) continue;
            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _output.WriteLine($"cleanup: process {pid} already gone");
            }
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

    private static string Bin => AppContext.BaseDirectory;
    private static string ProbeApphost => OperatingSystem.IsWindows() ? "etl-sql-worker-channel-probe.exe" : "etl-sql-worker-channel-probe";

    private T Hold<T>(T item) where T : IDisposable
    {
        _held.Add(item);
        return item;
    }

    private WorkerExecutableSelection Worker() => Hold(WorkerExecutableSelection.Resolve(Bin));

    private WorkerExecutableSelection Probe() =>
        Hold(WorkerExecutableSelection.Resolve(Bin, ProbeApphost, "etl-sql-worker-channel-probe.dll"));

    private sealed class Gate : IWorkerDeliveryGate
    {
        public int Calls;
        public Task<bool> TryEnterDeliveryPossibleAsync(WorkerAttemptBinding binding, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(true);
        }
    }

    /// <summary>A gate that never answers: the launcher's own bound must end the wait.</summary>
    private sealed class SilentGate : IWorkerDeliveryGate
    {
        public Task<bool> TryEnterDeliveryPossibleAsync(WorkerAttemptBinding binding, CancellationToken cancellationToken) =>
            new TaskCompletionSource<bool>().Task;
    }

    // ── fixtures ────────────────────────────────────────────────────────────────────────────────

    private static (string Path, byte[] Bytes) WriteScript(string directory, string text = "SELECT 1 AS Val;\n")
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "job.etlsql");
        var bytes = Encoding.UTF8.GetBytes(text);
        File.WriteAllBytes(path, bytes);
        return (path, bytes);
    }

    private static WorkerRoute Route(string scriptPath, byte[] bytes, string? tenant = null, string? envelopePath = null,
        string? key = null, IReadOnlyDictionary<string, string>? variables = null) => new()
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
            Variables = variables,
        };

    private WorkerIssuanceContext Context() => new()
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

    private WorkerAssignment Issue(WorkerRoute route) => WorkerAssignmentFactory.Create(route, Context(), DateTimeOffset.UtcNow);

    private WorkerAssignment HostAssignment(string? directory = null, IReadOnlyDictionary<string, string>? variables = null,
        byte[]? workspacePolicy = null)
    {
        var (path, bytes) = WriteScript(directory ?? Path.Combine(_dir, "run"));
        return Issue(Route(path, bytes, variables: variables) with { WorkspacePolicyBytes = workspacePolicy });
    }

    private WorkerAssignment TenantAssignment(string runDirectory, string envelopePath)
    {
        var (path, bytes) = WriteScript(runDirectory);
        var key = ProcessCallerIdentityEnvelope.CreateRunKey();
        var identity = new ExecutionIdentity { EffectiveUser = "synthetic-user", RealUser = "synthetic-user", IsAdmin = false, TenantId = "tenant-synthetic-a" };
        Directory.CreateDirectory(Path.GetDirectoryName(envelopePath)!);
        File.WriteAllText(envelopePath, ProcessCallerIdentityEnvelope.Create(identity, "synthetic-job", ProcessCallerIdentityEnvelope.ComputeScriptHash(bytes), key));
        return Issue(Route(path, bytes, "tenant-synthetic-a", envelopePath, key));
    }

    private static WorkerAssignment StaticAssignment(string? tenant = null, bool explicitlyUnscoped = true) => new()
    {
        AssignmentId = Guid.NewGuid(),
        AttemptId = Guid.NewGuid(),
        JobName = "synthetic-job",
        JobRevision = 3,
        AttemptNumber = 1,
        AdHoc = false,
        TenantPartition = tenant ?? WorkerAssignmentTenants.UnscopedPartition,
        TenantId = tenant,
        ExplicitlyUnscoped = explicitlyUnscoped,
        ScriptPath = Path.Combine(Path.GetTempPath(), "etlsql-atc-synthetic", "job.etlsql"),
        ScriptSha256 = new string('a', 64),
        ScriptLength = 10,
        Variables = [new("@region", "north")],
        Configuration = WorkerConfigurationProjector.Project([], new WorkerAssignmentInput
        {
            Kind = WorkerAssignmentKind.HostJob,
            ParentValues = new Dictionary<string, string?> { [WorkerAssignmentFactory.RequireUseGrantsPath] = "true" },
        }).GetProjectionOrThrow(),
        PolicyStatus = WorkerProtocolConstants.PolicyStatusStandalone,
        SessionId = "synthetic_session-1",
        Resume = false,
        IssuedAt = Now,
        NotAfter = Now.AddMinutes(2),
        Binding = WorkerTestBindings.Placeholder(envelopePresent: false),
    };

    private ColdWorkerLaunchRequest RealRequest(WorkerAssignment assignment)
    {
        var worker = Worker();
        return new()
        {
            Executable = worker,
            Assignment = assignment,
            ExpectedBuild = worker.Build,
            StartupTimeout = Bound,
            AcceptanceTimeout = Bound,
            ResultTimeout = TimeSpan.FromMinutes(3),
        };
    }

    private ColdWorkerLaunchRequest FakeRequest(string behavior, WorkerAssignment assignment)
    {
        var probe = Probe();
        return new()
        {
            Executable = probe,
            Assignment = assignment,
            ExpectedBuild = probe.Build,
            StartupTimeout = TimeSpan.FromSeconds(30),
            AcceptanceTimeout = TimeSpan.FromSeconds(30),
            ResultTimeout = TimeSpan.FromSeconds(30),
            DeliveryTimeout = TimeSpan.FromSeconds(5),
            GateTimeout = TimeSpan.FromSeconds(5),
            ExitTimeout = TimeSpan.FromSeconds(5),
            TerminationTimeout = TimeSpan.FromSeconds(10),
            DiagnosticsDrainTimeout = TimeSpan.FromSeconds(3),
            AdditionalEnvironment = new Dictionary<string, string>
            {
                ["ETLSQL_FAKE_WORKER"] = behavior,
                ["ETLSQL_FAKE_BUILD"] = probe.Build,
                ["ETLSQL_FAKE_TEST_PID"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["ETLSQL_FAKE_MARKER"] = Path.Combine(_dir, "fake.pid"),
            },
        };
    }

    /// <summary>The launcher must return on its own; this outer bound only stops a hung test.</summary>
    private async Task<ColdWorkerOutcome> Bounded(Task<ColdWorkerOutcome> run)
    {
        var outcome = await run.WaitAsync(Bound);
        _output.WriteLine($"observed: {outcome.Observation} reason={outcome.Reason} code={outcome.RejectionCode} " +
                          $"cancelled={outcome.Cancelled} exited={outcome.ProcessExited} stderr-complete={outcome.StandardErrorComplete}");
        return outcome;
    }

    private bool FakeWorkerAlive()
    {
        var pid = int.Parse(File.ReadAllText(Path.Combine(_dir, "fake.pid")), System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>True when <paramref name="change"/> went through; a refusal by the file system is logged.</summary>
    private bool Attempt(string label, Action change)
    {
        try
        {
            change();
            _output.WriteLine($"{label}: succeeded");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _output.WriteLine($"{label}: refused ({ex.GetType().Name})");
            return false;
        }
    }

    // ── B1: malformed admission input and terminal stream boundaries ─────────────────────────────

    /// <summary>Every member removal and retyping, at every depth (first array element only).</summary>
    private static IEnumerable<(string Label, byte[] Body, bool Removal)> Variants(byte[] valid)
    {
        var root = JsonNode.Parse(valid)!;
        var paths = new List<List<object>>();
        void Walk(JsonNode node, List<object> path)
        {
            if (node is JsonObject obj)
            {
                foreach (var (name, child) in obj)
                {
                    var next = new List<object>(path) { name };
                    paths.Add(next);
                    // A result envelope is the run's own free-form JSON object, not protocol schema.
                    if (child is not null && name != "envelope") Walk(child, next);
                }
            }
            else if (node is JsonArray array && array.Count > 0 && array[0] is { } first)
            {
                Walk(first, new List<object>(path) { 0 });
            }
        }
        Walk(root, []);
        JsonNode?[] replacements =
        [
            null, JsonValue.Create(7), JsonValue.Create("x"), JsonValue.Create(true), new JsonArray(), new JsonObject(),
            JsonValue.Create(string.Empty), JsonValue.Create("\0"), JsonValue.Create(new string('9', 400)),
        ];
        foreach (var path in paths)
        {
            var label = string.Join("/", path);
            yield return (label + " removed", Edit(valid, path, remove: true, null), true);
            foreach (var replacement in replacements)
                yield return ($"{label} as {replacement?.ToJsonString() ?? "null"}", Edit(valid, path, remove: false, replacement?.DeepClone()), false);
        }
    }

    private static byte[] Edit(byte[] valid, List<object> path, bool remove, JsonNode? value)
    {
        var root = JsonNode.Parse(valid)!;
        JsonNode parent = root;
        foreach (var step in path.Take(path.Count - 1))
            parent = step is string name ? parent[name]! : parent[(int)step]!;
        var last = (string)path[^1];
        if (remove) parent.AsObject().Remove(last);
        else parent[last] = value;
        return Encoding.UTF8.GetBytes(root.ToJsonString());
    }

    /// <summary>Every variant must end in a protocol rejection or be read; a removal must never be read.</summary>
    private static List<string> NonProtocolFailures(byte[] valid, Action<byte[]> read)
    {
        var failures = new List<string>();
        foreach (var (label, body, removal) in Variants(valid))
        {
            var error = Record.Exception(() => read(body));
            if (error is null && removal)
                failures.Add($"{label}: accepted");
            else if (error is not null and not WorkerProtocolException)
                failures.Add($"{label}: {error.GetType().Name}");
        }
        return failures;
    }

    [Fact]
    public void B1_AssignmentMissingJobRevisionIsAProtocolRejection()
    {
        var body = JsonNode.Parse(WorkerAssignmentWriter.Serialize(StaticAssignment()))!.AsObject();
        body["attempt"]!.AsObject().Remove("jobRevision");
        var exception = Record.Exception(() => WorkerAssignmentReader.Read(Encoding.UTF8.GetBytes(body.ToJsonString()), Now.AddSeconds(1)));
        Assert.Equal(WorkerRejectionCode.Syntax, Assert.IsType<WorkerProtocolException>(exception).Code);
    }

    [Fact]
    public void B1_EveryAssignmentMemberRemovedOrRetypedIsAProtocolRejection()
    {
        var failures = NonProtocolFailures(WorkerAssignmentWriter.Serialize(StaticAssignment()),
            body => WorkerAssignmentReader.Read(body, Now.AddSeconds(1)));
        foreach (var failure in failures) _output.WriteLine(failure);
        Assert.Empty(failures);
    }

    [Fact]
    public void B1_EveryReportAndHelloMemberRemovedOrRetypedIsAProtocolRejection()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var failures = new List<string>();
        foreach (var frame in new[]
                 {
                     WorkerReportFrame.Accepted(a, b), WorkerReportFrame.Rejected(WorkerRejectionCode.Syntax, a, b),
                     WorkerReportFrame.Rejected(WorkerRejectionCode.Frame, null, null), WorkerReportFrame.Result(a, b, 0, "{\"ok\":true}", WorkerAuditReport.Clean),
                 })
        {
            failures.AddRange(NonProtocolFailures(frame.Serialize(), body => WorkerReportFrame.Parse(body)).Select(f => frame.Kind + ": " + f));
        }
        failures.AddRange(NonProtocolFailures(new WorkerHelloFrame(2, "synthetic").Serialize(), body => WorkerHelloFrame.Parse(body)).Select(f => "hello: " + f));
        foreach (var failure in failures) _output.WriteLine(failure);
        Assert.Empty(failures);
    }

    [Theory]
    [InlineData("{\"kind\":\"hello\",\"protocol\":2,\"build\":\"\\ud800\"}")]
    [InlineData("{\"kind\":\"hello\",\"protocol\":2,\"build\":\"x\",\"\\udfff\":1}")]
    public void B1_AnUndecodableStringIsASyntaxRejection(string json)
    {
        var exception = Record.Exception(() => WorkerHelloFrame.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(WorkerRejectionCode.Syntax, Assert.IsType<WorkerProtocolException>(exception).Code);
    }

    [Fact]
    public async Task B1_WorkerRefusesAMissingMemberWithAFixedCorrelatedRejection()
    {
        var assignment = HostAssignment();
        var body = JsonNode.Parse(WorkerAssignmentWriter.Serialize(assignment))!.AsObject();
        body["attempt"]!.AsObject().Remove("jobRevision");
        var psi = new ProcessStartInfo(Path.Combine(Bin, WorkerExecutableSelection.ApphostFileName))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { WorkerProtocolConstants.WorkerCommand },
            WorkingDirectory = _dir,
        };
        psi.Environment[WorkerProtocolConstants.ProtocolMarkerEnvironmentName] = WorkerLaunchMarker.For(assignment).Format();
        using var process = Process.Start(psi)!;
        try
        {
            var stderr = process.StandardError.ReadToEndAsync();
            var control = process.StandardOutput.BaseStream;
            Assert.Equal(WorkerFrameReadStatus.Frame, (await WorkerFrameCodec.ReadAsync(control, 1024, Bound)).Status);
            await WorkerFrameCodec.WriteAsync(process.StandardInput.BaseStream, Encoding.UTF8.GetBytes(body.ToJsonString()),
                WorkerProtocolConstants.AssignmentMaximumBytes);
            process.StandardInput.Close();
            var report = await WorkerFrameCodec.ReadAsync(control, 1024, Bound);
            using var exitWait = new CancellationTokenSource(Bound);
            await process.WaitForExitAsync(exitWait.Token);
            _output.WriteLine((await stderr).Split('\n').FirstOrDefault() ?? string.Empty);
            Assert.Equal(WorkerFrameReadStatus.Frame, report.Status);
            var rejected = WorkerReportFrame.Parse(report.Body!);
            Assert.Equal(WorkerProtocolException.Format(WorkerRejectionCode.Syntax), rejected.RejectionCode);
            Assert.Equal(assignment.AttemptId, rejected.Correlation?.AttemptId);
            Assert.Equal(2, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task B1_InputThatNeverEndsIsAFixedFrameRejection()
    {
        var assignment = HostAssignment();
        var psi = new ProcessStartInfo(Path.Combine(Bin, WorkerExecutableSelection.ApphostFileName))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { WorkerProtocolConstants.WorkerCommand },
            WorkingDirectory = _dir,
        };
        psi.Environment[WorkerProtocolConstants.ProtocolMarkerEnvironmentName] = WorkerLaunchMarker.For(assignment).Format();
        using var process = Process.Start(psi)!;
        try
        {
            var stderr = process.StandardError.ReadToEndAsync();
            var control = process.StandardOutput.BaseStream;
            Assert.Equal(WorkerFrameReadStatus.Frame, (await WorkerFrameCodec.ReadAsync(control, 1024, Bound)).Status);
            // The assignment arrives, but the parent never ends the worker's input.
            await WorkerFrameCodec.WriteAsync(process.StandardInput.BaseStream, WorkerAssignmentWriter.Serialize(assignment),
                WorkerProtocolConstants.AssignmentMaximumBytes);
            var report = await WorkerFrameCodec.ReadAsync(control, 1024, Bound);
            using var exitWait = new CancellationTokenSource(Bound);
            await process.WaitForExitAsync(exitWait.Token);
            _output.WriteLine((await stderr).Split('\n').FirstOrDefault() ?? string.Empty);
            Assert.Equal(WorkerFrameReadStatus.Frame, report.Status);
            var rejected = WorkerReportFrame.Parse(report.Body!);
            Assert.Equal(WorkerProtocolConstants.KindRejected, rejected.Kind);
            Assert.Equal(WorkerProtocolException.Format(WorkerRejectionCode.Frame), rejected.RejectionCode);
            Assert.Equal(2, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    [Theory]
    [InlineData("trailing-after-result", ColdWorkerObservation.AcceptedNoResult)]
    [InlineData("trailing-after-rejected", ColdWorkerObservation.DeliveryUncertain)]
    public async Task B1_TrailingBytesAfterATerminalFrameDowngradeTheOutcome(string behavior, ColdWorkerObservation expected)
    {
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(FakeRequest(behavior, HostAssignment()), new Gate()));
        Assert.Equal(expected, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.TerminalUnconfirmed, outcome.Reason);
    }

    [Fact]
    public async Task B1_PositiveControl_ACleanEndAfterTheResultIsCompleted()
    {
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(FakeRequest("complete", HostAssignment()), new Gate()));
        Assert.Equal(ColdWorkerObservation.Completed, outcome.Observation);
        Assert.True(outcome.ProcessExited);
    }

    private sealed class FailingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("synthetic read failure");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task B1_AFailedEndOfInputReadIsNotACleanEnd()
    {
        Assert.Equal(WorkerStreamEnd.Failed, await WorkerFrameCodec.ExpectEndOfStreamAsync(new FailingStream(), TimeSpan.FromSeconds(5)));
    }

    // ── B2: CF v4 provenance and provider coherence, digest recomputed ───────────────────────────

    private static WorkerConfigurationProjection Base() =>
        WorkerConfigurationProjector.Project(
            [WorkerConfigurationLayers.FromValues(WorkerSettingSources.Operator, new Dictionary<string, string?>
            {
                ["Security:AllowedHosts:0"] = "a.example.com",
            })],
            new WorkerAssignmentInput
            {
                Kind = WorkerAssignmentKind.HostJob,
                ParentValues = new Dictionary<string, string?> { [WorkerAssignmentFactory.RequireUseGrantsPath] = "true" },
            }).GetProjectionOrThrow();

    private static byte[] Transport(WorkerConfigurationProjection projection)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer)) WorkerConfigurationTransport.Write(writer, projection);
        return buffer.ToArray();
    }

    private static byte[] Forge(Action<Dictionary<string, WorkerProjectedSetting>> mutate)
    {
        var settings = new Dictionary<string, WorkerProjectedSetting>(Base().Settings, StringComparer.OrdinalIgnoreCase);
        mutate(settings);
        var frozen = settings.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        var digest = WorkerConfigurationProjector.ComputeDigest(WorkerSettingCatalog.ContractVersion, WorkerAssignmentKind.HostJob, frozen, WorkerSettingCatalog.Entries);
        return Transport(new WorkerConfigurationProjection(WorkerSettingCatalog.ContractVersion, WorkerAssignmentKind.HostJob, frozen, [], digest));
    }

    private static WorkerProjectedSetting Scalar(string path, string value, string source) =>
        new(path, WorkerSettingShape.Scalar, WorkerProjectedState.Values, value, [], source);

    private static WorkerProjectedSetting List(string path, string source, params (int Index, string Value, string Source)[] elements) =>
        new(path, WorkerSettingShape.List, elements.Length == 0 ? WorkerProjectedState.Empty : WorkerProjectedState.Values, null,
            [.. elements.Select(e => new WorkerListElement(e.Index, e.Value, e.Source))], source);

    public static TheoryData<string> ForgedProjections() =>
    [
        "fixed setting with assignment provenance",
        "tuning setting with assignment provenance",
        "union member with assignment provenance",
        "layer list with an assignment element",
        "assignment element before a layer element",
        "layer list without an element from its source",
        "provider field without its provider",
        "provider field for another provider",
        "provider the worker cannot construct",
        "assignment require-flag that lowers",
        "assignment permit-flag that widens",
        "assignment ceiling at the unlimited sentinel",
    ];

    private static Action<Dictionary<string, WorkerProjectedSetting>> ForgeCase(string label) => label switch
    {
        "fixed setting with assignment provenance" => s => s["Security:PathProtectionMode"] =
            Scalar("Security:PathProtectionMode", WorkerSettingCatalog.Entries["Security:PathProtectionMode"].AllowedValues[0], "assignment"),
        "tuning setting with assignment provenance" => s => s["Engine:BatchSize"] = Scalar("Engine:BatchSize", "100", "assignment"),
        "union member with assignment provenance" => s => s["Security:AllowedDockerImages"] =
            List("Security:AllowedDockerImages", "assignment", (0, "registry.example.com/app", "assignment")),
        "layer list with an assignment element" => s => s["Security:AllowedHosts"] =
            List("Security:AllowedHosts", "Operator", (0, "a.example.com", "Operator"), (1, "b.example.com", "assignment")),
        "assignment element before a layer element" => s => s["Security:AllowedHosts"] =
            List("Security:AllowedHosts", "assignment", (0, "b.example.com", "assignment"), (1, "a.example.com", "Operator")),
        "layer list without an element from its source" => s => s["Security:AllowedHosts"] =
            List("Security:AllowedHosts", "Policy", (0, "a.example.com", "Operator")),
        "provider field without its provider" => s => s["Governance:Secrets:EnvironmentPrefix"] =
            Scalar("Governance:Secrets:EnvironmentPrefix", "SYNTHETIC_", "Operator"),
        "provider field for another provider" => s =>
        {
            s["Governance:Secrets:Provider"] = Scalar("Governance:Secrets:Provider", "Environment", "Operator");
            s["Governance:Secrets:OsStoreRoot"] = Scalar("Governance:Secrets:OsStoreRoot", Path.Combine(Path.GetTempPath(), "synthetic-store"), "Operator");
        }
        ,
        "provider the worker cannot construct" => s => s["Governance:Secrets:Provider"] = Scalar("Governance:Secrets:Provider", "HttpsVault", "Operator"),
        "assignment require-flag that lowers" => s => s["Security:RequireSpillEncryption"] = Scalar("Security:RequireSpillEncryption", "false", "assignment"),
        "assignment permit-flag that widens" => s => s["Engine:AllowPlaintextSecrets"] = Scalar("Engine:AllowPlaintextSecrets", "true", "assignment"),
        "assignment ceiling at the unlimited sentinel" => s => s["Engine:MaxRowsProcessed"] = Scalar("Engine:MaxRowsProcessed", "0", "assignment"),
        _ => throw new ArgumentOutOfRangeException(nameof(label)),
    };

    [Theory]
    [MemberData(nameof(ForgedProjections))]
    public void B2_ProjectionTheParentCannotProduceIsRefused(string label)
    {
        using var document = JsonDocument.Parse(Forge(ForgeCase(label)));
        var exception = Record.Exception(() => WorkerConfigurationTransport.Read(document.RootElement));
        Assert.Equal(WorkerRejectionCode.Configuration, Assert.IsType<WorkerProtocolException>(exception).Code);
    }

    [Fact]
    public void B2_PositiveControl_TheUnforgedBaseProjectionIsRead()
    {
        using var document = JsonDocument.Parse(Forge(_ => { }));
        Assert.Equal(Base().Digest, WorkerConfigurationTransport.Read(document.RootElement).Digest);
    }

    public static TheoryData<string, string?, string[]?> GenuineRestrictions() => new()
    {
        { "Security:RequireSpillEncryption", "true", null },
        { "Engine:AllowPlaintextSecrets", "false", null },
        { "Engine:MaxRowsProcessed", "1000", null },
        { "Security:AllowedHosts", null, ["a.example.com"] },
    };

    [Theory]
    [MemberData(nameof(GenuineRestrictions))]
    public void B2_PositiveControl_GenuineNarrowingSurvivesTheTransport(string path, string? scalar, string[]? values)
    {
        var projection = WorkerConfigurationProjector.Project(
            [WorkerConfigurationLayers.FromValues(WorkerSettingSources.Operator, new Dictionary<string, string?>
            {
                ["Security:AllowedHosts:0"] = "a.example.com",
                ["Security:AllowedHosts:1"] = "b.example.com",
            })],
            new WorkerAssignmentInput
            {
                Kind = WorkerAssignmentKind.HostJob,
                ParentValues = new Dictionary<string, string?> { [WorkerAssignmentFactory.RequireUseGrantsPath] = "true" },
                Restrictions = new Dictionary<string, WorkerSettingRestriction> { [path] = new(values, scalar) },
            }).GetProjectionOrThrow();
        _output.WriteLine($"projected source: {projection.Settings[path].Source}");
        using var document = JsonDocument.Parse(Transport(projection));
        Assert.Equal(projection.Digest, WorkerConfigurationTransport.Read(document.RootElement).Digest);
    }

    // ── B3: explicit scope and route binding ─────────────────────────────────────────────────────

    [Fact]
    public void B3_MissingTenantWithoutAnExplicitUnscopedDeclarationIsRefused()
    {
        var body = WorkerAssignmentWriter.Serialize(StaticAssignment(explicitlyUnscoped: false));
        var exception = Record.Exception(() => WorkerAssignmentReader.Read(body, Now.AddSeconds(1)));
        Assert.Equal(WorkerRejectionCode.Identity, Assert.IsType<WorkerProtocolException>(exception).Code);
    }

    [Fact]
    public void B3_PositiveControl_AnExplicitlyUnscopedAssignmentIsRead()
    {
        var read = WorkerAssignmentReader.Read(WorkerAssignmentWriter.Serialize(StaticAssignment()), Now.AddSeconds(1));
        Assert.True(read.ExplicitlyUnscoped);
        Assert.Null(read.TenantId);
    }

    [Fact]
    public void B3_FactoryRefusesARouteForAnotherTenant()
    {
        // The baseline paired tenant A's route with tenant B's projection. The factory now projects
        // for the route itself, so the remaining pairing is a scope naming another tenant.
        var (path, bytes) = WriteScript(Path.Combine(_dir, "run"));
        var route = Route(path, bytes, "tenant-synthetic-a", Path.Combine(_dir, "run", "caller.tok"), "synthetic-key")
            with
        { Scope = WorkerRouteScope.ForTenant("tenant-synthetic-b") };
        Assert.Equal(WorkerAssignmentRefusals.ScopeMismatch,
            Assert.Throws<WorkerAssignmentRefusedException>(() => Issue(route)).Reason);
    }

    [Fact]
    public void B3_TheSessionRootIsDerivedForTheRoutesOwnTenant()
    {
        var (path, bytes) = WriteScript(Path.Combine(_dir, "run"));
        var assignment = Issue(Route(path, bytes, "tenant-synthetic-a", Path.Combine(_dir, "run", "caller.tok"), "synthetic-key"));
        Assert.Equal(Path.Combine(_dir, "tenant-sessions", "tenant-synthetic-a"),
            WorkerContractConfiguration.Build(assignment.Configuration)[WorkerAssignmentFactory.SessionRootPath]);
        Assert.Equal("tenant-synthetic-a", assignment.TenantId);
    }

    [Fact]
    public void B3_FactoryRefusesARouteWithoutAnExplicitScope()
    {
        var (path, bytes) = WriteScript(Path.Combine(_dir, "run"));
        var tenantIdentityUndeclared = Route(path, bytes, "tenant-synthetic-a", Path.Combine(_dir, "run", "caller.tok"), "synthetic-key")
            with
        { Scope = WorkerRouteScope.Unscoped };
        Assert.Equal(WorkerAssignmentRefusals.ScopeMismatch,
            Assert.Throws<WorkerAssignmentRefusedException>(() => Issue(tenantIdentityUndeclared)).Reason);
        Assert.Throws<ArgumentNullException>(() => Issue(Route(path, bytes) with { Scope = null! }));
    }

    [Fact]
    public void B3_AJoblessRunRefusesAnEnvelopeIssuedForAJob()
    {
        var key = ProcessCallerIdentityEnvelope.CreateRunKey();
        var hash = ProcessCallerIdentityEnvelope.ComputeScriptHash("SELECT 1;"u8.ToArray());
        var identity = new ExecutionIdentity { EffectiveUser = "synthetic-user", RealUser = "synthetic-user", IsAdmin = false };
        var forJob = ProcessCallerIdentityEnvelope.Create(identity, "synthetic-job", hash, key);
        Assert.Throws<UnauthorizedAccessException>(() =>
            ProcessCallerIdentityEnvelope.ValidateAndConsume(forJob, key, hash, expectedJobId: null, replayGuard: new(), exactJobBinding: true));
        var jobless = ProcessCallerIdentityEnvelope.Create(identity, null, hash, key);
        Assert.Equal("synthetic-user", ProcessCallerIdentityEnvelope.ValidateAndConsume(
            jobless, key, hash, expectedJobId: null, replayGuard: new(), exactJobBinding: true).EffectiveUser);
    }

    // ── B4: run-directory confinement of staged files and workspace policy ───────────────────────

    [Fact]
    public async Task B4_AWorkspacePolicyAboveTheRunDirectoryRefusesWithoutEchoingIt()
    {
        var marker = "SYNTHETIC-POLICY-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(_dir, WorkspacePolicyLoader.FileName), $"{{\"schemaVersion\":\"{marker}\"}}");
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(RealRequest(HostAssignment(Path.Combine(_dir, "run"))), new Gate()));
        Assert.DoesNotContain(marker, outcome.StandardError, StringComparison.Ordinal);
        Assert.Equal(ColdWorkerObservation.Rejected, outcome.Observation);
        Assert.Equal(WorkerProtocolException.Format(WorkerRejectionCode.WorkspacePolicy), outcome.RejectionCode);
    }

    [Fact]
    public async Task B4_AnInvalidRunDirectoryPolicyRefusesWithoutEchoingIt()
    {
        var marker = "SYNTHETIC-POLICY-" + Guid.NewGuid().ToString("N");
        var run = Path.Combine(_dir, "run");
        var assignment = HostAssignment(run);
        File.WriteAllText(Path.Combine(run, WorkspacePolicyLoader.FileName), $"{{\"schemaVersion\":\"{marker}\"}}");
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(RealRequest(assignment), new Gate()));
        Assert.DoesNotContain(marker, outcome.StandardError, StringComparison.Ordinal);
        Assert.Equal(ColdWorkerObservation.Rejected, outcome.Observation);
        Assert.Equal(WorkerProtocolException.Format(WorkerRejectionCode.WorkspacePolicy), outcome.RejectionCode);
    }

    [Fact]
    public async Task B4_PositiveControl_AValidRunDirectoryPolicyIsAdmitted()
    {
        var run = Path.Combine(_dir, "run");
        // v3: the parent stages the policy before it issues, and binds those bytes.
        var policy = Encoding.UTF8.GetBytes("{\"schemaVersion\":\"1.0\"}");
        Directory.CreateDirectory(run);
        File.WriteAllBytes(Path.Combine(run, WorkspacePolicyLoader.FileName), policy);
        var assignment = HostAssignment(run, workspacePolicy: policy);
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(RealRequest(assignment), new Gate()));
        Assert.Equal(ColdWorkerObservation.Completed, outcome.Observation);
        Assert.Equal(0, outcome.ResultExitCode);
    }

    [Fact]
    public void B4_AnOversizedRunDirectoryPolicyIsRefused()
    {
        var run = Path.Combine(_dir, "run");
        Directory.CreateDirectory(run);
        File.WriteAllText(Path.Combine(run, WorkspacePolicyLoader.FileName),
            // Valid JSON padded with whitespace: only the size bound can refuse it.
            "{\"schemaVersion\":\"1.0\"}" + new string(' ', WorkerRunDirectory.WorkspacePolicyMaximumBytes));
        Assert.Equal(WorkerRejectionCode.WorkspacePolicy,
            Assert.Throws<WorkerProtocolException>(() => WorkerRunDirectory.AdmitWorkspacePolicy(run)).Code);
    }

    [Fact]
    public void B4_AnInstalledAdmissionIsTheOnlyPolicyLookupsSee()
    {
        // A policy file sits in the directory a lookup starts from; the admission says "none".
        var run = Path.Combine(_dir, "run");
        Directory.CreateDirectory(run);
        File.WriteAllText(Path.Combine(run, WorkspacePolicyLoader.FileName), "{\"schemaVersion\":\"1.0\"}");
        using (WorkspacePolicyLoader.InstallAdmitted(WorkspacePolicyAdmission.None))
        {
            Assert.Null(WorkspacePolicyLoader.Find(run));
            Assert.False(WorkspacePolicyLoader.Load(Path.Combine(run, WorkspacePolicyLoader.FileName)).IsValid);
        }
        // Positive control: outside an admission the ordinary lookup is unchanged.
        Assert.Equal(Path.Combine(run, WorkspacePolicyLoader.FileName), WorkspacePolicyLoader.Find(run));
    }

    [Fact]
    public async Task B4_AnEnvelopeOutsideTheRunDirectoryIsRefused()
    {
        var assignment = TenantAssignment(Path.Combine(_dir, "run"), Path.Combine(_dir, "elsewhere", "caller.tok"));
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(RealRequest(assignment), new Gate()));
        Assert.Equal(ColdWorkerObservation.Rejected, outcome.Observation);
        Assert.Equal(WorkerProtocolException.Format(WorkerRejectionCode.Identity), outcome.RejectionCode);
        // Nothing outside the run directory was consumed.
        Assert.True(File.Exists(Path.Combine(_dir, "elsewhere", "caller.tok")));
    }

    [Fact]
    public async Task B4_PositiveControl_AnEnvelopeInTheRunDirectoryIsConsumed()
    {
        var envelope = Path.Combine(_dir, "run", "caller.tok");
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(RealRequest(TenantAssignment(Path.Combine(_dir, "run"), envelope)), new Gate()));
        Assert.Equal(ColdWorkerObservation.Completed, outcome.Observation);
        Assert.False(File.Exists(envelope));
    }

    // ── B5: bounded delivery, teardown and cancellation ─────────────────────────────────────────

    [Fact]
    public async Task B5_ABlockedDeliveryWriteIsUncertainWithinItsBound()
    {
        var variables = Enumerable.Range(0, 64).ToDictionary(i => "@v" + i, _ => new string('x', 30_000));
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(FakeRequest("never-read", HostAssignment(variables: variables)), new Gate()));
        Assert.Equal(ColdWorkerObservation.DeliveryUncertain, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.DeliveryWriteTimeout, outcome.Reason);
        Assert.False(FakeWorkerAlive());
    }

    [Fact]
    public async Task B5_ASilentGateIsNotDeliveredWithinItsBound()
    {
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(FakeRequest("complete", HostAssignment()), new SilentGate()));
        Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.DeliveryGateTimeout, outcome.Reason);
        Assert.False(FakeWorkerAlive());
    }

    [Fact]
    public async Task B5_CancellationBeforeTheWriteIsNotDelivered()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var request = FakeRequest("complete", HostAssignment()) with { GateTimeout = TimeSpan.FromSeconds(30) };
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(request, new SilentGate(), cancel.Token));
        Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation);
        Assert.True(outcome.Cancelled);
        Assert.False(FakeWorkerAlive());
    }

    [Fact]
    public async Task B5_CancellationDuringTheWriteIsUncertain()
    {
        // Bytes may already be in the pipe: cancellation never turns that into proven non-delivery.
        var variables = Enumerable.Range(0, 64).ToDictionary(i => "@v" + i, _ => new string('x', 30_000));
        var request = FakeRequest("never-read", HostAssignment(variables: variables)) with { DeliveryTimeout = TimeSpan.FromSeconds(40) };
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(request, new Gate(), cancel.Token));
        Assert.Equal(ColdWorkerObservation.DeliveryUncertain, outcome.Observation);
        Assert.True(outcome.Cancelled);
        Assert.False(FakeWorkerAlive());
    }

    [Fact]
    public async Task B5_DiagnosticsHeldByADescendantDoNotBlockTheOutcome()
    {
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(FakeRequest("stderr-held", HostAssignment()), new Gate()));
        Assert.Equal(ColdWorkerObservation.Completed, outcome.Observation);
        Assert.False(outcome.StandardErrorComplete);
        Assert.True(outcome.StandardErrorTruncated);
    }

    [Fact]
    public async Task B5_CancellationAfterAcceptanceReturnsAnObservationAndEndsTheWorker()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(FakeRequest("accept-then-hang", HostAssignment()), new Gate(), cancel.Token));
        Assert.Equal(ColdWorkerObservation.AcceptedNoResult, outcome.Observation);
        Assert.True(outcome.Cancelled);
        Assert.True(outcome.ProcessExited);
        Assert.False(FakeWorkerAlive());
    }

    [Fact]
    public async Task B5_AResultWithoutEndOfStreamIsNotConfirmed()
    {
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(FakeRequest("result-then-hang", HostAssignment()), new Gate()));
        Assert.Equal(ColdWorkerObservation.AcceptedNoResult, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.TerminalUnconfirmed, outcome.Reason);
        Assert.False(FakeWorkerAlive());
    }

    // ── B6: one trusted executable selection for check and launch ───────────────────────────────

    private string InstallationCopy(string name)
    {
        var root = Path.Combine(_dir, name);
        WorkerTestInstallation.CreateDirectory(root);
        File.Copy(Path.Combine(Bin, WorkerExecutableSelection.ApphostFileName), Path.Combine(root, WorkerExecutableSelection.ApphostFileName));
        File.Copy(Path.Combine(Bin, WorkerExecutableSelection.AssemblyFileName), Path.Combine(root, WorkerExecutableSelection.AssemblyFileName));
        return root;
    }

    private static string Refusal(Func<WorkerExecutableSelection> select) =>
        Assert.Throws<WorkerExecutableRefusedException>(() => select().Dispose()).Reason;

    [Theory]
    [InlineData("parent-segment")]
    [InlineData("relative")]
    public void B6_ANonCanonicalInstallationRootIsRefused(string form)
    {
        var bin = Path.TrimEndingDirectorySeparator(Bin);
        var root = form == "relative"
            ? Path.GetRelativePath(Directory.GetCurrentDirectory(), bin)
            : Path.Combine(bin, "..", Path.GetFileName(bin));
        Assert.Equal(WorkerExecutableRefusals.RootInvalid, Refusal(() => WorkerExecutableSelection.Resolve(root)));
    }

    [Fact]
    public async Task B6_AnExecutableReplacedAfterSelectionIsNeverRun()
    {
        var root = InstallationCopy("install");
        var apphost = Path.Combine(root, WorkerExecutableSelection.ApphostFileName);
        var ranMarker = Path.Combine(_dir, "replacement-ran");
        var selection = Hold(WorkerExecutableSelection.Resolve(root));
        var substitute = Path.Combine(_dir, "substitute");
        bool replaced;
        if (OperatingSystem.IsWindows())
        {
            File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), substitute, overwrite: true);
            // Every way a writer with the same permissions could change the bits behind the held
            // selection: rename it aside and put another file at its path, write into it in place, or
            // move another file over it. Only the hold's sharing mode stops the first two.
            replaced = Attempt("rename aside", () =>
                {
                    File.Move(apphost, apphost + ".aside");
                    File.Move(substitute, apphost);
                })
                | Attempt("write in place", () =>
                {
                    using var writer = File.OpenHandle(apphost, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    RandomAccess.Write(writer, "MZ"u8, 0);
                })
                | Attempt("move over", () => File.Move(substitute, apphost, overwrite: true));
        }
        else
        {
            File.WriteAllText(substitute, $"#!/bin/sh\necho ran > '{ranMarker}'\n");
            File.SetUnixFileMode(substitute, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            replaced = Attempt("move over", () => File.Move(substitute, apphost, overwrite: true));
        }
        var gate = new Gate();
        var outcome = await Bounded(ColdWorkerLauncher.RunAsync(new ColdWorkerLaunchRequest
        {
            Executable = selection,
            Assignment = HostAssignment(),
            ExpectedBuild = selection.Build,
            StartupTimeout = TimeSpan.FromSeconds(20),
            AcceptanceTimeout = Bound,
            ResultTimeout = Bound,
        }, gate));
        _output.WriteLine($"replaced={replaced} replacement-ran={File.Exists(ranMarker)}");
        // Windows: the held selection makes the replacement impossible. Linux: the rename succeeds,
        // but the launch runs the held file, so the replacement never runs.
        if (OperatingSystem.IsWindows()) Assert.False(replaced);
        Assert.False(File.Exists(ranMarker));
        // The copy holds no runtime files, so the selected worker cannot start: never delivered.
        Assert.NotEqual(ColdWorkerObservation.Completed, outcome.Observation);
        Assert.Equal(0, gate.Calls);
    }

    [Fact]
    public void B6_ABroadlyWritableExecutableIsRefused()
    {
        var root = InstallationCopy("open-install");
        MakeBroadlyWritable(Path.Combine(root, WorkerExecutableSelection.ApphostFileName), directory: false);
        Assert.Equal(WorkerExecutableRefusals.BroadlyWritable, Refusal(() => WorkerExecutableSelection.Resolve(root)));
    }

    [Fact]
    public void B6_ABroadlyWritableAssemblyIsRefused()
    {
        var root = InstallationCopy("open-assembly");
        MakeBroadlyWritable(Path.Combine(root, WorkerExecutableSelection.AssemblyFileName), directory: false);
        Assert.Equal(WorkerExecutableRefusals.BroadlyWritable, Refusal(() => WorkerExecutableSelection.Resolve(root)));
    }

    [Fact]
    public void B6_ABroadlyWritableInstallationRootIsRefused()
    {
        var root = InstallationCopy("open-root");
        MakeBroadlyWritable(root, directory: true);
        Assert.Equal(WorkerExecutableRefusals.RootBroadlyWritable, Refusal(() => WorkerExecutableSelection.Resolve(root)));
    }

    [Fact]
    public void B6_PositiveControl_APrivateInstallationCopyIsSelected()
    {
        using var selection = WorkerExecutableSelection.Resolve(InstallationCopy("private-install"));
        Assert.Equal(Worker().Build, selection.Build);
    }

    [Fact]
    public void B6_ALinkedInstallationRootIsRefused()
    {
        var target = InstallationCopy("link-target");
        var link = Path.Combine(_dir, "linked-root");
        if (OperatingSystem.IsWindows())
        {
            // A directory junction needs no privilege.
            using var mklink = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", link, target }, UseShellExecute = false, RedirectStandardOutput = true })!;
            mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(link, target);
        }
        Assert.Equal(WorkerExecutableRefusals.RootLinked, Refusal(() => WorkerExecutableSelection.Resolve(link)));
    }

    [Fact]
    public void B6_AnUnreadableBuildIsRefused()
    {
        var root = InstallationCopy("garbled");
        File.WriteAllText(Path.Combine(root, WorkerExecutableSelection.AssemblyFileName), "not an assembly");
        Assert.Equal(WorkerExecutableRefusals.BuildUnreadable, Refusal(() => WorkerExecutableSelection.Resolve(root)));
    }

    private static void MakeBroadlyWritable(string path, bool directory)
    {
        if (OperatingSystem.IsWindows())
        {
            var everyone = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.WorldSid, null);
            var rule = new System.Security.AccessControl.FileSystemAccessRule(
                everyone, System.Security.AccessControl.FileSystemRights.Write, System.Security.AccessControl.AccessControlType.Allow);
            if (directory)
            {
                // A fresh protected list: an inherited temp-directory ACL may not be canonical.
                var acl = new System.Security.AccessControl.DirectorySecurity();
                acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    System.Security.Principal.WindowsIdentity.GetCurrent().User!, System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
                acl.AddAccessRule(rule);
                new DirectoryInfo(path).SetAccessControl(acl);
            }
            else
            {
                var info = new FileInfo(path);
                var acl = info.GetAccessControl();
                acl.AddAccessRule(rule);
                info.SetAccessControl(acl);
            }
        }
        else
        {
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.OtherWrite);
        }
    }
}

internal static class WorkerTestInstallation
{
    internal static void CreateDirectory(string root)
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var acl = new System.Security.AccessControl.DirectorySecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                identity.User!, System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            new DirectoryInfo(root).Create(acl);
        }
        else
        {
            Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
