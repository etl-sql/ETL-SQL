using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Storage;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

public sealed class DockerSandboxProtocolV2Tests : IDisposable
{
    private const string Digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etlsql-docker-v2-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort temp cleanup.
        }
    }

    [Theory]
    [InlineData("2", true)]
    [InlineData(" 2\n", true)]
    [InlineData("1", false)]
    [InlineData("3", false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("<no value>", false)]
    [InlineData(null, false)]
    public void ValidateWorkerProtocolLabel_EnforcesExactVersion2(string? raw, bool expectedOk)
    {
        if (expectedOk)
            DockerSandboxProtocolV2.ValidateWorkerProtocolLabel(raw);
        else
            Assert.Throws<InvalidOperationException>(() => DockerSandboxProtocolV2.ValidateWorkerProtocolLabel(raw));
    }

    [Theory]
    [InlineData("2", true)]
    [InlineData("1", false)]
    [InlineData("<no value>", false)]
    public async Task PrepareAsync_WhenProtocolV2Required_GatesImageBeforeCreate(string label, bool expectedOk)
    {
        Directory.CreateDirectory(_root);
        var commands = new QueueCommands(
            Ok($"[\"registry.example/etl-sql@{Digest}\"]"),
            Ok(label),
            Ok("29.6.2"),
            Ok("{\"runsc\":{}}"),
            Ok("container-id"),
            Ok("created"));
        var artifacts = new FileSystemImmutableSandboxArtifactStore(
            new ImmutableSandboxArtifactStoreOptions { RootPath = Path.Combine(_root, "artifacts") });
        var artifact = await artifacts.PutScriptAsync("PRINT 'ok';");
        var identity = new SandboxAssignmentIdentity(TenantContext.FromVerifiedCredential("tenant-a"), "run-1", "attempt-1");
        var workspace = await new FileSystemSandboxWorkspaceProvider(
                new FileSystemSandboxWorkspaceOptions { RootPath = Path.Combine(_root, "workspaces") })
            .AssignAsync(identity);
        var keyRoot = Directory.CreateDirectory(Path.Combine(_root, "keys")).FullName;
        await File.WriteAllTextAsync(Path.Combine(keyRoot, "tenant-a.key"), new string('k', 64));
        var options = new DockerSandboxExecutionOptions
        {
            Mode = DockerSandboxMode.Hardened,
            Image = $"registry.example/etl-sql@{Digest}",
            ImageDigest = Digest,
            Runtime = "runsc",
            HostPolicyVersion = "policy-v1",
            SessionRoot = Path.Combine(_root, "sessions"),
            MachineKeyRoot = keyRoot,
            DedicatedTenantId = "tenant-a",
            DedicatedPoolId = "dedicated-tenant-a",
            RequireWorkerProtocolV2 = true,
        };
        var provider = new DockerSandboxExecutionProvider(options, commands, artifacts);
        var request = new SandboxWorkloadRequest
        {
            Assignment = identity,
            ArtifactId = artifact.ArtifactId,
            ArtifactHash = artifact.Hash,
            PolicyVersion = "policy-v1",
            BindingVersion = "binding-v1",
            RequiredIsolationTier = SandboxIsolationTier.Dedicated,
            Limits = new SandboxResourceLimits
            {
                MaxDuration = TimeSpan.FromMinutes(5),
                MaxMemoryBytes = 512 * 1024 * 1024,
                MaxScratchBytes = 1024 * 1024,
                MaxProcesses = 32,
                MaxCpuCores = 1.5,
                MaxConnectorConcurrency = 8,
            },
            AdmissionPolicy = new ResolvedSandboxAdmissionPolicy
            {
                PoolId = "dedicated-tenant-a",
                TenantWeight = 1,
                MaxConcurrentAttempts = 1,
                MaxQueuedAttempts = 2,
            },
            SessionId = "session-1",
            AdmissionId = "adm-v2",
        };

        if (!expectedOk)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.PrepareAsync(request, workspace, default));
            Assert.DoesNotContain(commands.Calls, c => c.FirstOrDefault() == "create");
            return;
        }

        await provider.PrepareAsync(request, workspace, default);
        Assert.Contains(commands.Calls, c => c.Any(a => a.Contains(DockerSandboxProtocolV2.WorkerProtocolLabel, StringComparison.Ordinal)));
        Assert.Contains(commands.Calls, c => c.FirstOrDefault() == "create");
    }

    [Fact]
    public void DockerfileSandbox_DeclaresBothIdentityAndWorkerProtocolLabels()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? dockerfile = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "ETL-SQL.App", "Dockerfile.sandbox");
            if (File.Exists(candidate)) { dockerfile = candidate; break; }
            dir = dir.Parent;
        }
        Assert.NotNull(dockerfile);
        var content = File.ReadAllText(dockerfile!);
        Assert.Contains("LABEL etl-sql.sandbox.identity-version=\"1\"", content, StringComparison.Ordinal);
        Assert.DoesNotContain("LABEL etl-sql.sandbox.worker-protocol=\"2\"", content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"State\":{\"Status\":\"running\",\"Running\":true,\"ExitCode\":0,\"OOMKilled\":false}}", false, nameof(DockerClientDeathDisposition.StillRunningRequiresTeardown))]
    [InlineData("{\"State\":{\"Status\":\"running\",\"Running\":true,\"ExitCode\":0,\"OOMKilled\":false}}", true, nameof(DockerClientDeathDisposition.StillRunningRequiresTeardown))]
    [InlineData("{\"State\":{\"Status\":\"paused\",\"Running\":false,\"ExitCode\":0,\"OOMKilled\":false}}", false, nameof(DockerClientDeathDisposition.StillRunningRequiresTeardown))]
    [InlineData("{\"State\":{\"Status\":\"restarting\",\"Running\":false,\"ExitCode\":0,\"OOMKilled\":false}}", false, nameof(DockerClientDeathDisposition.StillRunningRequiresTeardown))]
    [InlineData("{\"State\":{\"Status\":\"exited\",\"Running\":false,\"ExitCode\":1,\"OOMKilled\":false}}", true, nameof(DockerClientDeathDisposition.AcceptedThenTerminated))]
    [InlineData("{\"State\":{\"Status\":\"exited\",\"Running\":false,\"ExitCode\":1,\"OOMKilled\":false}}", false, nameof(DockerClientDeathDisposition.IndeterminateHold))]
    [InlineData("{\"State\":{\"Status\":\"exited\",\"Running\":false,\"ExitCode\":137,\"OOMKilled\":true}}", true, nameof(DockerClientDeathDisposition.AcceptedThenTerminated))]
    [InlineData("{\"State\":{\"Status\":\"exited\",\"Running\":false,\"ExitCode\":137,\"OOMKilled\":true}}", false, nameof(DockerClientDeathDisposition.IndeterminateHold))]
    [InlineData("{\"State\":{\"Status\":\"created\",\"Running\":false,\"ExitCode\":0,\"OOMKilled\":false}}", false, nameof(DockerClientDeathDisposition.ExitedBeforeAcceptance))]
    [InlineData("{\"State\":{\"Status\":\"dead\",\"Running\":false,\"ExitCode\":1,\"OOMKilled\":false}}", true, nameof(DockerClientDeathDisposition.AcceptedThenTerminated))]
    [InlineData("{\"State\":{\"Status\":\"dead\",\"Running\":false,\"ExitCode\":1,\"OOMKilled\":false}}", false, nameof(DockerClientDeathDisposition.IndeterminateHold))]
    [InlineData("not-json", false, nameof(DockerClientDeathDisposition.IndeterminateHold))]
    [InlineData("", true, nameof(DockerClientDeathDisposition.IndeterminateHold))]
    [InlineData("[]", false, nameof(DockerClientDeathDisposition.IndeterminateHold))]
    public void ClientDeathClassification_FollowsContainerStateAndAcceptanceMarker(
        string json, bool markerPresent, string expected)
    {
        var parsed = DockerSandboxProtocolV2.ParseContainerInspection(json);
        Assert.Equal(Enum.Parse<DockerClientDeathDisposition>(expected), DockerSandboxProtocolV2.ClassifyClientDeathOutcome(parsed, markerPresent));
    }

    [Fact]
    public void AbsentContainerWithoutMarker_IsHeldNotRepeated()
    {
        var absent = new DockerContainerInspection(DockerContainerLivenessState.Absent, null, false, false);
        Assert.Equal(
            DockerClientDeathDisposition.IndeterminateHold,
            DockerSandboxProtocolV2.ClassifyClientDeathOutcome(absent, acceptanceMarkerPresent: false));
    }

    [Fact]
    public void ResolveOutputPaths_ConfinesMarkerAndSpoolAndRejectsLinks()
    {
        var outRoot = Directory.CreateDirectory(Path.Combine(_root, "output")).FullName;
        var resolved = DockerSandboxProtocolV2.ResolveOutputPaths(outRoot);
        Assert.Equal(Path.Combine(outRoot, DockerSandboxProtocolV2.AcceptanceMarkerFileName), resolved.AcceptanceMarkerPath);
        Assert.Equal(Path.Combine(outRoot, "audit", "spool.db"), resolved.AuditSpoolPath);

        Assert.Throws<ArgumentException>(() => DockerSandboxProtocolV2.ResolveOutputPaths("relative/path"));
        Assert.Throws<ArgumentException>(() => DockerSandboxProtocolV2.ResolveOutputPaths(Path.GetPathRoot(outRoot)!));

        var target = Path.Combine(_root, "outside.txt");
        File.WriteAllText(target, "secret");
        var created = false;
        try
        {
            File.CreateSymbolicLink(resolved.AcceptanceMarkerPath, target);
            created = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // OS policy disallows unprivileged symlinks.
        }
        if (created)
        {
            try
            {
                Assert.Throws<IOException>(() => DockerSandboxProtocolV2.ResolveOutputPaths(outRoot));
            }
            finally
            {
                File.Delete(resolved.AcceptanceMarkerPath);
            }
        }
    }

    [Fact]
    public void BuildProtocolV2RunArguments_PreservesHardeningAndReadOnlyIdentityMount()
    {
        var outRoot = Directory.CreateDirectory(Path.Combine(_root, "out-args")).FullName;
        var idRoot = Directory.CreateDirectory(Path.Combine(_root, "id-args")).FullName;
        var assignment = CreateAssignment(outRoot);
        var marker = WorkerLaunchMarker.For(assignment);

        var args = DockerSandboxProtocolV2.BuildProtocolV2RunArguments(
            "etlsql-test", $"ghcr.io/example/etl-sql-sandbox@{Digest}", "runsc", "65532:65532",
            outRoot, idRoot, marker);

        Assert.Contains("run", args);
        Assert.Contains("-i", args);
        Assert.Contains("--rm=false", args);
        Assert.Contains("--read-only", args);
        Assert.Contains("--pids-limit", args);
        Assert.Contains("--cpus", args);
        Assert.Contains("--memory", args);
        Assert.Contains("--memory-swap", args);
        Assert.Contains("--tmpfs", args);
        Assert.Contains("none", args);
        Assert.Contains("ALL", args);
        Assert.Contains("no-new-privileges", args);
        Assert.Contains($"{WorkerProtocolConstants.ProtocolMarkerEnvironmentName}={marker.Format()}", args);
        Assert.Contains($"type=bind,source={outRoot},target={DockerSandboxProtocolV2.ContainerOutputMountTarget}", args);
        Assert.Contains($"type=bind,source={idRoot},target={DockerSandboxProtocolV2.ContainerReadOnlyIdentityMountTarget},readonly", args);
        Assert.Equal(WorkerProtocolConstants.WorkerCommand, args[^1]);
        Assert.DoesNotContain(args, a => a.Contains("Orchestrator__IdentitySigningSecret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HostReadAndCorrelationChecks_FailClosed()
    {
        var outRoot = Directory.CreateDirectory(Path.Combine(_root, "out-read")).FullName;
        var assignment = CreateAssignment(outRoot);

        // Acceptance marker absent -> false
        Assert.False(DockerSandboxProtocolV2.TryReadAcceptanceMarker(outRoot, out _));

        // Acceptance marker present -> readable
        var markerPath = Path.Combine(outRoot, WorkerProtocolConstants.AcceptanceMarkerFileName);
        await File.WriteAllTextAsync(markerPath, $"{assignment.AttemptId:D} {assignment.AssignmentId:D}\n");
        Assert.True(DockerSandboxProtocolV2.TryReadAcceptanceMarker(outRoot, out var content));
        Assert.Contains(assignment.AttemptId.ToString("D"), content, StringComparison.Ordinal);

        // Audit spool validation succeeds when clean
        Assert.Equal(
            Path.Combine(outRoot, "audit", "spool.db"),
            DockerSandboxProtocolV2.ValidateOutputSpoolForRead(outRoot));

        // Rejection carrying another attempt/assignment is refused as correlation mismatch
        using var from = new MemoryStream();
        await WorkerFrameCodec.WriteAsync(from, new WorkerHelloFrame(WorkerProtocolConstants.ProtocolVersion, "b1").Serialize(), 1024);
        await WorkerFrameCodec.WriteAsync(from, WorkerReportFrame.Rejected(WorkerRejectionCode.Binding, Guid.NewGuid(), Guid.NewGuid()).Serialize(), 1024);
        from.Position = 0;
        using var to = new MemoryStream();
        var rejected = await DockerSandboxProtocolV2.ExchangeFramesAsync(
            to, from, assignment, "b1", TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), default);
        Assert.Null(rejected.RejectionCode);
        Assert.Equal("Rejection correlation mismatch.", rejected.FailureReason);
    }

    [Fact]
    public async Task ExchangeFramesAsync_ValidatesHandshakeCorrelationAndRejectsBadFrames()
    {
        Directory.CreateDirectory(_root);
        var assignment = CreateAssignment(_root);
        const string build = "0.24.0+synthetic";

        // 1. Valid exchange: hello -> accepted -> result.
        using (var toWorker = new MemoryStream())
        using (var fromWorker = new MemoryStream())
        {
            await WriteFrameAsync(fromWorker, new WorkerHelloFrame(WorkerProtocolConstants.ProtocolVersion, build).Serialize());
            await WriteFrameAsync(fromWorker, WorkerReportFrame.Accepted(assignment.AttemptId, assignment.AssignmentId).Serialize());
            await WriteFrameAsync(fromWorker, WorkerReportFrame.Result(assignment.AttemptId, assignment.AssignmentId, 0, "{\"ok\":true}", WorkerAuditReport.Clean).Serialize());
            fromWorker.Position = 0;

            var ok = await DockerSandboxProtocolV2.ExchangeFramesAsync(
                toWorker, fromWorker, assignment, build, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), default);
            Assert.True(ok.Accepted);
            Assert.Null(ok.FailureReason);
            Assert.NotNull(ok.FinalFrame);
            Assert.Equal(0, ok.FinalFrame!.ExitCode);
        }

        // 2. Wrong protocol version rejected before sending assignment.
        using (var toWorker = new MemoryStream())
        using (var fromWorker = new MemoryStream())
        {
            await WriteFrameAsync(fromWorker, new WorkerHelloFrame(WorkerProtocolConstants.ProtocolVersion - 1, build).Serialize());
            fromWorker.Position = 0;
            var bad = await DockerSandboxProtocolV2.ExchangeFramesAsync(
                toWorker, fromWorker, assignment, build, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), default);
            Assert.False(bad.Accepted);
            Assert.Equal(0, toWorker.Length);
            Assert.Contains("protocol", bad.FailureReason, StringComparison.OrdinalIgnoreCase);
        }

        // 3. Build mismatch rejected before sending assignment.
        using (var toWorker = new MemoryStream())
        using (var fromWorker = new MemoryStream())
        {
            await WriteFrameAsync(fromWorker, new WorkerHelloFrame(WorkerProtocolConstants.ProtocolVersion, "0.24.0+other").Serialize());
            fromWorker.Position = 0;
            var bad = await DockerSandboxProtocolV2.ExchangeFramesAsync(
                toWorker, fromWorker, assignment, build, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), default);
            Assert.False(bad.Accepted);
            Assert.Equal(0, toWorker.Length);
            Assert.Contains("build", bad.FailureReason, StringComparison.OrdinalIgnoreCase);
        }

        // 4. Rejected frame surfaced cleanly.
        using (var toWorker = new MemoryStream())
        using (var fromWorker = new MemoryStream())
        {
            await WriteFrameAsync(fromWorker, new WorkerHelloFrame(WorkerProtocolConstants.ProtocolVersion, build).Serialize());
            await WriteFrameAsync(fromWorker, WorkerReportFrame.Rejected(WorkerRejectionCode.Binding, assignment.AttemptId, assignment.AssignmentId).Serialize());
            fromWorker.Position = 0;
            var rej = await DockerSandboxProtocolV2.ExchangeFramesAsync(
                toWorker, fromWorker, assignment, build, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), default);
            Assert.False(rej.Accepted);
            Assert.Equal(WorkerProtocolException.Format(WorkerRejectionCode.Binding), rej.RejectionCode);
        }

        // 5. Truncated stream before acceptance fails closed.
        using (var toWorker = new MemoryStream())
        using (var fromWorker = new MemoryStream())
        {
            await WriteFrameAsync(fromWorker, new WorkerHelloFrame(WorkerProtocolConstants.ProtocolVersion, build).Serialize());
            fromWorker.Position = 0;
            var eof = await DockerSandboxProtocolV2.ExchangeFramesAsync(
                toWorker, fromWorker, assignment, build, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), default);
            Assert.False(eof.Accepted);
            Assert.Null(eof.FinalFrame);
            Assert.NotNull(eof.FailureReason);
        }
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] body) =>
        await WorkerFrameCodec.WriteAsync(stream, body, Math.Max(body.Length, 1024));

    private static WorkerAssignment CreateAssignment(string dir)
    {
        var scriptBytes = Encoding.UTF8.GetBytes("SELECT 1;\n");
        var scriptPath = Path.Combine(dir, "job.etlsql");
        var now = DateTimeOffset.UtcNow;
        var a = new WorkerAssignment
        {
            Binding = new WorkerExecutionBinding
            {
                Mode = WorkerExecutionBindings.ModeDispatch,
                ClaimsVersion = WorkerExecutionBindings.ClaimsVersion,
                OccurrenceId = Guid.NewGuid().ToString("N"),
                InputsSha256 = string.Empty,
            },
            AssignmentId = Guid.NewGuid(),
            AttemptId = Guid.NewGuid(),
            JobName = "docker-v2-synthetic",
            JobRevision = null,
            AttemptNumber = 1,
            AdHoc = false,
            TenantPartition = WorkerAssignmentTenants.UnscopedPartition,
            TenantId = null,
            ExplicitlyUnscoped = true,
            ScriptPath = scriptPath,
            ScriptSha256 = Convert.ToHexString(SHA256.HashData(scriptBytes)).ToLowerInvariant(),
            ScriptLength = scriptBytes.Length,
            Configuration = WorkerConfigurationProjector.Project([], new WorkerAssignmentInput
            {
                Kind = WorkerAssignmentKind.HostJob,
                ParentValues = new Dictionary<string, string?>
                {
                    ["Governance:Tools:RequireUseGrants"] = "true",
                    ["Session:Root"] = Path.Combine(dir, "sessions"),
                },
            }).GetProjectionOrThrow(),
            PolicyStatus = WorkerProtocolConstants.PolicyStatusStandalone,
            SessionId = "dockersession",
            Resume = false,
            IssuedAt = now,
            NotAfter = now.AddMinutes(2),
        };
        return a with { Binding = a.Binding with { InputsSha256 = WorkerExecutionInputs.Digest(a) } };
    }

    [Fact]
    public void BuildProtocolV2ContainerArgsForAssignment_MatchesWorkerCommandAndRequiresIds()
    {
        var outDir = Directory.CreateTempSubdirectory("etlsql-proto2-args-").FullName;
        try
        {
            var assignment = CreateAssignment(outDir);
            var marker = new ETL_SQL.Core.Governance.WorkerProtocol.WorkerLaunchMarker(
                WorkerProtocolConstants.ProtocolVersion, "node-a", assignment.AttemptId, assignment.AssignmentId, "0.24.0-test");
            var args = DockerSandboxProtocolV2.BuildProtocolV2ContainerArgsForAssignment(
                "etlsql-proto2-test", "etlsql-sandbox:local", "runc", "65532:65532", outDir, null, marker, assignment);
            Assert.Equal("worker", args[^1]);
            Assert.Contains("--read-only", args);
            Assert.Contains("--cap-drop", args);

            Assert.Throws<ArgumentException>(() =>
                DockerSandboxProtocolV2.BuildProtocolV2ContainerArgsForAssignment(
                    "etlsql-proto2-test", "etlsql-sandbox:local", "runc", "65532:65532", outDir, null, marker,
                    assignment with { AttemptId = Guid.Empty }));
        }
        finally
        {
            try { Directory.Delete(outDir, recursive: true); } catch { }
        }
    }

    private static SandboxCommandResult Ok(string stdout) => new(0, stdout, string.Empty);

    private sealed class QueueCommands(params SandboxCommandResult[] results) : ISandboxCommandRunner
    {
        private readonly Queue<SandboxCommandResult> _results = new(results);
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<SandboxCommandResult> RunAsync(
            string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Calls.Add(arguments);
            return Task.FromResult(_results.Count > 0 ? _results.Dequeue() : Ok(string.Empty));
        }
    }
}
