using System.Text.Json;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Execution;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>
/// The real-provider sandbox lifecycle contract, run against a live OCI runtime and a real ETL-SQL
/// workload. Subclasses bind it to one isolation tier so the tier that produced a given result is
/// unmistakable from the test name; the assertions themselves are identical, because the contract is.
/// </summary>
public abstract class DockerSandboxLifecycleTestsBase : IAsyncLifetime
{
    protected const string HarmlessScript = """
        CREATE CONNECTION SandboxOut AS FLATFILE(PATH = '/workspace/output/result.csv', DELIMITER = ',', HEADER = ON);
        CREATE TABLE #Probe (Id INT, Note VARCHAR(50));
        INSERT INTO #Probe VALUES (1, 'sandbox-ok');
        INSERT INTO SandboxOut SELECT * FROM #Probe;
        PRINT 'safe';
        """;

    // An idle wait, not a busy loop: the workload must still be running when the test cancels or
    // kills it, without the outcome depending on how fast this host happens to be.
    protected const string LongRunningScript = """
        WAITFOR DELAY '00:05:00';
        PRINT 'this script is not expected to finish';
        """;

    // Single immutable script for checkpoint/resume across sandboxes: resume requires the exact
    // same script identity. The attempt-1 input file pauses after Checkpoint1 so the first
    // sandbox can be killed; attempt 2 supplies Pause=0 and resumes straight from Checkpoint1
    // without re-running the pre-checkpoint assignment or output write.
    protected const string CheckpointAndResumeScript = """
        DECLARE @Stage VARCHAR(50);
        SET @Stage = 'checkpointed-by-the-first-sandbox';
        CREATE CONNECTION BeforeCheckpoint AS FLATFILE(PATH = '/workspace/output/before-checkpoint.csv', DELIMITER = ',', HEADER = ON);
        CREATE TABLE #BeforeCheckpoint (Marker VARCHAR(50));
        INSERT INTO #BeforeCheckpoint VALUES ('ran-before-checkpoint');
        INSERT INTO BeforeCheckpoint SELECT * FROM #BeforeCheckpoint;
        Checkpoint1:
        CREATE CONNECTION CheckpointSignal AS FLATFILE(PATH = '/workspace/output/checkpoint-ready.csv', DELIMITER = ',', HEADER = ON);
        CREATE TABLE #CheckpointSignal (Signal VARCHAR(50));
        INSERT INTO #CheckpointSignal VALUES ('sandbox-checkpoint-ready');
        INSERT INTO CheckpointSignal SELECT * FROM #CheckpointSignal;
        CREATE CONNECTION CheckpointMode AS FLATFILE(PATH = '/workspace/input/mode.csv', DELIMITER = ',', HEADER = ON);
        SELECT * INTO #Mode FROM CheckpointMode;
        IF EXISTS (SELECT 1 FROM #Mode WHERE Pause = '1')
        BEGIN
            CREATE CONNECTION PauseEntered AS FLATFILE(PATH = '/workspace/output/pause-entered.csv', DELIMITER = ',', HEADER = ON);
            CREATE TABLE #PauseEntered (Marker VARCHAR(50));
            INSERT INTO #PauseEntered VALUES ('pause-branch-entered');
            INSERT INTO PauseEntered SELECT * FROM #PauseEntered;
            WAITFOR DELAY '00:05:00';
        END;
        CREATE CONNECTION SandboxOut AS FLATFILE(PATH = '/workspace/output/resumed.csv', DELIMITER = ',', HEADER = ON);
        CREATE TABLE #Resumed (Stage VARCHAR(50));
        INSERT INTO #Resumed VALUES (@Stage);
        INSERT INTO SandboxOut SELECT * FROM #Resumed;
        PRINT 'safe';
        """;

    // Distinct script used as a negative control: resuming a session with a different script
    // must be refused with PREFLIGHT_PIN_MISMATCH.
    protected const string DifferentScriptAfterCheckpoint = """
        DECLARE @Stage VARCHAR(50);
        Checkpoint1:
        PRINT 'must-be-refused';
        """;

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"etlsql-sandbox-live-{Guid.NewGuid():N}");
    private readonly ProcessSandboxCommandRunner _docker = new();
    private readonly List<string> _containers = [];

    /// <summary>The tier the request demands and the provider evidence must satisfy.</summary>
    protected abstract SandboxIsolationTier Tier { get; }

    /// <summary>The runtime this lane asserts the workload actually ran on.</summary>
    protected abstract string ExpectedRuntime { get; }

    /// <summary>The image identity the provider is pinned to: a local ID or a registry digest.</summary>
    protected abstract string ExpectedImageIdentity { get; }

    protected abstract DockerSandboxExecutionOptions Options();

    protected async Task VerifyRuntimeRunsTenantCodeUnderItsOwnAssignmentMountsOnly()
    {
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync(HarmlessScript);
        var workspace = await Workspaces().AssignAsync(Identity("tenant-a"));
        var provider = new DockerSandboxExecutionProvider(Options(), _docker, artifacts);

        var attempt = await provider.PrepareAsync(
            Request(artifact, "tenant-a") with { AdmissionId = "live-lifecycle-1" }, workspace, default);
        var container = TrackContainer(workspace.AssignmentId);

        // Evidence is what the environment can prove, not what the request asked for.
        Assert.Equal("docker-oci", attempt.Evidence.Provider);
        Assert.Equal(Tier, attempt.Evidence.IsolationTier);
        Assert.Equal(ExpectedRuntime, attempt.Evidence.Runtime);
        Assert.Equal(ExpectedImageIdentity, attempt.Evidence.ImageDigest);

        var inspected = await InspectAsync(container);
        var host = inspected.GetProperty("HostConfig");
        Assert.Equal(ExpectedRuntime, host.GetProperty("Runtime").GetString());
        Assert.True(host.GetProperty("ReadonlyRootfs").GetBoolean());
        Assert.False(host.GetProperty("Privileged").GetBoolean());
        Assert.Equal("none", host.GetProperty("NetworkMode").GetString());
        Assert.Contains("ALL", host.GetProperty("CapDrop").EnumerateArray().Select(value => value.GetString()));
        Assert.Contains("no-new-privileges", string.Join(
            ',', host.GetProperty("SecurityOpt").EnumerateArray().Select(value => value.GetString())));
        Assert.Equal("65532:65532", inspected.GetProperty("Config").GetProperty("User").GetString());

        // Containment ceilings are only real if the runtime actually received them. NanoCpus is
        // Docker's own encoding of --cpus, so this is the host's view rather than the request's.
        Assert.Equal(512L * 1024 * 1024, host.GetProperty("Memory").GetInt64());
        Assert.Equal(512L * 1024 * 1024, host.GetProperty("MemorySwap").GetInt64());
        Assert.Equal(2_000_000_000L, host.GetProperty("NanoCpus").GetInt64());
        Assert.Equal(64L, host.GetProperty("PidsLimit").GetInt64());

        // Nothing reusable is mounted: no named or anonymous volume, and every bind source belongs to
        // this assignment or to this tenant's server-owned session and key roots.
        var mounts = inspected.GetProperty("Mounts").EnumerateArray().ToArray();
        Assert.All(mounts, mount => Assert.Equal("bind", mount.GetProperty("Type").GetString()));
        Assert.All(mounts, mount => Assert.True(
            string.IsNullOrEmpty(mount.TryGetProperty("Name", out var name) ? name.GetString() : null),
            "A sandbox assignment must not receive a reusable named volume."));
        Assert.Contains(workspace.AssignmentId, MountSource(mounts, "/workspace/input"));
        Assert.Contains(workspace.AssignmentId, MountSource(mounts, "/workspace/output"));
        Assert.False(MountRw(mounts, "/workspace/input"), "Staged tenant input must be mounted read-only.");
        Assert.Contains("tenant-a", MountSource(mounts, "/var/lib/etl-sql/sessions"));
        Assert.Contains("tenant-a", MountSource(mounts, "/run/secrets/etlsql-machine-key"));
        // Scratch is a fresh tmpfs, so it cannot carry state out of the attempt at all.
        Assert.Contains("/workspace/scratch", host.GetProperty("Tmpfs").EnumerateObject().Select(entry => entry.Name));

        var outcome = await attempt.RunAsync(default);

        AssertSucceeded(outcome);
        Assert.Equal(0, outcome.ExitCode);
        Assert.True(
            File.Exists(Path.Combine(workspace.OutputPath, "result.csv")),
            "Tenant code must be able to write through its own output mount.");

        await attempt.DestroyAsync(default);
        Assert.False(await ContainerExistsAsync(container));

        await workspace.DestroyAsync();
        Assert.False(Directory.Exists(workspace.RootPath));
    }

    protected async Task VerifySuccessiveAssignmentsNeverReuseAStorageIdentifierOrSeePriorResidue()
    {
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync(HarmlessScript);
        var workspaces = new CapturingWorkspaceProvider(Workspaces());
        var provider = new DockerSandboxExecutionProvider(Options(), _docker, artifacts);
        var coordinator = new SandboxExecutionCoordinator(workspaces, Admissions());

        // The same logical tenant, run, and attempt identifiers twice: only the server-derived
        // assignment identity may distinguish the two roots.
        var first = await coordinator.ExecuteAsync(provider, Request(artifact, "tenant-a"));
        var firstAssignment = workspaces.Assignments[0];
        AssertSucceeded(first);
        Assert.False(Directory.Exists(firstAssignment.RootPath));

        var second = await coordinator.ExecuteAsync(provider, Request(artifact, "tenant-a"));
        var secondAssignment = workspaces.Assignments[1];

        AssertSucceeded(second);
        Assert.NotEqual(firstAssignment.AssignmentId, secondAssignment.AssignmentId);
        Assert.NotEqual(firstAssignment.RootPath, secondAssignment.RootPath);
        Assert.False(Directory.Exists(secondAssignment.RootPath));
        Assert.Empty(await ListContainersAsync(
            $"label={DockerSandboxExecutionProvider.AssignmentLabel}={firstAssignment.AssignmentId}"));
        Assert.Empty(await ListContainersAsync(
            $"label={DockerSandboxExecutionProvider.AssignmentLabel}={secondAssignment.AssignmentId}"));
    }

    protected async Task VerifyDifferentTenantsNeverShareAWorkspaceSessionOrKeyPath()
    {
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync(HarmlessScript);
        var provider = new DockerSandboxExecutionProvider(Options(), _docker, artifacts);
        var workspaces = Workspaces();

        var tenantA = await workspaces.AssignAsync(Identity("tenant-a"));
        var attemptA = await provider.PrepareAsync(
            Request(artifact, "tenant-a") with { AdmissionId = "live-tenant-a" }, tenantA, default);
        var containerA = TrackContainer(tenantA.AssignmentId);
        var tenantB = await workspaces.AssignAsync(Identity("tenant-b"));
        var attemptB = await provider.PrepareAsync(
            Request(artifact, "tenant-b") with { AdmissionId = "live-tenant-b" }, tenantB, default);
        var containerB = TrackContainer(tenantB.AssignmentId);

        var mountsA = (await InspectAsync(containerA)).GetProperty("Mounts").EnumerateArray().ToArray();
        var mountsB = (await InspectAsync(containerB)).GetProperty("Mounts").EnumerateArray().ToArray();

        foreach (var destination in new[]
                 {
                     "/workspace/input", "/workspace/output",
                     "/var/lib/etl-sql/sessions", "/run/secrets/etlsql-machine-key"
                 })
        {
            Assert.NotEqual(MountSource(mountsA, destination), MountSource(mountsB, destination));
        }

        // The per-tenant encryption data key is distinct material, not merely a distinct path.
        Assert.NotEqual(
            await File.ReadAllBytesAsync(Path.Combine(_root, "keys", "tenant-a.key")),
            await File.ReadAllBytesAsync(Path.Combine(_root, "keys", "tenant-b.key")));

        await attemptA.DestroyAsync(default);
        await attemptB.DestroyAsync(default);
        await tenantA.DestroyAsync();
        await tenantB.DestroyAsync();
    }

    protected async Task VerifyCancellingTenantCodeRemovesTheRuntimeAndItsWritableState()
    {
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync(LongRunningScript);
        var workspaces = new CapturingWorkspaceProvider(Workspaces());
        var provider = new DockerSandboxExecutionProvider(Options(), _docker, artifacts);
        var coordinator = new SandboxExecutionCoordinator(workspaces, Admissions());
        using var cancellation = new CancellationTokenSource();

        var execution = coordinator.ExecuteAsync(provider, Request(artifact, "tenant-a"), cancellation.Token);
        var assignment = await WaitForAssignmentAsync(workspaces);
        var container = TrackContainer(assignment.AssignmentId);
        await WaitForRunningAsync(container);
        await cancellation.CancelAsync();
        var outcome = await execution;

        Assert.Equal(SandboxTerminalStatus.Cancelled, outcome.Status);
        // Cleanup is authority revocation: caller cancellation must not leave the runtime or its
        // writable state behind, even though the workload was killed rather than allowed to exit.
        Assert.False(await ContainerExistsAsync(container));
        Assert.False(Directory.Exists(assignment.RootPath));
    }

    protected async Task VerifyForciblyTerminatedRuntimeIsCleanedUpAndReconciledAsDetached()
    {
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync(LongRunningScript);
        var workspace = await Workspaces().AssignAsync(Identity("tenant-a"));
        var provider = new DockerSandboxExecutionProvider(Options(), _docker, artifacts);
        var attempt = await provider.PrepareAsync(
            Request(artifact, "tenant-a") with { AdmissionId = "live-killed" }, workspace, default);
        var container = TrackContainer(workspace.AssignmentId);

        var execution = attempt.RunAsync(default);
        await WaitForRunningAsync(container);
        var kill = await _docker.RunAsync("docker", ["kill", container]);
        Assert.Equal(0, kill.ExitCode);
        var outcome = await execution;

        Assert.Equal(SandboxTerminalStatus.Failed, outcome.Status);
        // 137 is SIGKILL: the workload was terminated mid-run rather than reaching its own exit.
        Assert.Equal(137, outcome.ExitCode);
        await attempt.DestroyAsync(default);
        Assert.False(await ContainerExistsAsync(container));

        var reconciler = new DockerSandboxRuntimeReconciler(Options(), _docker);
        Assert.Equal(
            SandboxRuntimeReconciliationState.Detached,
            await reconciler.ProbeAsync(Admission("live-killed"), default));

        await workspace.DestroyAsync();
        Assert.False(Directory.Exists(workspace.RootPath));
    }

    protected async Task VerifyCheckpointedStateResumesInADifferentSandbox()
    {
        var artifacts = ArtifactStore();
        var provider = new DockerSandboxExecutionProvider(Options(), _docker, artifacts);
        var sessionId = $"resume-{Guid.NewGuid():N}";

        // The first sandbox reaches its checkpoint and is then killed outright. Its workspace is
        // destroyed with it, so only the tenant's server-owned session root survives the attempt.
        var scriptArtifact = await artifacts.PutScriptAsync(CheckpointAndResumeScript);
        var firstWorkspace = await Workspaces().AssignAsync(Identity("tenant-a"));
        await File.WriteAllTextAsync(Path.Combine(firstWorkspace.InputPath, "mode.csv"), "Pause\n1\n");
        var firstAttempt = await provider.PrepareAsync(
            Request(scriptArtifact, "tenant-a") with
            {
                AdmissionId = "live-checkpoint-1",
                SessionId = sessionId
            },
            firstWorkspace,
            default);
        var firstContainer = TrackContainer(firstWorkspace.AssignmentId);
        var firstRun = firstAttempt.RunAsync(default);
        await WaitForCheckpointAsync(sessionId, firstWorkspace.OutputPath, firstRun);
        Assert.True(File.Exists(Path.Combine(firstWorkspace.OutputPath, "before-checkpoint.csv")));
        // Confirm the Pause=1 mode input actually entered the blocking branch inside the sandbox.
        await WaitForOutputMarkerAsync(
            Path.Combine(firstWorkspace.OutputPath, "pause-entered.csv"),
            "pause-branch-entered",
            firstRun);
        // Deliberately delayed interruption control: the first attempt must remain alive with no
        // resumed output for 3500 ms before forced termination is issued.
        await Task.Delay(3500);
        Assert.False(firstRun.IsCompleted, "The paused first attempt completed before forced termination.");
        Assert.False(
            File.Exists(Path.Combine(firstWorkspace.OutputPath, "resumed.csv")),
            "The paused first attempt produced resumed.csv before forced termination.");
        Assert.Equal(0, (await _docker.RunAsync("docker", ["kill", firstContainer])).ExitCode);
        Assert.Equal(137, (await firstRun).ExitCode);
        await firstAttempt.DestroyAsync(default);
        Assert.False(await ContainerExistsAsync(firstContainer));
        await firstWorkspace.DestroyAsync();
        Assert.False(Directory.Exists(firstWorkspace.RootPath));

        // Negative control: resuming the checkpointed session with a DIFFERENT script must fail
        // closed with PREFLIGHT_PIN_MISMATCH before producing any output.
        var differentArtifact = await artifacts.PutScriptAsync(DifferentScriptAfterCheckpoint);
        var rejectedWorkspace = await Workspaces().AssignAsync(Identity("tenant-a"));
        var rejectedAttempt = await provider.PrepareAsync(
            Request(differentArtifact, "tenant-a") with
            {
                AdmissionId = "live-checkpoint-mismatch",
                SessionId = sessionId,
                ResumeFromCheckpoint = true
            },
            rejectedWorkspace,
            default);
        TrackContainer(rejectedWorkspace.AssignmentId);
        var rejectedOutcome = await rejectedAttempt.RunAsync(default);
        Assert.Equal(SandboxTerminalStatus.Failed, rejectedOutcome.Status);
        Assert.Contains(
            "PREFLIGHT_PIN_MISMATCH",
            $"{rejectedOutcome.Result?.ErrorMessage}\n{rejectedOutcome.SanitizedDiagnostic}",
            StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(rejectedWorkspace.OutputPath, "resumed.csv")));
        Assert.False(File.Exists(Path.Combine(rejectedWorkspace.OutputPath, "before-checkpoint.csv")));
        await rejectedAttempt.DestroyAsync(default);
        await rejectedWorkspace.DestroyAsync();

        // The second sandbox is a different assignment in a different container, running the exact
        // same immutable script artifact and sharing only the tenant's session root.
        var secondWorkspace = await Workspaces().AssignAsync(Identity("tenant-a"));
        Assert.NotEqual(firstWorkspace.AssignmentId, secondWorkspace.AssignmentId);
        await File.WriteAllTextAsync(Path.Combine(secondWorkspace.InputPath, "mode.csv"), "Pause\n0\n");
        var secondAttempt = await provider.PrepareAsync(
            Request(scriptArtifact, "tenant-a") with
            {
                AdmissionId = "live-checkpoint-2",
                SessionId = sessionId,
                ResumeFromCheckpoint = true
            },
            secondWorkspace,
            default);
        var secondContainer = TrackContainer(secondWorkspace.AssignmentId);
        Assert.NotEqual(firstContainer, secondContainer);
        var outcome = await secondAttempt.RunAsync(default);

        AssertSucceeded(outcome);
        // The pre-checkpoint step did not re-run in the second sandbox, pause mode did not trigger,
        // and @Stage came from the checkpoint persisted by the first sandbox before it was killed.
        Assert.False(File.Exists(Path.Combine(secondWorkspace.OutputPath, "before-checkpoint.csv")));
        Assert.False(File.Exists(Path.Combine(secondWorkspace.OutputPath, "pause-entered.csv")));
        Assert.Contains(
            "checkpointed-by-the-first-sandbox",
            await File.ReadAllTextAsync(Path.Combine(secondWorkspace.OutputPath, "resumed.csv")));

        await secondAttempt.DestroyAsync(default);
        Assert.False(await ContainerExistsAsync(secondContainer));
        await secondWorkspace.DestroyAsync();
        // Both sandboxes wrote this session as their own uid; the orchestrator's account must
        // still be able to remove it (retention, tenant offboarding, fixture cleanup).
        Directory.Delete(Path.Combine(SessionRoot, "tenant-a", sessionId), recursive: true);
    }

    /// <summary>
    /// Reserved placement on a host fixed to one tenant: its own tenant's work actually runs there,
    /// and foreign tenant or pool work is refused before any runtime exists. The refusal half is what
    /// distinguishes a reserved host from an ordinary one that merely happens to be running a single
    /// tenant's jobs today.
    /// </summary>
    protected async Task VerifyReservedPlacementRunsOnlyTheHostsOwnTenantAndPool(
        DockerSandboxExecutionOptions? hostOptions = null)
    {
        var options = hostOptions ?? Options();
        Assert.False(
            string.IsNullOrWhiteSpace(options.DedicatedTenantId),
            "This lane must be configured as a tenant-dedicated host.");
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync(HarmlessScript);
        var provider = new DockerSandboxExecutionProvider(options, _docker, artifacts);
        var ownTenant = options.DedicatedTenantId!;

        // Positive: the reserved host runs its own tenant's work, on the runtime it claims.
        var workspace = await Workspaces().AssignAsync(Identity(ownTenant));
        var attempt = await provider.PrepareAsync(
            Request(artifact, ownTenant) with { AdmissionId = "live-reserved-1" }, workspace, default);
        var container = TrackContainer(workspace.AssignmentId);
        Assert.Equal(Tier, attempt.Evidence.IsolationTier);
        Assert.Equal(ExpectedRuntime, attempt.Evidence.Runtime);
        var inspected = await InspectAsync(container);
        Assert.Equal(
            ownTenant,
            inspected.GetProperty("Config").GetProperty("Labels")
                .GetProperty(DockerSandboxExecutionProvider.TenantLabel).GetString());
        AssertSucceeded(await attempt.RunAsync(default));
        await attempt.DestroyAsync(default);
        await workspace.DestroyAsync();

        // Negative: another tenant's work is refused, and no runtime is created for it at all.
        var foreignWorkspace = await Workspaces().AssignAsync(Identity("tenant-b"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provider.PrepareAsync(
            Request(artifact, "tenant-b") with { AdmissionId = "live-reserved-foreign" },
            foreignWorkspace,
            default));
        Assert.Empty(await ListContainersAsync(
            $"label={DockerSandboxExecutionProvider.AssignmentLabel}={foreignWorkspace.AssignmentId}"));
        await foreignWorkspace.DestroyAsync();

        // Negative: its own tenant placed in a different capacity pool is refused too, so a reserved
        // host cannot be borrowed by pointing other capacity at it.
        var foreignPoolWorkspace = await Workspaces().AssignAsync(Identity(ownTenant));
        var foreignPool = Request(artifact, ownTenant);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provider.PrepareAsync(
            foreignPool with
            {
                AdmissionId = "live-reserved-foreign-pool",
                AdmissionPolicy = foreignPool.AdmissionPolicy with { PoolId = "shared-elsewhere" }
            },
            foreignPoolWorkspace,
            default));
        Assert.Empty(await ListContainersAsync(
            $"label={DockerSandboxExecutionProvider.AssignmentLabel}={foreignPoolWorkspace.AssignmentId}"));
        await foreignPoolWorkspace.DestroyAsync();
    }

    /// <summary>
    /// A granted capability reaches a real container: mounted read-only at its own path, with the
    /// material nowhere in the command, and the workload still runs. Proving the mount on a live
    /// runtime is the part a command-construction test cannot show.
    /// </summary>
    protected async Task VerifyGrantedCapabilityIsMountedReadOnlyOnALiveRuntime()
    {
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync(HarmlessScript);
        var workspace = await Workspaces().AssignAsync(Identity("tenant-a"));
        var provider = new DockerSandboxExecutionProvider(
            Options(), _docker, artifacts, new StaticCapabilityResolver("live-capability-material"));

        var attempt = await provider.PrepareAsync(
            Request(artifact, "tenant-a") with
            {
                AdmissionId = "live-capability-1",
                CapabilityHandles = ["warehouse-reader"]
            },
            workspace,
            default);
        var container = TrackContainer(workspace.AssignmentId);

        var mounts = (await InspectAsync(container)).GetProperty("Mounts").EnumerateArray().ToArray();
        Assert.Contains(workspace.AssignmentId, MountSource(mounts, "/var/lib/etl-sql/capabilities"));
        Assert.False(
            MountRw(mounts, "/var/lib/etl-sql/capabilities"),
            "A workload may read the capabilities it was granted and must not be able to add to them.");

        AssertSucceeded(await attempt.RunAsync(default));
        await attempt.DestroyAsync(default);
        await workspace.DestroyAsync();
        // The material lived in the assignment, so it is gone with it.
        Assert.False(Directory.Exists(Path.Combine(workspace.RootPath, "capabilities")));
    }

    private sealed class StaticCapabilityResolver(string material) : ISandboxCapabilityResolver
    {
        public Task<string> ResolveAsync(
            SandboxAssignmentIdentity assignment,
            string capabilityHandle,
            CancellationToken cancellationToken) => Task.FromResult(material);
    }

    protected async Task VerifyUnprovenRuntimeDetachmentRetainsWritableStateInsteadOfDeletingIt()
    {
        var artifacts = ArtifactStore();
        var artifact = await artifacts.PutScriptAsync(HarmlessScript);
        var workspaces = new CapturingWorkspaceProvider(Workspaces());
        var provider = new DockerSandboxExecutionProvider(
            Options(), new UnprovableRemovalCommandRunner(_docker), artifacts);
        var coordinator = new SandboxExecutionCoordinator(workspaces, Admissions());

        var teardown = await Assert.ThrowsAsync<SandboxTeardownException>(() =>
            coordinator.ExecuteAsync(provider, Request(artifact, "tenant-a")));
        var assignment = workspaces.Assignments.Single();
        TrackContainer(assignment.AssignmentId);

        Assert.NotNull(teardown.AdmissionId);
        // Deleting a root a possibly-live runtime may still have mounted is worse than retaining it.
        Assert.True(
            Directory.Exists(assignment.RootPath),
            "Writable state must be retained for fenced reconciliation when detachment is unproven.");
    }

    /// <summary>Reports what the sandbox actually said, so a failing run is diagnosable from the log.</summary>
    private static void AssertSucceeded(SandboxExecutionOutcome outcome) =>
        Assert.True(
            outcome.Status == SandboxTerminalStatus.Succeeded,
            $"Sandbox run did not succeed: status={outcome.Status}, exit={outcome.ExitCode}, " +
            $"diagnostic={outcome.SanitizedDiagnostic}, error={outcome.Result?.ErrorMessage}");

    private static string MountSource(IReadOnlyList<JsonElement> mounts, string destination) =>
        mounts.Single(mount => mount.GetProperty("Destination").GetString() == destination)
            .GetProperty("Source").GetString()!;

    private static bool MountRw(IReadOnlyList<JsonElement> mounts, string destination) =>
        mounts.Single(mount => mount.GetProperty("Destination").GetString() == destination)
            .GetProperty("RW").GetBoolean();

    private async Task<JsonElement> InspectAsync(string container)
    {
        var result = await _docker.RunAsync("docker", ["inspect", container]);
        Assert.Equal(0, result.ExitCode);
        using var document = JsonDocument.Parse(result.StandardOutput);
        return document.RootElement[0].Clone();
    }

    private async Task<bool> ContainerExistsAsync(string container) =>
        !DockerSandboxExecutionProvider.IsContainerAbsent(
            await _docker.RunAsync("docker", ["inspect", container]));

    private async Task<string[]> ListContainersAsync(string filter)
    {
        var result = await _docker.RunAsync(
            "docker", ["ps", "--all", "--filter", filter, "--format", "{{.ID}}"]);
        Assert.Equal(0, result.ExitCode);
        return result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    private async Task WaitForRunningAsync(string container)
    {
        // flaky-wait-budget-ok: container inspect status polling deadline
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var state = await _docker.RunAsync(
                "docker", ["inspect", "--format", "{{.State.Status}}", container]);
            if (state.ExitCode == 0 && state.StandardOutput.Trim()
                    .Equals("running", StringComparison.OrdinalIgnoreCase))
                return;
            await Task.Delay(100);
        }

        Assert.Fail($"The sandbox container '{container}' never reached the running state.");
    }

    /// <summary>
    /// Waits for the checkpoint to be durable on the tenant's session root rather than for a log
    /// line, so the kill below cannot race the write it is supposed to happen after.
    /// </summary>
    private async Task WaitForCheckpointAsync(
        string sessionId, string outputPath, Task<SandboxExecutionOutcome>? runTask = null)
    {
        // The label handler awaits SaveSession before writing the signal file. Observe that
        // completion without opening its live SQLite database from another OS.
        // A Windows SQLite reader racing the Linux writer caused SQLITE_IOERR during initialization.
        var metadata = Path.Combine(SessionRoot, "tenant-a", sessionId, "metadata.db");
        var signal = Path.Combine(outputPath, "checkpoint-ready.csv");
        // flaky-wait-budget-ok: checkpoint file settling deadline
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (DateTime.UtcNow < deadline)
        {
            if (runTask is { IsCompleted: true })
            {
                var earlyOutcome = await runTask;
                Assert.Fail($"The sandbox exited prematurely before checkpointing (exit code {earlyOutcome.ExitCode}): {earlyOutcome.SanitizedDiagnostic}\n{earlyOutcome.Result?.ErrorMessage}");
            }

            if (File.Exists(signal))
            {
                await using var stream = new FileStream(signal, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite, 4096, FileOptions.Asynchronous);
                using var reader = new StreamReader(stream);
                var content = await reader.ReadToEndAsync();
                if (content.Contains("sandbox-checkpoint-ready", StringComparison.Ordinal))
                {
                    Assert.True(File.Exists(metadata), "The checkpoint completion signal has no persisted database.");
                    return;
                }
            }

            await Task.Delay(150);
        }

        Assert.Fail($"The sandbox never persisted a settled checkpoint for session '{sessionId}'.");
    }

    private static async Task WaitForOutputMarkerAsync(
        string markerPath, string expectedText, Task<SandboxExecutionOutcome>? runTask = null)
    {
        // flaky-wait-budget-ok: sandbox output marker deadline
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if (runTask is { IsCompleted: true })
            {
                var earlyOutcome = await runTask;
                Assert.Fail($"The sandbox exited prematurely before writing '{Path.GetFileName(markerPath)}' (exit code {earlyOutcome.ExitCode}): {earlyOutcome.SanitizedDiagnostic}\n{earlyOutcome.Result?.ErrorMessage}");
            }

            if (File.Exists(markerPath))
            {
                await using var stream = new FileStream(markerPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite, 4096, FileOptions.Asynchronous);
                using var reader = new StreamReader(stream);
                var content = await reader.ReadToEndAsync();
                if (content.Contains(expectedText, StringComparison.Ordinal))
                    return;
            }

            await Task.Delay(100);
        }

        Assert.Fail($"The sandbox never wrote expected marker '{expectedText}' to '{Path.GetFileName(markerPath)}'.");
    }

    private static async Task<SandboxWorkspaceAssignment> WaitForAssignmentAsync(
        CapturingWorkspaceProvider workspaces)
    {
        // flaky-wait-budget-ok: workspace allocation deadline
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if (workspaces.Assignments.Count > 0) return workspaces.Assignments[0];
            await Task.Delay(50);
        }

        throw new TimeoutException("The coordinator never allocated a sandbox workspace assignment.");
    }

    private string TrackContainer(string assignmentId)
    {
        var container = $"etlsql-{assignmentId}";
        _containers.Add(container);
        return container;
    }

    private FileSystemImmutableSandboxArtifactStore ArtifactStore() => new(
        new ImmutableSandboxArtifactStoreOptions { RootPath = Path.Combine(_root, "artifacts") });

    private FileSystemSandboxWorkspaceProvider Workspaces() => new(
        new FileSystemSandboxWorkspaceOptions { RootPath = Path.Combine(_root, "workspaces") });

    /// <summary>The single capacity pool these lanes place work in.</summary>
    protected const string ReservedPoolId = "sandbox-pool";

    private static ISandboxAdmissionController Admissions() => new FairShareSandboxAdmissionController(
        new SandboxAdmissionControllerOptions
        {
            PoolCapacities = new Dictionary<string, int>(StringComparer.Ordinal) { [ReservedPoolId] = 4 }
        });

    private static SandboxAssignmentIdentity Identity(string tenant) => new(
        TenantContext.FromVerifiedCredential(tenant), "run-1", "attempt-1");

    protected string SessionRoot => Path.Combine(_root, "sessions");

    protected string ProvisionMachineKeyRoot()
    {
        var root = Path.Combine(_root, "keys");
        Directory.CreateDirectory(root);
        foreach (var tenant in new[] { "tenant-a", "tenant-b" })
        {
            var path = Path.Combine(root, $"{tenant}.key");
            if (!File.Exists(path))
                File.WriteAllBytes(path, System.Security.Cryptography.RandomNumberGenerator.GetBytes(64));
        }

        return root;
    }

    private SandboxWorkloadRequest Request(ImmutableSandboxArtifact artifact, string tenant) => new()
    {
        Assignment = Identity(tenant),
        ArtifactId = artifact.ArtifactId,
        ArtifactHash = artifact.Hash,
        PolicyVersion = "policy-v1",
        BindingVersion = "binding-v1",
        RequiredIsolationTier = Tier,
        Limits = new SandboxResourceLimits
        {
            MaxDuration = TimeSpan.FromMinutes(5),
            MaxMemoryBytes = 512 * 1024 * 1024,
            MaxScratchBytes = 32 * 1024 * 1024,
            MaxProcesses = 64,
            MaxCpuCores = 2,
            MaxConnectorConcurrency = 8
        },
        AdmissionPolicy = new ResolvedSandboxAdmissionPolicy
        {
            PoolId = ReservedPoolId,
            TenantWeight = 1,
            MaxConcurrentAttempts = 2,
            MaxQueuedAttempts = 2
        }
    };

    private static ETL_SQL.Orchestrator.Storage.SandboxAdmissionLedgerEntry Admission(string id) => new(
        1, id, "tenant-a", "sandbox-pool", 1, 1, 2,
        ETL_SQL.Orchestrator.Storage.SandboxAdmissionState.Retained, "node", DateTimeOffset.UtcNow, 2,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "retained");

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var container in _containers)
        {
            try
            {
                await _docker.RunAsync("docker", ["rm", "--force", "--volumes", container]);
            }
            catch
            {
                // A leftover container is reported by the assertions that care about it; teardown of
                // the temporary host root must still run.
            }
        }

        if (!Directory.Exists(_root)) return;
        // Sandboxes share this account's group (setgid leaves, umask 0007), so everything they
        // wrote here is removable by this account. A failure is a real leak, not noise to swallow.
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private sealed class CapturingWorkspaceProvider(ISandboxWorkspaceProvider inner) : ISandboxWorkspaceProvider
    {
        public List<SandboxWorkspaceAssignment> Assignments { get; } = [];

        public async ValueTask<SandboxWorkspaceAssignment> AssignAsync(
            SandboxAssignmentIdentity identity,
            CancellationToken cancellationToken = default)
        {
            var assignment = await inner.AssignAsync(identity, cancellationToken);
            lock (Assignments) Assignments.Add(assignment);
            return assignment;
        }
    }

    /// <summary>Makes runtime removal report failure so the unproven-detachment path can be exercised.</summary>
    private sealed class UnprovableRemovalCommandRunner(ISandboxCommandRunner inner) : ISandboxCommandRunner
    {
        public Task<SandboxCommandResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default) =>
            arguments.Count > 0 && arguments[0] == "rm"
                ? Task.FromResult(new SandboxCommandResult(
                    1, "", "simulated: the runtime did not prove it released the assignment"))
                : inner.RunAsync(executable, arguments, cancellationToken);
    }
}
