using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Storage;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

public sealed class DockerSandboxExecutionProviderTests : IDisposable
{
    private const string Digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    [Theory]
    [InlineData("1")]
    [InlineData("<no value>")]
    public async Task SubmitterEnvelopeIsPrivateAndUnsupportedWorkerImagesFailClosed(string protocol)
    {
        var commands = new RecordingCommands(ImageEvidence(), Ok(protocol), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'safe';");
        var workspace = await Workspace().AssignAsync(Identity());
        var request = Request(artifact) with
        {
            AdmissionId = "admission-identity",
            ExecutionIdentity = new ETL_SQL.Core.Governance.ExecutionIdentity
            { EffectiveUser = "private-learner", RealUser = "private-actor", TenantId = "tenant-a", IsAdmin = false, Roles = ["Publisher"] }
        };
        var provider = new DockerSandboxExecutionProvider(Options(), commands, artifacts);
        if (protocol != "1")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.PrepareAsync(request, workspace, default));
            Assert.DoesNotContain(commands.Calls, call => call.Arguments.FirstOrDefault() == "create");
            return;
        }
        await provider.PrepareAsync(request, workspace, default);
        var create = commands.Calls.Single(call => call.Arguments.FirstOrDefault() == "create").Arguments;
        Assert.Contains(create, arg => arg.Contains("target=/run/etl-sql/identity,readonly", StringComparison.Ordinal));
        Assert.DoesNotContain(create, arg => arg.Contains("private-learner", StringComparison.Ordinal) || arg.Contains("private-actor", StringComparison.Ordinal));
        Assert.DoesNotContain(create, arg => arg.StartsWith("Security__ApprovedSafeZones", StringComparison.Ordinal) && arg.Contains("identity", StringComparison.Ordinal));
        var envelope = System.Text.Json.JsonSerializer.Deserialize<ETL_SQL.Core.Governance.SandboxIdentityEnvelope>(
            await File.ReadAllTextAsync(Path.Combine(workspace.RootPath, "identity", "request.json")))!;
        Assert.Equal("private-learner", envelope.Validate("tenant-a", request.Assignment.RunId, request.Assignment.AttemptId, request.ArtifactHash).EffectiveUser);
    }
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"etlsql-docker-sandbox-{Guid.NewGuid():N}");

    [Fact]
    public async Task PrepareBuildsStoppedDigestPinnedHardenedContainerAndRunDestroysIt()
    {
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"),
            Ok("{\"success\":true,\"rowsProcessed\":7,\"peakMemoryBytes\":4096," +
               "\"cpuTimeSeconds\":1.25,\"sessionId\":\"session-1\"}"),
            Ok("container-id"), Fail("No such object: container"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'safe';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(Options(), commands, artifacts);

        var attempt = await provider.PrepareAsync(
            Request(artifact) with { AdmissionId = "admission-1" }, workspace, default);
        var outcome = await attempt.RunAsync(default);
        await attempt.DestroyAsync(default);

        Assert.Equal(SandboxTerminalStatus.Succeeded, outcome.Status);
        Assert.Equal(7, outcome.Result!.RowsProcessed);
        // The envelope's CPU and memory are the engine's own claim; nothing was host-sampled before
        // this instant run ended, so neither is reported (SA31).
        Assert.Equal(0, outcome.Result.PeakMemoryBytes);
        Assert.Equal(0, outcome.Result.CpuTimeSeconds);
        Assert.DoesNotContain(commands.Calls, call => call.Arguments.FirstOrDefault() == "exec");
        var create = commands.Calls.Single(call => call.Arguments.FirstOrDefault() == "create").Arguments;
        AssertContainsPair(create, "--runtime", "runsc");
        AssertContainsPair(create, "--network", "none");
        AssertContainsPair(create, "--cap-drop", "ALL");
        AssertContainsPair(create, "--security-opt", "no-new-privileges");
        AssertContainsPair(create, "--memory", "536870912");
        AssertContainsPair(create, "--memory-swap", "536870912");
        AssertContainsPair(create, "--cpus", "1.5");
        AssertContainsPair(create, "--pids-limit", "32");
        Assert.Contains("Engine__MaxConnectionsPerScript=8", create);
        Assert.Contains("--read-only", create);
        Assert.DoesNotContain("--privileged", create);
        Assert.Contains($"{DockerSandboxExecutionProvider.AdmissionLabel}=admission-1", create);
        Assert.Contains("Session__Root=/var/lib/etl-sql/sessions", create);
        // The host must be able to remove what the sandbox uid creates under the session mount.
        Assert.Contains($"ETLSQL_SANDBOX_UMASK={SandboxFilePermissions.UmaskFor(Options().SharedGroupId)}", create);
        // The container's --memory cap bounds the run; a host RAM floor larger than the cap would
        // refuse every grant inside it.
        Assert.Contains("Orchestration__ResourceManagement__SystemMemoryFloorMB=0", create);
        // #306: the job's heap ends below the container's own limit, so it fails with its own error.
        Assert.Contains("DOTNET_GCHeapHardLimit=0x18000000", create);
        Assert.Contains("Security__PathProtectionMode=Defined", create);
        Assert.Contains("Security__ApprovedSafeZones__0=/workspace", create);
        Assert.Contains("Security__ApprovedSafeZones__1=/var/lib/etl-sql/sessions", create);
        Assert.Contains("ETLSQL_MACHINE_KEY_FILE=/run/secrets/etlsql-machine-key", create);
        Assert.Contains(create, argument => argument.Contains("tenant-a.key", StringComparison.Ordinal));
        Assert.Contains("/workspace/input/job.etlsql", create);
        Assert.True(File.GetAttributes(Path.Combine(workspace.InputPath, "job.etlsql"))
            .HasFlag(FileAttributes.ReadOnly));

        File.SetAttributes(Path.Combine(workspace.InputPath, "job.etlsql"), FileAttributes.Normal);
        await workspace.DestroyAsync();
    }

    [Fact]
    public async Task RunAsync_WhenOomKilledWithoutEnvelope_MarksCountersUnavailableAndSurfacesOomDiagnostic()
    {
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"),
            new SandboxCommandResult(137, "", ""),
            Ok("true|137"),
            Ok("container-id"), Fail("No such object: container"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'heavy';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(Options(), commands, artifacts);

        var attempt = await provider.PrepareAsync(
            Request(artifact) with { AdmissionId = "admission-oom" }, workspace, default);
        var outcome = await attempt.RunAsync(default);
        await attempt.DestroyAsync(default);

        Assert.Equal(SandboxTerminalStatus.Failed, outcome.Status);
        Assert.Equal(137, outcome.ExitCode);
        Assert.NotNull(outcome.Result);
        Assert.False(outcome.Result!.CountersAvailable);
        Assert.Contains("out-of-memory", outcome.SanitizedDiagnostic, StringComparison.OrdinalIgnoreCase);

        File.SetAttributes(Path.Combine(workspace.InputPath, "job.etlsql"), FileAttributes.Normal);
        await workspace.DestroyAsync();
    }

    [Fact]
    public async Task RunAsync_WhenTheWorkerIsKilledWithoutEnvelope_ReportsAFailureWithNoCounters()
    {
        // SA03: a worker terminated from outside (SIGTERM, exit 143) before writing its completion
        // envelope. Nothing it used is known, so no counter may be reported as a measured zero.
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"),
            new SandboxCommandResult(143, "partial output\n", ""),
            Ok("false|143"),
            Ok("container-id"), Fail("No such object: container"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'long';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(Options(), commands, artifacts);

        var attempt = await provider.PrepareAsync(
            Request(artifact) with { AdmissionId = "admission-killed" }, workspace, default);
        var outcome = await attempt.RunAsync(default);
        await attempt.DestroyAsync(default);

        Assert.Equal(SandboxTerminalStatus.Failed, outcome.Status);
        Assert.Equal(143, outcome.ExitCode);
        // DD TTE-1 needs the workload's own envelope; an exit code alone is not one.
        Assert.False(outcome.EnvelopeRead);
        var result = Assert.IsType<ScriptExecutionResult>(outcome.Result);
        Assert.False(result.Success);
        Assert.False(result.CountersAvailable);
        Assert.Equal(0, result.CpuTimeSeconds);
        Assert.Equal(0, result.PeakMemoryBytes);
        Assert.DoesNotContain("out-of-memory", outcome.SanitizedDiagnostic ?? "", StringComparison.OrdinalIgnoreCase);

        File.SetAttributes(Path.Combine(workspace.InputPath, "job.etlsql"), FileAttributes.Normal);
        await workspace.DestroyAsync();
    }

    [Fact]
    public async Task RunAsync_ParsesUncappedSpillTotalsAndCancelledStatus()
    {
        var envelope = "{\"type\":\"done\",\"exitCode\":0,\"rowsProcessed\":5,\"peakMemoryBytes\":2048," +
                       "\"cpuTimeSeconds\":0.5,\"statementMetrics\":[{\"statement\":\"SELECT 1\",\"spilled_bytes\":10,\"spill_read_bytes\":5}]," +
                       "\"totalSpillReadBytes\":9000,\"totalSpilledBytes\":12000}";
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"),
            Ok(envelope),
            Ok("container-id"), Fail("No such object: container"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'spill';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(Options(), commands, artifacts);

        var attempt = await provider.PrepareAsync(
            Request(artifact) with { AdmissionId = "admission-spill" }, workspace, default);
        var outcome = await attempt.RunAsync(default);
        await attempt.DestroyAsync(default);

        Assert.Equal(SandboxTerminalStatus.Succeeded, outcome.Status);
        Assert.True(outcome.EnvelopeRead);
        Assert.True(outcome.Result!.CountersAvailable);
        Assert.Equal(9000, outcome.Result.TotalSpillReadBytes);
        Assert.Equal(12000, outcome.Result.TotalSpilledBytes);

        // Also verify ParseResult fallback sets CountersAvailable=false when host and envelope both report zero.
        var noEnvelope = ProcessJobExecutor.ParseResult(137, "", "killed", 0, 0);
        Assert.False(noEnvelope.CountersAvailable);

        File.SetAttributes(Path.Combine(workspace.InputPath, "job.etlsql"), FileAttributes.Normal);
        await workspace.DestroyAsync();
    }

    [Theory]
    // A script printed an envelope-shaped line, then the process was killed before the engine wrote its own.
    [InlineData(137, "{\"type\":\"done\",\"exitCode\":0,\"cpuTimeSeconds\":0.001,\"peakMemoryBytes\":1}")]
    [InlineData(137, "{\"success\":true,\"cpuTimeSeconds\":0.001,\"peakMemoryBytes\":1}")]
    // An envelope naming an exit code the process did not return.
    [InlineData(1, "{\"type\":\"done\",\"exitCode\":2,\"cpuTimeSeconds\":0.001,\"peakMemoryBytes\":1}")]
    public void ParseResult_IgnoresAnEnvelopeThatContradictsTheExitCode(int exitCode, string envelope)
    {
        var parsed = ProcessJobExecutor.ParseResult(exitCode, "PRINT output\n" + envelope, "killed", 0, 0);

        Assert.False(parsed.Success);
        Assert.False(parsed.CountersAvailable);
        Assert.Equal(0, parsed.CpuTimeSeconds);
        Assert.Equal(0, parsed.PeakMemoryBytes);
    }

    [Fact]
    public void ParseResult_KeepsTheCountersOfAFailedRunWhoseEnvelopeMatchesItsExitCode()
    {
        var parsed = ProcessJobExecutor.ParseResult(
            1, "{\"type\":\"done\",\"exitCode\":1,\"cpuTimeSeconds\":0.25,\"peakMemoryBytes\":4096}", "boom", 0, 0);

        Assert.False(parsed.Success);
        Assert.True(parsed.CountersAvailable);
        Assert.Equal(0.25, parsed.CpuTimeSeconds);
        Assert.Equal(4096, parsed.PeakMemoryBytes);
    }

    [Fact]
    public async Task RunAsync_DoesNotReportSuccessForANonZeroContainerExit()
    {
        var forged = "{\"type\":\"done\",\"exitCode\":0,\"rowsProcessed\":5,\"cpuTimeSeconds\":0.001}";
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"),
            new SandboxCommandResult(137, forged, ""),
            Ok("true|137"),
            Ok("container-id"), Fail("No such object: container"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'forged';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(Options(), commands, artifacts);

        var attempt = await provider.PrepareAsync(
            Request(artifact) with { AdmissionId = "admission-forged" }, workspace, default);
        var outcome = await attempt.RunAsync(default);
        await attempt.DestroyAsync(default);

        Assert.Equal(SandboxTerminalStatus.Failed, outcome.Status);
        Assert.False(outcome.Result!.Success);
        Assert.False(outcome.Result.CountersAvailable);
        Assert.Contains("out-of-memory", outcome.SanitizedDiagnostic, StringComparison.OrdinalIgnoreCase);

        File.SetAttributes(Path.Combine(workspace.InputPath, "job.etlsql"), FileAttributes.Normal);
        await workspace.DestroyAsync();
    }

    [Fact]
    public async Task RunAsync_MetersHostSampledCountersAndNeverTheEnvelopesClaim()
    {
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"),
            // The engine claims far less than the host saw.
            Ok("{\"success\":true,\"rowsProcessed\":7,\"peakMemoryBytes\":1,\"cpuTimeSeconds\":0.001}"),
            Ok("container-id"), Fail("No such object: container"))
        {
            SamplesBeforeExit = 3
        };
        commands.Samples.Enqueue(Ok("usage_usec 1500000\nuser_usec 1000000\nsystem_usec 500000\n8000000\n9000000\n"));
        // A failed read (the exec raced the container's exit) contributes nothing.
        commands.Samples.Enqueue(Fail("container is not running"));
        // Counters are cumulative and peaks only rise; a later, larger read wins.
        commands.Samples.Enqueue(Ok("usage_usec 2500000\n7000000\n12000000\n"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'sampled';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(
            Options() with { HostCounterSampleInterval = TimeSpan.FromMilliseconds(5) }, commands, artifacts);

        var attempt = await provider.PrepareAsync(
            Request(artifact) with { AdmissionId = "admission-sampled" }, workspace, default);
        var outcome = await attempt.RunAsync(default);
        await attempt.DestroyAsync(default);

        Assert.Equal(SandboxTerminalStatus.Succeeded, outcome.Status);
        Assert.Equal(7, outcome.Result!.RowsProcessed);
        Assert.Equal(2.5, outcome.Result.CpuTimeSeconds);
        Assert.Equal(12_000_000, outcome.Result.PeakMemoryBytes);
        var exec = commands.Calls.First(call => call.Arguments.FirstOrDefault() == "exec").Arguments;
        Assert.Equal(
            ["exec", "etlsql-" + workspace.AssignmentId, "cat", "/sys/fs/cgroup/cpu.stat",
             "/sys/fs/cgroup/memory.current", "/sys/fs/cgroup/memory.peak"],
            exec);

        File.SetAttributes(Path.Combine(workspace.InputPath, "job.etlsql"), FileAttributes.Normal);
        await workspace.DestroyAsync();
    }

    [Fact]
    public async Task RunAsync_AReadThatThrowsAnythingIsOnlyAMissedRead()
    {
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"),
            Ok("{\"success\":true,\"rowsProcessed\":7}"),
            Ok("container-id"), Fail("No such object: container"))
        {
            SamplesBeforeExit = 2,
            SampleFault = new ArgumentException("an exception type the sampler does not expect")
        };
        commands.Samples.Enqueue(Ok("usage_usec 300000\n4000\n"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'fault';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(
            Options() with { HostCounterSampleInterval = TimeSpan.FromMilliseconds(5) }, commands, artifacts);

        var attempt = await provider.PrepareAsync(
            Request(artifact) with { AdmissionId = "admission-fault" }, workspace, default);
        var outcome = await attempt.RunAsync(default);
        await attempt.DestroyAsync(default);

        // The job's outcome survives the sampler's failure, with what was read before it.
        Assert.Equal(SandboxTerminalStatus.Succeeded, outcome.Status);
        Assert.Equal(7, outcome.Result!.RowsProcessed);
        Assert.Equal(0.3, outcome.Result.CpuTimeSeconds);
        Assert.Equal(4000, outcome.Result.PeakMemoryBytes);

        File.SetAttributes(Path.Combine(workspace.InputPath, "job.etlsql"), FileAttributes.Normal);
        await workspace.DestroyAsync();
    }

    [Theory]
    // Nothing could be read at all (a cgroup v1 host, or the workload holds every pid slot).
    [InlineData(false)]
    // Reads worked, then stopped while the run went on.
    [InlineData(true)]
    public async Task RunAsync_ChargesTimeNoReadCoveredAtTheProfileLimits(bool firstReadSucceeds)
    {
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"),
            Ok("{\"success\":true,\"rowsProcessed\":7,\"peakMemoryBytes\":1,\"cpuTimeSeconds\":0.001}"),
            Ok("container-id"), Fail("No such object: container"))
        {
            // The run outlasts 40 reads, at least 5 ms apart, so it goes on unread for at least
            // 39 x 5 ms after the only read that could have succeeded.
            SamplesBeforeExit = 40
        };
        if (firstReadSucceeds) commands.Samples.Enqueue(Ok("usage_usec 100000\n1000\n2000\n"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'unread';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(
            Options() with
            {
                HostCounterSampleInterval = TimeSpan.FromMilliseconds(5),
                HostCounterGracePeriod = TimeSpan.FromMilliseconds(50)
            },
            commands, artifacts);

        var attempt = await provider.PrepareAsync(
            Request(artifact) with { AdmissionId = "admission-unread" }, workspace, default);
        var outcome = await attempt.RunAsync(default);
        await attempt.DestroyAsync(default);

        // The job's own outcome is untouched; only its CPU and memory are charged at the limits.
        Assert.Equal(SandboxTerminalStatus.Succeeded, outcome.Status);
        Assert.Equal(7, outcome.Result!.RowsProcessed);
        Assert.Equal(512 * 1024 * 1024, outcome.Result.PeakMemoryBytes);
        // At least 195 ms unread, less the 50 ms grace, at 1.5 cores, on top of what was read.
        var measured = firstReadSucceeds ? 0.1 : 0;
        Assert.InRange(outcome.Result.CpuTimeSeconds, measured + 0.145 * 1.5, measured + 60);

        File.SetAttributes(Path.Combine(workspace.InputPath, "job.etlsql"), FileAttributes.Normal);
        await workspace.DestroyAsync();
    }

    [Theory]
    // Last read sent at 2 s, run ended at 10 s, 5 s grace: 3 s unread.
    [InlineData(new[] { 1.0, 2.0 }, 10.0, 3.0)]
    // Read near the end: nothing unread.
    [InlineData(new[] { 1.0, 8.0 }, 10.0, 0.0)]
    // A gap mid-run loses nothing: the counters are cumulative.
    [InlineData(new[] { 1.0, 9.0 }, 10.0, 0.0)]
    // No read ever succeeded: unread from the start.
    [InlineData(new double[0], 10.0, 5.0)]
    // A run shorter than the grace period is never charged.
    [InlineData(new double[0], 4.0, 0.0)]
    public void HostCounters_UnreadTailCountsOnlyTheEndNoReadCovered(double[] readsAt, double endAt, double unread)
    {
        var counters = new HostCounters();
        foreach (var at in readsAt)
            Assert.True(counters.Observe("usage_usec 10\n4096\n", TimeSpan.FromSeconds(at)));
        Assert.False(counters.Observe("cat: /sys/fs/cgroup/cpu.stat: No such file", TimeSpan.FromSeconds(endAt)));
        // A read missing either dimension does not cover the run.
        Assert.False(counters.Observe("usage_usec 20\n", TimeSpan.FromSeconds(endAt)));
        Assert.False(counters.Observe("4096\n", TimeSpan.FromSeconds(endAt)));
        counters.End(TimeSpan.FromSeconds(endAt));

        Assert.Equal(TimeSpan.FromSeconds(unread), counters.UnreadTail(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void ValidateOptions_RejectsAGracePeriodShorterThanTheSampleInterval()
    {
        var error = Assert.Throws<ArgumentException>(() => DockerSandboxExecutionProvider.ValidateOptions(
            Options() with
            {
                HostCounterSampleInterval = TimeSpan.FromSeconds(2),
                HostCounterGracePeriod = TimeSpan.FromSeconds(1)
            }));
        Assert.Contains("grace period", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", 0, 0)]
    [InlineData("usage_usec 42\n", 42, 0)]
    [InlineData("usage_usec -5\n-7\nmax\n", 0, 0)]
    [InlineData("usage_usec 12x\n99999999999999999999\n", 0, 0)]
    [InlineData("nr_periods 9\nusage_usec 10\n  300  \n200\n", 10, 300)]
    public void HostCounters_ReadOnlyWellFormedNonNegativeValues(string output, long cpu, long peak)
    {
        var counters = new HostCounters();
        counters.Observe(output);
        Assert.Equal(cpu, counters.CpuMicroseconds);
        Assert.Equal(peak, counters.PeakMemoryBytes);
    }

    [Fact]
    public void ValidateOptions_RejectsANonPositiveCounterSampleInterval()
    {
        var error = Assert.Throws<ArgumentException>(() => DockerSandboxExecutionProvider.ValidateOptions(
            Options() with { HostCounterSampleInterval = TimeSpan.Zero }));
        Assert.Contains("sample interval", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrepareStandardModeBuildsStandardContainerWithLocalImageId()
    {
        var commands = new RecordingCommands(
            Ok(Digest), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"),
            Ok("{\"success\":true,\"rowsProcessed\":7,\"peakMemoryBytes\":4096," +
               "\"cpuTimeSeconds\":1.25,\"sessionId\":\"session-1\"}"),
            Ok("container-id"), Fail("No such object: container"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'safe';");
        var workspace = await Workspace().AssignAsync(Identity());
        var options = new DockerSandboxExecutionOptions
        {
            Mode = DockerSandboxMode.Standard,
            Image = "local-image",
            LocalImageId = Digest,
            Runtime = "runc",
            HostPolicyVersion = "host-policy-v1",
            SessionRoot = Path.Combine(_root, "sessions"),
            MachineKeyRoot = ProvisionMachineKeyRoot(),
        };
        var provider = new DockerSandboxExecutionProvider(options, commands, artifacts);

        var attempt = await provider.PrepareAsync(
            Request(artifact, requiredIsolation: SandboxIsolationTier.Standard) with { AdmissionId = "admission-1" }, workspace, default);
        var outcome = await attempt.RunAsync(default);
        await attempt.DestroyAsync(default);

        Assert.Equal(SandboxTerminalStatus.Succeeded, outcome.Status);
        var create = commands.Calls.Single(call => call.Arguments.FirstOrDefault() == "create").Arguments;
        AssertContainsPair(create, "--runtime", "runc");
        Assert.Contains("local-image", create);
    }

    [Fact]
    public async Task DedicatedWorkerRefusesForeignTenantBeforeRuntimeInvocation()
    {
        var commands = new RecordingCommands();
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'safe';");
        var workspace = await Workspace().AssignAsync(new SandboxAssignmentIdentity(
            TenantContext.FromVerifiedCredential("tenant-b"), "run-1", "attempt-1"));
        var provider = new DockerSandboxExecutionProvider(Options(), commands, artifacts);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provider.PrepareAsync(
            Request(artifact, "tenant-b") with { AdmissionId = "admission-2" }, workspace, default));

        Assert.Empty(commands.Calls);
        await workspace.DestroyAsync();
    }

    [Fact]
    public async Task ProviderRefusesValuesThatWouldBecomeProcessArguments()
    {
        var commands = new RecordingCommands();
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'safe';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(Options(), commands, artifacts);
        var request = Request(artifact) with
        {
            AdmissionId = "admission-values",
            VariableOverrides = new Dictionary<string, string> { ["password"] = "secret" }
        };

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            provider.PrepareAsync(request, workspace, default));

        Assert.Empty(commands.Calls);
        await workspace.DestroyAsync();
    }

    [Fact]
    public async Task PrepareFailureAttemptsContainerRemovalAndNeverRunsTenantCode()
    {
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Fail("runtime rejected create"),
            Ok("removed"), Fail("No such object: container"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'safe';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(Options(), commands, artifacts);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.PrepareAsync(
            Request(artifact) with { AdmissionId = "admission-3" }, workspace, default));

        Assert.Contains(commands.Calls, call => call.Arguments.SequenceEqual(
            ["rm", "--force", "--volumes", $"etlsql-{workspace.AssignmentId}"]));
        Assert.DoesNotContain(commands.Calls, call => call.Arguments.Contains("start"));
        File.SetAttributes(Path.Combine(workspace.InputPath, "job.etlsql"), FileAttributes.Normal);
        await workspace.DestroyAsync();
    }

    [Fact]
    public async Task ImmutableArtifactTamperIsDetectedBeforeStaging()
    {
        var store = ArtifactStore();
        var artifact = await store.PutScriptAsync("PRINT 'original';");
        File.SetAttributes(artifact.Path, FileAttributes.Normal);
        await File.WriteAllTextAsync(artifact.Path, "PRINT 'tampered';");
        var destination = Path.Combine(_root, "stage", "job.etlsql");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.StageAsync(artifact.ArtifactId, artifact.Hash, destination));
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public async Task ReconcilerReleasesOnlyAbsentOrProvenRemovedRuntime()
    {
        var admission = Admission("admission-4");
        var absent = new DockerSandboxRuntimeReconciler(Options(), new RecordingCommands(Ok("")));
        Assert.Equal(SandboxRuntimeReconciliationState.Detached,
            await absent.ProbeAsync(admission, default));

        var running = new DockerSandboxRuntimeReconciler(
            Options(), new RecordingCommands(Ok("abc|running")));
        Assert.Equal(SandboxRuntimeReconciliationState.Running,
            await running.ProbeAsync(admission, default));

        var stoppedCommands = new RecordingCommands(
            Ok("abc|exited"), Ok("abc"), Fail("No such object: abc"));
        var stopped = new DockerSandboxRuntimeReconciler(Options(), stoppedCommands);
        Assert.Equal(SandboxRuntimeReconciliationState.Detached,
            await stopped.ProbeAsync(admission, default));
    }

    [Theory]
    [InlineData("runsc")]
    [InlineData("kata")]
    public void StandardContainerRuntimeCannotClaimHardenedEvidence(string runtime)
    {
        Assert.Throws<ArgumentException>(() => new DockerSandboxExecutionProvider(
            Options().WithMode(DockerSandboxMode.Standard).WithImageDigest(Digest).WithRuntime(runtime), new RecordingCommands(), ArtifactStore()));
    }

    [Theory]
    [InlineData("runc")]
    [InlineData("crun")]
    [InlineData("windows")]
    [InlineData("runsc-malicious")]
    public void OrdinaryContainerRuntimeCannotClaimHardenedEvidence(string runtime)
    {
        Assert.Throws<ArgumentException>(() => new DockerSandboxExecutionProvider(
            Options().WithRuntime(runtime), new RecordingCommands(), ArtifactStore()));
    }

    [Fact]
    public async Task GrantedCapabilitiesAreMountedReadOnlyAndNeverAppearInArgumentsOrEnvironment()
    {
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'safe';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(
            Options(), commands, artifacts, new StubCapabilities("s3cret-material"));
        var request = Request(artifact) with { AdmissionId = "admission-caps" };

        await provider.PrepareAsync(
            request with { CapabilityHandles = ["warehouse-reader"] }, workspace, default);

        var create = commands.Calls.Single(call => call.Arguments.FirstOrDefault() == "create").Arguments;
        Assert.Contains(create, argument =>
            argument.Contains("/var/lib/etl-sql/capabilities", StringComparison.Ordinal)
            && argument.Contains("readonly", StringComparison.Ordinal));
        Assert.Contains("Security__ApprovedSafeZones__2=/var/lib/etl-sql/capabilities", create);
        Assert.Contains("ETLSQL_CAPABILITY_ROOT=/var/lib/etl-sql/capabilities", create);
        // argv and the environment are readable by anything that can see the process, so only the
        // location may travel there — never the material.
        Assert.DoesNotContain(create, argument => argument.Contains("s3cret-material", StringComparison.Ordinal));

        var staged = Path.Combine(workspace.RootPath, "capabilities", "warehouse-reader");
        Assert.Equal("s3cret-material", await File.ReadAllTextAsync(staged));
        File.SetAttributes(Path.Combine(workspace.InputPath, "job.etlsql"), FileAttributes.Normal);
        await workspace.DestroyAsync();
        // Capability material dies with the assignment that was granted it.
        Assert.False(File.Exists(staged));
    }

    [Fact]
    public async Task AHostThatCannotResolveCapabilitiesRefusesWorkThatWasGrantedThem()
    {
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'safe';");
        var workspace = await Workspace().AssignAsync(Identity());
        // No resolver configured, and separately: a resolver that cannot produce the material.
        var unconfigured = new DockerSandboxExecutionProvider(Options(), commands, artifacts);
        var request = Request(artifact) with
        {
            AdmissionId = "admission-caps",
            CapabilityHandles = ["warehouse-reader"]
        };

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            unconfigured.PrepareAsync(request, workspace, default));

        var unprovisioned = new DockerSandboxExecutionProvider(
            Options(), commands, artifacts, new StubCapabilities(material: null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            unprovisioned.PrepareAsync(request, workspace, default));

        // Running without a capability the workload was told it had is worse than not running.
        Assert.DoesNotContain(commands.Calls, call => call.Arguments.FirstOrDefault() == "create");
        await workspace.DestroyAsync();
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("nested/handle")]
    [InlineData("..")]
    public async Task CapabilityHandlesCannotShapeAPath(string handle)
    {
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'safe';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(
            Options(), new RecordingCommands(
                ImageEvidence(), Ok("29.6.2"), RuntimeEvidence()), artifacts,
            new StubCapabilities("material"));
        var request = Request(artifact) with { AdmissionId = "admission-caps" };

        await Assert.ThrowsAsync<ArgumentException>(() => provider.PrepareAsync(
            request with { CapabilityHandles = [handle] }, workspace, default));
        await workspace.DestroyAsync();
    }

    [Fact]
    public async Task DeclaredRowCeilingIsCarriedIntoTheAttemptForTheEngineToEnforce()
    {
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'safe';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(Options(), commands, artifacts);
        var request = Request(artifact) with { AdmissionId = "admission-rows" };

        await provider.PrepareAsync(
            request with { Limits = request.Limits with { MaxRows = 25_000 } }, workspace, default);

        // Rows are a unit only the engine can count, so the ceiling travels as engine configuration
        // rather than as a runtime flag.
        var create = commands.Calls.Single(call => call.Arguments.FirstOrDefault() == "create").Arguments;
        Assert.Contains("Engine__MaxRowsProcessed=25000", create);
        File.SetAttributes(Path.Combine(workspace.InputPath, "job.etlsql"), FileAttributes.Normal);
        await workspace.DestroyAsync();
    }

    [Fact]
    public async Task DeclaredIopsLimitIsThrottledPerDeviceOnAHostThatCanEnforceIt()
    {
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'safe';");
        var workspace = await Workspace().AssignAsync(Identity());
        var options = Options() with { IopsThrottleDevice = "/dev/sda" };
        var provider = new DockerSandboxExecutionProvider(options, commands, artifacts);
        var request = Request(artifact) with { AdmissionId = "admission-iops" };

        await provider.PrepareAsync(
            request with { Limits = request.Limits with { MaxIops = 500 } }, workspace, default);

        var create = commands.Calls.Single(call => call.Arguments.FirstOrDefault() == "create").Arguments;
        AssertContainsPair(create, "--device-read-iops", "/dev/sda:500");
        AssertContainsPair(create, "--device-write-iops", "/dev/sda:500");
        File.SetAttributes(Path.Combine(workspace.InputPath, "job.etlsql"), FileAttributes.Normal);
        await workspace.DestroyAsync();
    }

    [Fact]
    public async Task HostThatCannotThrottleIoRefusesWorkPromisingAnIopsCeiling()
    {
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'safe';");
        var workspace = await Workspace().AssignAsync(Identity());
        // No IopsThrottleDevice: the ceiling cannot be applied, so the run must not start at all
        // rather than proceed with unthrottled I/O against every co-tenant on the host.
        var provider = new DockerSandboxExecutionProvider(Options(), commands, artifacts);
        var request = Request(artifact) with { AdmissionId = "admission-iops" };

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await provider.PrepareAsync(
                request with { Limits = request.Limits with { MaxIops = 500 } }, workspace, default));

        Assert.Contains("IOPS", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(commands.Calls, call => call.Arguments.FirstOrDefault() == "create");
        await workspace.DestroyAsync();
    }

    [Theory]
    [InlineData("relative/device")]
    [InlineData("/dev/sda:99")]
    public void ThrottleDeviceCannotRewriteTheRateArgument(string device)
    {
        Assert.Throws<ArgumentException>(() => new DockerSandboxExecutionProvider(
            Options() with { IopsThrottleDevice = device }, new RecordingCommands(), ArtifactStore()));
    }

    private FileSystemImmutableSandboxArtifactStore ArtifactStore() => new(
        new ImmutableSandboxArtifactStoreOptions { RootPath = Path.Combine(_root, "artifacts") });

    private FileSystemSandboxWorkspaceProvider Workspace() => new(
        new FileSystemSandboxWorkspaceOptions { RootPath = Path.Combine(_root, "workspaces") });

    private static SandboxAssignmentIdentity Identity() => new(
        TenantContext.FromVerifiedCredential("tenant-a"), "run-1", "attempt-1");

    /// <summary>
    /// With a shared host group, the sandbox joins it and writes for owner and group only. Without
    /// one (a Windows host, or an orchestrator running as root) it keeps the world-writable fallback.
    /// </summary>
    [Theory]
    [InlineData(4242u, "0007")]
    [InlineData(null, "0000")]
    public async Task CreateJoinsTheSharedHostGroupWhenThereIsOne(uint? group, string umask)
    {
        var commands = new RecordingCommands(
            ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("PRINT 'safe';");
        var workspace = await Workspace().AssignAsync(Identity());
        var provider = new DockerSandboxExecutionProvider(
            Options() with { SharedGroupId = group }, commands, artifacts);

        await provider.PrepareAsync(Request(artifact) with { AdmissionId = "admission-group" }, workspace, default);

        var create = commands.Calls.Single(call => call.Arguments.FirstOrDefault() == "create").Arguments;
        Assert.Contains($"ETLSQL_SANDBOX_UMASK={umask}", create);
        if (group is { } gid)
            AssertContainsPair(create, "--group-add", gid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        else
            Assert.DoesNotContain("--group-add", create);
    }

    [Fact]
    public async Task AHardenedSandboxTooSmallForItsRuntimeIsRefusedBeforeCreate()
    {
        var commands = new RecordingCommands(ImageEvidence(), Ok("29.6.2"), RuntimeEvidence(), Ok("container-id"), Ok("created"));
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync("SELECT 1;");
        var request = Request(artifact);
        var workspace = await Workspace().AssignAsync(Identity());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DockerSandboxExecutionProvider(Options(), commands, artifacts).PrepareAsync(
                request with { AdmissionId = "small", Limits = request.Limits with { MaxMemoryBytes = 256L * 1024 * 1024 - 1 } },
                workspace, default));

        Assert.Contains("MaxMemoryBytes", error.Message, StringComparison.Ordinal);
        Assert.Contains("268435456", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(commands.Calls, call => call.Arguments.FirstOrDefault() == "create");
    }

    [Theory]
    [InlineData(128, 64)]     // a Standard sandbox may be this small
    [InlineData(256, 128)]
    [InlineData(384, 256)]
    [InlineData(512, 384)]    // from here on, .NET's own default for a container
    [InlineData(2048, 1536)]
    public void TheHeapLimitLeavesRoomForTheRuntime(long containerMegabytes, long heapMegabytes) =>
        Assert.Equal(heapMegabytes << 20, SandboxMemoryBudget.HeapLimitBytes(containerMegabytes << 20));

    private DockerSandboxExecutionOptions Options() => new()
    {
        Image = "registry.example/etl-sql@" + Digest,
        ImageDigest = Digest,
        Runtime = "runsc",
        HostPolicyVersion = "host-policy-v1",
        SessionRoot = Path.Combine(_root, "sessions"),
        MachineKeyRoot = ProvisionMachineKeyRoot(),
        DedicatedTenantId = "tenant-a",
        DedicatedPoolId = "dedicated-tenant-a"
    };

    private string ProvisionMachineKeyRoot()
    {
        var root = Path.Combine(_root, "keys");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "tenant-a.key");
        if (!File.Exists(path)) File.WriteAllText(path, new string('k', 64));
        return root;
    }

    private static SandboxWorkloadRequest Request(
        ImmutableSandboxArtifact artifact,
        string tenant = "tenant-a",
        SandboxIsolationTier requiredIsolation = SandboxIsolationTier.Dedicated) => new()
        {
            Assignment = new SandboxAssignmentIdentity(
            TenantContext.FromVerifiedCredential(tenant), "run-1", "attempt-1"),
            ArtifactId = artifact.ArtifactId,
            ArtifactHash = artifact.Hash,
            PolicyVersion = "policy-v1",
            BindingVersion = "binding-v1",
            RequiredIsolationTier = requiredIsolation,
            Limits = new SandboxResourceLimits
            {
                MaxDuration = TimeSpan.FromMinutes(5),
                MaxMemoryBytes = 512 * 1024 * 1024,
                MaxScratchBytes = 1024 * 1024,
                MaxProcesses = 32,
                MaxCpuCores = 1.5,
                MaxConnectorConcurrency = 8
            },
            AdmissionPolicy = new ResolvedSandboxAdmissionPolicy
            {
                PoolId = tenant == "tenant-a" ? "dedicated-tenant-a" : "dedicated-tenant-b",
                TenantWeight = 1,
                MaxConcurrentAttempts = 1,
                MaxQueuedAttempts = 2
            },
            SessionId = "session-1"
        };

    private static SandboxAdmissionLedgerEntry Admission(string id) => new(
        1, id, "tenant-a", "dedicated-tenant-a", 1, 1, 2,
        SandboxAdmissionState.Retained, "node", DateTimeOffset.UtcNow, 2,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "retained");

    private sealed class StubCapabilities(string? material) : ISandboxCapabilityResolver
    {
        public Task<string> ResolveAsync(
            SandboxAssignmentIdentity assignment,
            string capabilityHandle,
            CancellationToken cancellationToken) =>
            material is null
                ? throw new UnauthorizedAccessException(
                    $"Capability '{capabilityHandle}' is not provisioned for this tenant.")
                : Task.FromResult(material);
    }

    private static SandboxCommandResult Ok(string output) => new(0, output, "");
    private static SandboxCommandResult Fail(string error) => new(1, "", error);
    private static SandboxCommandResult ImageEvidence() =>
        Ok("[\"registry.example/etl-sql@" + Digest + "\"]");
    private static SandboxCommandResult RuntimeEvidence() =>
        Ok("{\"runsc\":{\"path\":\"runsc\"},\"runc\":{\"path\":\"runc\"}}");

    private static void AssertContainsPair(IReadOnlyList<string> values, string first, string second)
    {
        var index = Array.IndexOf(values.ToArray(), first);
        Assert.True(index >= 0 && index + 1 < values.Count);
        Assert.Equal(second, values[index + 1]);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort cleanup for volume-mounted paths on Linux CI
        }
    }

    private sealed class RecordingCommands(params SandboxCommandResult[] results) : ISandboxCommandRunner
    {
        private readonly Queue<SandboxCommandResult> _results = new(results);
        private readonly List<(string Executable, IReadOnlyList<string> Arguments)> _calls = [];
        private readonly TaskCompletionSource _sampled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _samplesTaken;

        public List<(string Executable, IReadOnlyList<string> Arguments)> Calls
        {
            get { lock (_calls) return [.. _calls]; }
        }

        /// <summary>Host counter reads (<c>docker exec</c>), answered apart from the ordered commands.</summary>
        public Queue<SandboxCommandResult> Samples { get; } = new();

        /// <summary>When set, <c>start</c> does not return until this many counter reads were answered.</summary>
        public int SamplesBeforeExit { get; init; }

        /// <summary>When set, every counter read after the queued ones throws this.</summary>
        public Exception? SampleFault { get; init; }


        public async Task<SandboxCommandResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            lock (_calls) _calls.Add((executable, arguments.ToArray()));
            if (arguments.FirstOrDefault() == "exec")
            {
                SandboxCommandResult sample;
                lock (_calls)
                {
                    var queued = Samples.Count > 0;
                    sample = queued ? Samples.Dequeue() : Fail("No such container");
                    if (++_samplesTaken >= SamplesBeforeExit) _sampled.TrySetResult();
                    if (!queued && SampleFault is not null) throw SampleFault;
                }
                return sample;
            }

            SandboxCommandResult next;
            lock (_calls)
            {
                if (_results.Count == 0) throw new InvalidOperationException("Unexpected command.");
                next = _results.Dequeue();
            }

            if (SamplesBeforeExit > 0 && arguments.FirstOrDefault() == "start")
            {
                await _sampled.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return next;
        }
    }
}

internal static class DockerSandboxOptionsTestExtensions
{
    public static DockerSandboxExecutionOptions WithRuntime(
        this DockerSandboxExecutionOptions source,
        string runtime) => new()
        {
            Mode = source.Mode,
            DockerExecutable = source.DockerExecutable,
            Image = source.Image,
            ImageDigest = source.ImageDigest,
            LocalImageId = source.LocalImageId,
            Runtime = runtime,
            HostPolicyVersion = source.HostPolicyVersion,
            SessionRoot = source.SessionRoot,
            MachineKeyRoot = source.MachineKeyRoot,
            Entrypoint = source.Entrypoint,
            User = source.User,
            DedicatedTenantId = source.DedicatedTenantId,
            DedicatedPoolId = source.DedicatedPoolId
        };

    public static DockerSandboxExecutionOptions WithMode(
        this DockerSandboxExecutionOptions source,
        DockerSandboxMode mode) => new()
        {
            Mode = mode,
            DockerExecutable = source.DockerExecutable,
            Image = source.Image,
            ImageDigest = source.ImageDigest,
            LocalImageId = source.LocalImageId,
            Runtime = source.Runtime,
            HostPolicyVersion = source.HostPolicyVersion,
            SessionRoot = source.SessionRoot,
            MachineKeyRoot = source.MachineKeyRoot,
            Entrypoint = source.Entrypoint,
            User = source.User,
            DedicatedTenantId = source.DedicatedTenantId,
            DedicatedPoolId = source.DedicatedPoolId
        };

    public static DockerSandboxExecutionOptions WithImageDigest(
        this DockerSandboxExecutionOptions source,
        string? digest) => new()
        {
            Mode = source.Mode,
            DockerExecutable = source.DockerExecutable,
            Image = source.Image,
            ImageDigest = digest,
            LocalImageId = source.LocalImageId,
            Runtime = source.Runtime,
            HostPolicyVersion = source.HostPolicyVersion,
            SessionRoot = source.SessionRoot,
            MachineKeyRoot = source.MachineKeyRoot,
            Entrypoint = source.Entrypoint,
            User = source.User,
            DedicatedTenantId = source.DedicatedTenantId,
            DedicatedPoolId = source.DedicatedPoolId
        };
}
