using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Governance.WorkerProtocol;

namespace ETL_SQL.Orchestrator.Execution;

public sealed record SandboxCommandResult(int ExitCode, string StandardOutput, string StandardError);

public interface ISandboxCommandRunner
{
    Task<SandboxCommandResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default);
}

public sealed class ProcessSandboxCommandRunner : ISandboxCommandRunner
{
    private const int MaxCapturedCharacters = 2_000_000;

    public async Task<SandboxCommandResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        var start = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new InvalidOperationException("The sandbox runtime command did not start.");
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, cancellationToken);
        var stderrTask = ReadBoundedAsync(process.StandardError, cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        return new SandboxCommandResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[8192];
        var head = new StringBuilder();
        var tail = new StringBuilder();
        const int halfMax = MaxCapturedCharacters / 2;
        long totalRead = 0;

        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0) break;
            totalRead += read;

            if (head.Length < halfMax)
            {
                var takeHead = Math.Min(read, halfMax - head.Length);
                head.Append(buffer, 0, takeHead);
                if (takeHead < read)
                {
                    var rem = read - takeHead;
                    tail.Append(buffer, takeHead, rem);
                    if (tail.Length > halfMax)
                    {
                        tail.Remove(0, tail.Length - halfMax);
                    }
                }
            }
            else
            {
                tail.Append(buffer, 0, read);
                if (tail.Length > halfMax)
                {
                    tail.Remove(0, tail.Length - halfMax);
                }
            }
        }

        if (totalRead <= MaxCapturedCharacters)
        {
            return head.ToString() + tail.ToString();
        }

        return head.ToString() + "\n... [truncated] ...\n" + tail.ToString();
    }
}

public enum DockerSandboxMode
{
    Hardened,
    Standard
}

public sealed record DockerSandboxExecutionOptions
{
    public DockerSandboxMode Mode { get; init; } = DockerSandboxMode.Hardened;
    public string DockerExecutable { get; init; } = "docker";
    public required string Image { get; init; }
    public string? ImageDigest { get; init; }
    public string? LocalImageId { get; init; }
    public required string Runtime { get; init; }
    public required string HostPolicyVersion { get; init; }
    public required string SessionRoot { get; init; }
    public required string MachineKeyRoot { get; init; }
    public string Entrypoint { get; init; } = "etl-sql";
    public string User { get; init; } = "65532:65532";
    public string? DedicatedTenantId { get; init; }
    public string? DedicatedPoolId { get; init; }
    /// <summary>
    /// Host block device that carries sandbox I/O (for example <c>/dev/sda</c>). Block-I/O throttling
    /// is per-device, so a host that does not declare one cannot honour a profile's IOPS ceiling and
    /// must refuse that work instead of running it unthrottled.
    /// </summary>
    public string? IopsThrottleDevice { get; init; }

    /// <summary>
    /// How often a running sandbox's cgroup CPU and memory counters are read from the host side.
    /// Metered sandbox CPU and peak memory come only from these samples, never from the engine's
    /// own envelope, so a run shorter than one interval is metered with neither.
    /// </summary>
    public TimeSpan HostCounterSampleInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a run may go without a successful counter read, counted back from its end, before
    /// the unread time is charged at the profile's limits (fail closed). Covers container start-up,
    /// the exit race and a slow <c>docker exec</c>; must be at least the sample interval.
    /// </summary>
    public TimeSpan HostCounterGracePeriod { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// When true, container preparation refuses images whose <c>etl-sql.sandbox.worker-protocol</c>
    /// label is not exactly <c>2</c>. Remains <c>false</c> while the framed Docker transport is dormant.
    /// </summary>
    public bool RequireWorkerProtocolV2 { get; init; }

    /// <summary>
    /// The host group the sandbox shares its writable mounts through. It is the orchestrator's own
    /// effective group; it is settable only so tests can exercise both shapes on any host.
    /// </summary>
    internal uint? SharedGroupId { get; init; } = SandboxFilePermissions.CurrentSharedGroupId;
}

/// <summary>
/// Docker OCI binding for hostile tenant work. Hardened and Dedicated evidence is emitted only for
/// allowlisted non-default runtimes (gVisor/Kata); an ordinary shared-kernel runc container can never
/// satisfy those tiers.
/// </summary>
public sealed class DockerSandboxExecutionProvider : ISandboxExecutionProvider
{
    public bool SupportsJobState => true;
    private const string CapabilityMount = "/var/lib/etl-sql/capabilities";
    internal const string AdmissionLabel = "com.etlsql.sandbox.admission";
    internal const string TenantLabel = "com.etlsql.sandbox.tenant";
    internal const string AssignmentLabel = "com.etlsql.sandbox.assignment";
    private readonly DockerSandboxExecutionOptions _options;
    private readonly ISandboxCommandRunner _commands;
    private readonly IImmutableSandboxArtifactStore _artifacts;
    private readonly ISandboxCapabilityResolver? _capabilities;
    private readonly string _sessionRoot;
    private readonly string _machineKeyRoot;

    public DockerSandboxExecutionProvider(
        DockerSandboxExecutionOptions options,
        ISandboxCommandRunner commands,
        IImmutableSandboxArtifactStore artifacts,
        ISandboxCapabilityResolver? capabilities = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _commands = commands ?? throw new ArgumentNullException(nameof(commands));
        _artifacts = artifacts ?? throw new ArgumentNullException(nameof(artifacts));
        _capabilities = capabilities;
        ValidateOptions(options);
        _sessionRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.SessionRoot));
        _machineKeyRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.MachineKeyRoot));
        Directory.CreateDirectory(_sessionRoot);
        Directory.CreateDirectory(_machineKeyRoot);
        // Persistent tenant session state and key material stay unreachable to every other account on
        // the host. Only the per-tenant leaf a sandbox actually mounts is opened to its uid.
        SandboxFilePermissions.RestrictToOwner(_sessionRoot);
        SandboxFilePermissions.RestrictToOwner(_machineKeyRoot);
    }

    public async Task<ISandboxAttempt> PrepareAsync(
        SandboxWorkloadRequest request,
        SandboxWorkspaceAssignment workspace,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(workspace);
        if (string.IsNullOrWhiteSpace(request.AdmissionId))
            throw new InvalidOperationException("A durably activated admission id is required before runtime preparation.");
        if (request.RequiredIsolationTier < SandboxIsolationTier.Hardened && _options.Mode == DockerSandboxMode.Hardened)
            throw new InvalidOperationException("The hardened Docker provider accepts only Hardened or Dedicated work.");
        if (request.RequiredIsolationTier >= SandboxIsolationTier.Hardened && _options.Mode == DockerSandboxMode.Standard)
            throw new InvalidOperationException("The Standard Docker provider accepts only Standard work.");
        SandboxCpuBudget.Validate(request.Limits);
        if (_options.Mode == DockerSandboxMode.Hardened)
            SandboxMemoryBudget.RequireHardenedMinimum(request.Limits.MaxMemoryBytes, "The sandbox profile");
        if (request.Limits.MaxIops is not null && string.IsNullOrWhiteSpace(_options.IopsThrottleDevice))
            throw new InvalidOperationException(
                "This sandbox host declares no block device for I/O throttling and cannot enforce the " +
                "profile's IOPS limit; running the workload unthrottled would make the ceiling fictional.");
        if (request.CapabilityHandles.Count != 0 && _capabilities is null)
            throw new NotSupportedException(
                "This sandbox host has no capability resolver configured, so it cannot honour the " +
                "capabilities this workload was granted; it refuses the work rather than running it " +
                "without them.");
        if (request.VariableOverrides.Count != 0)
            throw new NotSupportedException(
                "Docker sandbox variable override injection is not configured; values will not be exposed in process arguments.");

        var tenantId = request.Assignment.Tenant.Tenant.Value;
        if (!string.IsNullOrWhiteSpace(_options.DedicatedTenantId) &&
            (!string.Equals(_options.DedicatedTenantId, tenantId, StringComparison.Ordinal) ||
             !string.Equals(_options.DedicatedPoolId, request.AdmissionPolicy.PoolId, StringComparison.Ordinal)))
        {
            throw new UnauthorizedAccessException(
                "This dedicated worker refuses work outside its fixed tenant and capacity pool.");
        }
        if (request.RequiredIsolationTier == SandboxIsolationTier.Dedicated)
        {
            if (!string.Equals(_options.DedicatedTenantId, tenantId, StringComparison.Ordinal) ||
                !string.Equals(_options.DedicatedPoolId, request.AdmissionPolicy.PoolId, StringComparison.Ordinal))
                throw new UnauthorizedAccessException(
                    "Dedicated sandbox work does not match this worker's fixed tenant and capacity pool.");
        }

        var scriptPath = Path.Combine(workspace.InputPath, "job.etlsql");
        await _artifacts.StageAsync(request.ArtifactId, request.ArtifactHash, scriptPath, cancellationToken);
        var capabilityPath = await StageCapabilitiesAsync(request, workspace, cancellationToken);
        var identityPath = await StageIdentityAsync(request, workspace, cancellationToken);
        var sessionPath = ResolveTenantSessionPath(tenantId);
        var machineKeyPath = ResolveTenantMachineKeyPath(tenantId);
        // The session mount is read-write and the sandbox runs as an unprivileged uid, so this leaf
        // must admit that uid or the workload cannot persist session or checkpoint state at all.
        SandboxFilePermissions.AllowUnprivilegedSandboxWrites(
            Directory.CreateDirectory(sessionPath).FullName, _options.SharedGroupId);
        RequireDockerMountSource(workspace.InputPath);
        RequireDockerMountSource(workspace.OutputPath);
        RequireDockerMountSource(sessionPath);
        RequireDockerMountSource(machineKeyPath);

        var image = await InspectImageAsync(cancellationToken);
        if (_options.RequireWorkerProtocolV2)
        {
            await DockerSandboxProtocolV2.InspectWorkerProtocolAsync(
                _commands, _options.DockerExecutable, _options.Image, cancellationToken);
        }
        if (request.ExecutionIdentity is not null)
        {
            var identityVersion = await RequireSuccessAsync(
                ["image", "inspect", "--format", "{{index .Config.Labels \"etl-sql.sandbox.identity-version\"}}", _options.Image],
                "verify sandbox identity protocol", cancellationToken);
            if (identityVersion.Trim() != "1")
                throw new InvalidOperationException("The sandbox worker image does not support required submitter identity.");
        }
        SandboxWorkerState? assignment = null;
        string? resultRoot = null;
        if (request.State != null)
        {
            if (identityPath == null || !request.StateOwner.IsAssigned)
                throw new InvalidOperationException("Sandbox state requires an identity and job.");
            var stateVersion = await RequireSuccessAsync(
                ["image", "inspect", "--format", "{{index .Config.Labels \"etl-sql.sandbox.job-state\"}}", _options.Image],
                "verify sandbox job state support", cancellationToken);
            if (stateVersion.Trim() != "1")
                throw new InvalidOperationException("The sandbox worker image does not support job state. Update the worker image.");
            assignment = new SandboxWorkerState(request.StateOwner.Require(), Guid.NewGuid(), request.State);
            var input = Path.Combine(identityPath, SandboxWorkerState.SnapshotFile);
            await assignment.WriteSnapshotAsync(input, cancellationToken);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(input, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            resultRoot = Directory.CreateDirectory(Path.Combine(workspace.RootPath, "job-state")).FullName;
            SandboxFilePermissions.AllowUnprivilegedSandboxWrites(resultRoot, _options.SharedGroupId);
            RequireDockerMountSource(resultRoot);
        }
        var version = await RequireSuccessAsync(
            ["version", "--format", "{{.Client.Version}}"], "inspect Docker version", cancellationToken);
        await VerifyRuntimeRegisteredAsync(cancellationToken);
        var containerName = $"etlsql-{workspace.AssignmentId}";
        var createInvoked = false;
        try
        {
            createInvoked = true;
            var create = await _commands.RunAsync(
                _options.DockerExecutable,
                BuildCreateArguments(
                    containerName, request, workspace, sessionPath, machineKeyPath, capabilityPath, identityPath, resultRoot),
                cancellationToken);
            RequireSuccess(create, "create hardened sandbox");

            var state = await RequireSuccessAsync(
                ["inspect", "--format", "{{.State.Status}}", containerName],
                "inspect prepared sandbox", cancellationToken);
            if (!state.Trim().Equals("created", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Sandbox preparation did not leave tenant code stopped.");

            var tier = _options.Mode == DockerSandboxMode.Standard
                ? SandboxIsolationTier.Standard
                : (request.RequiredIsolationTier == SandboxIsolationTier.Dedicated
                    ? SandboxIsolationTier.Dedicated
                    : SandboxIsolationTier.Hardened);
            var evidence = new SandboxProviderEvidence(
                "docker-oci", version.Trim(), _options.Runtime, tier, image, _options.HostPolicyVersion);
            return new DockerSandboxAttempt(
                _options, _commands, containerName, request.Limits, evidence, assignment, resultRoot);
        }
        catch (Exception preparationFailure)
        {
            if (createInvoked)
            {
                try
                {
                    var remove = await _commands.RunAsync(
                        _options.DockerExecutable, ["rm", "--force", "--volumes", containerName],
                        CancellationToken.None);
                    var verify = await _commands.RunAsync(
                        _options.DockerExecutable, ["inspect", containerName], CancellationToken.None);
                    if (!IsContainerAbsent(verify))
                        throw new InvalidOperationException("Prepared sandbox removal was not proven.");
                }
                catch (Exception teardownFailure)
                {
                    throw new SandboxPrepareTeardownException(
                        preparationFailure, teardownFailure, request.AdmissionId!);
                }
            }
            throw;
        }
    }

    /// <summary>
    /// Resolves every granted capability on the orchestrator side and writes it into a directory of
    /// this assignment's own, owner-only until the single mounted leaf is opened to the sandbox uid.
    /// Material never reaches an argument or an environment value — only the directory it lives in
    /// does — because argv and the environment are readable by anything that can see the process.
    /// </summary>
    private async Task<string?> StageCapabilitiesAsync(
        SandboxWorkloadRequest request,
        SandboxWorkspaceAssignment workspace,
        CancellationToken cancellationToken)
    {
        if (request.CapabilityHandles.Count == 0) return null;

        var root = Directory.CreateDirectory(Path.Combine(workspace.RootPath, "capabilities")).FullName;
        SandboxFilePermissions.RestrictToOwner(root);
        foreach (var handle in request.CapabilityHandles.Distinct(StringComparer.Ordinal))
        {
            SecretBackedSandboxCapabilityResolver.ValidateHandle(handle);
            var material = await _capabilities!.ResolveAsync(
                request.Assignment, handle, cancellationToken);
            var path = Path.Combine(root, handle);
            if (!Path.GetFullPath(path).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("A capability handle escaped its assignment directory.");

            await File.WriteAllTextAsync(path, material, cancellationToken);
            SandboxFilePermissions.RestrictToOwner(path);
        }

        // The mount is read-only, so opening the leaf lets the workload read its capabilities and
        // nothing else — it cannot add, replace, or erase one.
        SandboxFilePermissions.AllowUnprivilegedSandboxReads(root);
        RequireDockerMountSource(root);
        return root;
    }

    private static async Task<string?> StageIdentityAsync(
        SandboxWorkloadRequest request, SandboxWorkspaceAssignment workspace, CancellationToken cancellationToken)
    {
        if (request.ExecutionIdentity is null) return null;
        var envelope = new ETL_SQL.Core.Governance.SandboxIdentityEnvelope(
            ETL_SQL.Core.Governance.SandboxIdentityEnvelope.CurrentVersion,
            request.Assignment.Tenant.Tenant.Value, request.Assignment.RunId,
            request.Assignment.AttemptId, request.ArtifactHash, request.ExecutionIdentity);
        envelope.Validate(request.Assignment.Tenant.Tenant.Value, request.Assignment.RunId,
            request.Assignment.AttemptId, request.ArtifactHash);
        var json = JsonSerializer.Serialize(envelope);
        if (Encoding.UTF8.GetByteCount(json) > ETL_SQL.Core.Governance.SandboxIdentityEnvelope.MaximumBytes)
            throw new InvalidOperationException("Sandbox execution identity exceeds the worker envelope limit.");
        var root = Directory.CreateDirectory(Path.Combine(workspace.RootPath, "identity")).FullName;
        SandboxFilePermissions.RestrictToOwner(root);
        var file = Path.Combine(root, "request.json");
        await File.WriteAllTextAsync(file, json, cancellationToken);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        SandboxFilePermissions.AllowUnprivilegedSandboxReads(root);
        RequireDockerMountSource(root);
        return root;
    }

    private IReadOnlyList<string> BuildCreateArguments(
        string containerName,
        SandboxWorkloadRequest request,
        SandboxWorkspaceAssignment workspace,
        string sessionPath,
        string machineKeyPath,
        string? capabilityPath,
        string? identityPath, string? resultRoot)
    {
        var args = new List<string>
        {
            "create", "--name", containerName,
        };
        DockerSandboxProtocolV2.AppendHardeningAndResourceLimits(args, _options.Runtime, _options.User, request.Limits);
        args.AddRange(
        [
            "--mount", $"type=bind,source={workspace.InputPath},target=/workspace/input,readonly",
            "--mount", $"type=bind,source={workspace.OutputPath},target=/workspace/output",
            "--mount", $"type=bind,source={sessionPath},target=/var/lib/etl-sql/sessions",
            "--mount", $"type=bind,source={machineKeyPath},target=/run/secrets/etlsql-machine-key,readonly",
            "--env", "Session__Root=/var/lib/etl-sql/sessions",
            "--env", ETL_SQL.Core.Execution.Effects.HostedExecution.HostedRunEnvironmentName + "=1",
            // Without this, the job directories the sandbox uid creates under the session mount are
            // 0755 and this account can never remove them. With a shared group the mask keeps them
            // owner-and-group only; see SandboxFilePermissions.
            "--env", "ETLSQL_SANDBOX_UMASK=" + SandboxFilePermissions.UmaskFor(_options.SharedGroupId),
            // --memory above bounds the run. The host RAM floor protects a shared host; inside a
            // capped container it can exceed the whole cap and refuse every grant.
            "--env", "Orchestration__ResourceManagement__SystemMemoryFloorMB=0",
            "--env", "ETLSQL_MACHINE_KEY_FILE=/run/secrets/etlsql-machine-key",
            "--env", "TMPDIR=/workspace/scratch",
            // Server-owned per-tenant ceiling, not the worker image's default.
            "--env", "Engine__MaxConnectionsPerScript=" +
                     request.Limits.MaxConnectorConcurrency.ToString(CultureInfo.InvariantCulture),
            // Every writable location the workload can reach is this assignment's single-use tmpfs.
            // The root is read-only and the tenant uid is unmapped, so a home, XDG, machine-key
            // cache, log, or outbox path left at its default would either abort the run or write
            // where a later assignment could observe it. These are server-owned, not caller-supplied.
            "--env", "HOME=/workspace/scratch",
            "--env", "XDG_DATA_HOME=/workspace/scratch",
            "--env", "XDG_CONFIG_HOME=/workspace/scratch",
            "--env", "XDG_CACHE_HOME=/workspace/scratch",
            "--env", "ETLSQL_SECURITY_EVENT_OUTBOX_PATH=/workspace/scratch/security-events.db",
            "--env", "Logging__AppLog__Directory=/workspace/scratch/logs/app",
            "--env", "Security__PathProtectionMode=Defined",
            "--env", "Security__ApprovedSafeZones__0=/workspace",
            "--env", "Security__ApprovedSafeZones__1=/var/lib/etl-sql/sessions",
            "--workdir", "/workspace",
            "--label", $"{AdmissionLabel}={request.AdmissionId}",
            "--label", $"{TenantLabel}={request.Assignment.Tenant.Tenant.Value}",
            "--label", $"{AssignmentLabel}={workspace.AssignmentId}",
            "--entrypoint", _options.Entrypoint,
            _options.Image,
            // --log also selects the script log directory, which otherwise defaults to a path under
            // the read-only working directory.
            "run", "/workspace/input/job.etlsql", "--json", "--log", "/workspace/scratch/logs/scripts"
        ]);
        // The writable mounts are 2770 in this process's group; the sandbox reaches them through it.
        if (_options.SharedGroupId is { } sharedGroup)
            args.InsertRange(args.IndexOf("--user") + 2,
                ["--group-add", sharedGroup.ToString(CultureInfo.InvariantCulture)]);
        if (capabilityPath is not null)
        {
            args.InsertRange(args.IndexOf("--workdir"),
            [
                "--mount", $"type=bind,source={capabilityPath},target={CapabilityMount},readonly",
                "--env", $"ETLSQL_CAPABILITY_ROOT={CapabilityMount}",
                "--env", $"Security__ApprovedSafeZones__2={CapabilityMount}"
            ]);
        }
        if (resultRoot != null)
        {
            args.InsertRange(args.IndexOf("--workdir"),
            [
                "--mount", $"type=bind,source={resultRoot},target={SandboxWorkerState.ResultDirectory}",
                "--env", $"{SandboxWorkerState.RequiredVariable}=1"
            ]);
        }
        if (identityPath is not null)
        {
            args.InsertRange(args.IndexOf("--workdir"),
            [
                "--mount", $"type=bind,source={identityPath},target={ETL_SQL.Core.Governance.SandboxIdentityEnvelope.WorkerDirectory},readonly",
                "--env", "ETLSQL_SANDBOX_IDENTITY_REQUIRED=1",
                "--env", $"ETLSQL_SANDBOX_TENANT={request.Assignment.Tenant.Tenant.Value}",
                "--env", $"ETLSQL_SANDBOX_RUN={request.Assignment.RunId}",
                "--env", $"ETLSQL_SANDBOX_ATTEMPT={request.Assignment.AttemptId}"
            ]);
        }
        if (request.Limits.MaxRows is { } maxRows)
        {
            args.InsertRange(args.IndexOf("--workdir"),
            [
                "--env",
                "Engine__MaxRowsProcessed=" + maxRows.ToString(CultureInfo.InvariantCulture)
            ]);
        }
        if (request.Limits.MaxIops is { } iops)
        {
            var rate = iops.ToString(CultureInfo.InvariantCulture);
            args.InsertRange(args.IndexOf("--workdir"),
            [
                "--device-read-iops", $"{_options.IopsThrottleDevice}:{rate}",
                "--device-write-iops", $"{_options.IopsThrottleDevice}:{rate}"
            ]);
        }
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            args.Add("--session");
            args.Add(request.SessionId);
        }
        if (request.ResumeFromCheckpoint) args.Add("--resume");
        return args;
    }

    private string ResolveTenantSessionPath(string tenantId)
    {
        var path = Path.GetFullPath(Path.Combine(_sessionRoot, tenantId));
        if (!path.StartsWith(_sessionRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The tenant session path escaped its server-owned root.");
        return path;
    }

    private string ResolveTenantMachineKeyPath(string tenantId)
    {
        var path = Path.GetFullPath(Path.Combine(_machineKeyRoot, $"{tenantId}.key"));
        if (!path.StartsWith(_machineKeyRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The tenant machine-key path escaped its server-owned root.");
        if (!File.Exists(path))
            throw new FileNotFoundException("The tenant sandbox machine-key file is not provisioned.");
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("A tenant sandbox machine-key file cannot be a reparse point.");
        if (new FileInfo(path).Length < 32)
            throw new InvalidDataException("The tenant sandbox machine-key file is too short.");
        return path;
    }

    private async Task<string> InspectImageAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_options.LocalImageId))
        {
            var raw = await RequireSuccessAsync(
                ["image", "inspect", "--format", "{{.Id}}", _options.Image],
                "inspect sandbox local image", cancellationToken);
            if (!string.Equals(raw.Trim(), _options.LocalImageId, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("The local sandbox image does not match the pinned local image ID.");
            return _options.LocalImageId;
        }
        else
        {
            var raw = await RequireSuccessAsync(
                ["image", "inspect", "--format", "{{json .RepoDigests}}", _options.Image],
                "inspect sandbox image", cancellationToken);
            string[] repoDigests;
            try
            {
                repoDigests = JsonSerializer.Deserialize<string[]>(raw.Trim()) ?? [];
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("Docker returned malformed sandbox image digest evidence.", ex);
            }
            if (!repoDigests.Contains(_options.Image, StringComparer.Ordinal))
                throw new UnauthorizedAccessException("The local sandbox image does not match the pinned digest.");
            return _options.ImageDigest!;
        }
    }

    private static void RequireDockerMountSource(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Contains(',') || path.Any(char.IsControl))
            throw new InvalidOperationException(
                "A sandbox mount source is not representable as one Docker --mount value.");
    }

    private async Task VerifyRuntimeRegisteredAsync(CancellationToken cancellationToken)
    {
        var raw = await RequireSuccessAsync(
            ["info", "--format", "{{json .Runtimes}}"],
            "inspect registered OCI runtimes", cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.EnumerateObject().Any(property =>
                    property.Name.Equals(_options.Runtime, StringComparison.OrdinalIgnoreCase)))
                throw new UnauthorizedAccessException("The configured hardened OCI runtime is not registered.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Docker returned malformed OCI runtime evidence.", ex);
        }
    }

    private async Task<string> RequireSuccessAsync(
        IReadOnlyList<string> arguments,
        string operation,
        CancellationToken cancellationToken)
    {
        var result = await _commands.RunAsync(_options.DockerExecutable, arguments, cancellationToken);
        RequireSuccess(result, operation);
        return result.StandardOutput;
    }

    private static void RequireSuccess(SandboxCommandResult result, string operation)
    {
        if (result.ExitCode == 0) return;
        throw new InvalidOperationException(
            $"Failed to {operation}: {LogSanitizer.Clean(result.StandardError.Trim())}");
    }

    internal static bool IsContainerAbsent(SandboxCommandResult result)
    {
        if (result.ExitCode == 0) return false;
        var diagnostic = result.StandardError + "\n" + result.StandardOutput;
        return diagnostic.Contains("No such object", StringComparison.OrdinalIgnoreCase) ||
               diagnostic.Contains("No such container", StringComparison.OrdinalIgnoreCase);
    }

    internal static void ValidateOptions(DockerSandboxExecutionOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.DockerExecutable);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Image);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Runtime);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.HostPolicyVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.SessionRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.MachineKeyRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Entrypoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.User);

        if (options.IopsThrottleDevice is { } device)
        {
            // The device is joined to the rate with ':', so a value carrying its own colon could
            // rewrite the throttle argument instead of naming a device.
            if (string.IsNullOrWhiteSpace(device) || !device.StartsWith('/') || device.Contains(':'))
                throw new ArgumentException(
                    "The sandbox IOPS throttle device must be an absolute host device path without a colon.",
                    nameof(options));
        }

        if (options.Mode == DockerSandboxMode.Hardened)
        {
            if (string.IsNullOrWhiteSpace(options.ImageDigest))
                throw new ArgumentException("Hardened mode requires ImageDigest.", nameof(options));
            if (!string.IsNullOrWhiteSpace(options.LocalImageId))
                throw new ArgumentException("Hardened mode cannot use LocalImageId.", nameof(options));

            var digest = options.ImageDigest.ToLowerInvariant();
            if (!digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 71 ||
                digest[7..].Any(character => !(character is >= '0' and <= '9' or >= 'a' and <= 'f')))
                throw new ArgumentException("The sandbox image must have a canonical sha256 digest.", nameof(options));
            if (!options.Image.EndsWith("@" + digest, StringComparison.Ordinal))
                throw new ArgumentException("The sandbox image reference must be pinned to ImageDigest.", nameof(options));
            if (!ETL_SQL.Core.Security.HardenedOciRuntimes.IsAllowed(options.Runtime))
                throw new ArgumentException("Hardened sandbox runtime must be an allowlisted gVisor or Kata runtime.", nameof(options));
        }
        else if (options.Mode == DockerSandboxMode.Standard)
        {
            if (string.IsNullOrWhiteSpace(options.ImageDigest) && string.IsNullOrWhiteSpace(options.LocalImageId))
                throw new ArgumentException("Standard mode requires ImageDigest or LocalImageId.", nameof(options));
            if (!string.IsNullOrWhiteSpace(options.ImageDigest) && !string.IsNullOrWhiteSpace(options.LocalImageId))
                throw new ArgumentException("Standard mode cannot specify both ImageDigest and LocalImageId.", nameof(options));

            if (!string.IsNullOrWhiteSpace(options.LocalImageId))
            {
                var id = options.LocalImageId.ToLowerInvariant();
                if (!id.StartsWith("sha256:", StringComparison.Ordinal) || id.Length != 71 ||
                    id[7..].Any(character => !(character is >= '0' and <= '9' or >= 'a' and <= 'f')))
                    throw new ArgumentException("The local image id must have a canonical sha256 digest.", nameof(options));
            }
            else if (!string.IsNullOrWhiteSpace(options.ImageDigest))
            {
                var digest = options.ImageDigest.ToLowerInvariant();
                if (!digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 71 ||
                    digest[7..].Any(character => !(character is >= '0' and <= '9' or >= 'a' and <= 'f')))
                    throw new ArgumentException("The sandbox image must have a canonical sha256 digest.", nameof(options));
                if (!options.Image.EndsWith("@" + digest, StringComparison.Ordinal))
                    throw new ArgumentException("The sandbox image reference must be pinned to ImageDigest.", nameof(options));
            }

            if (ETL_SQL.Core.Security.HardenedOciRuntimes.IsAllowed(options.Runtime))
                throw new ArgumentException("Standard sandbox mode cannot use a Hardened runtime.", nameof(options));
        }
        if (options.HostCounterSampleInterval <= TimeSpan.Zero)
            throw new ArgumentException("The sandbox counter sample interval must be positive.", nameof(options));
        if (options.HostCounterGracePeriod < options.HostCounterSampleInterval)
            throw new ArgumentException(
                "The sandbox counter grace period must be at least the sample interval.", nameof(options));
        if (!Path.IsPathFullyQualified(options.SessionRoot))
            throw new ArgumentException("The sandbox session root must be absolute.", nameof(options));
        if (!Path.IsPathFullyQualified(options.MachineKeyRoot))
            throw new ArgumentException("The sandbox machine-key root must be absolute.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.DedicatedTenantId) != string.IsNullOrWhiteSpace(options.DedicatedPoolId))
            throw new ArgumentException("Dedicated tenant and pool bindings must be configured together.", nameof(options));
        if (!string.IsNullOrWhiteSpace(options.DedicatedTenantId))
            ETL_SQL.Core.Multitenancy.TenantId.FromTrustedSource(options.DedicatedTenantId);
    }

    private sealed class DockerSandboxAttempt(
        DockerSandboxExecutionOptions options,
        ISandboxCommandRunner commands,
        string containerName,
        SandboxResourceLimits limits,
        SandboxProviderEvidence evidence,
        SandboxWorkerState? assignment,
        string? resultRoot) : ISandboxAttempt
    {
        public SandboxProviderEvidence Evidence { get; } = evidence;

        public async Task<SandboxExecutionOutcome> RunAsync(CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(limits.MaxDuration);
            using var sampling = new CancellationTokenSource();
            var counters = new HostCounters();
            var clock = Stopwatch.StartNew();
            var sampler = SampleHostCountersAsync(counters, clock, sampling.Token);
            try
            {
                SandboxCommandResult result;
                try
                {
                    result = await commands.RunAsync(
                        options.DockerExecutable, ["start", "--attach", containerName], timeout.Token);
                }
                finally
                {
                    counters.End(clock.Elapsed);
                    await sampling.CancelAsync();
                    await sampler;
                }

                var parsed = ProcessJobExecutor.ParseResult(
                    result.ExitCode, result.StandardOutput, result.StandardError, 0, 0, out var envelopeRead);
                if (!parsed.CountersAvailable)
                {
                    parsed = await EnrichMissingEnvelopeFailureAsync(parsed, result.ExitCode);
                }

                // SA31: CPU and peak memory are what the host measured, never the engine's own claim;
                // the envelope keeps only engine-internal counters (rows, spill bytes).
                parsed = WithHostCounters(parsed, counters);

                WorkerJobStateDelta? delta = null;
                if (assignment != null && parsed.Success && result.ExitCode == 0 && envelopeRead)
                {
                    try
                    {
                        delta = await assignment.ReadResultAsync(Path.Combine(resultRoot!, SandboxWorkerState.ResultFile), timeout.Token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        parsed = parsed with { Success = false, RetryAllowed = false, ErrorMessage = "Missing or invalid sandbox job state result." };
                    }
                }

                // Success is the container's exit code, not only the envelope's claim (ParseResult
                // already discards an envelope that contradicts the exit code).
                return new SandboxExecutionOutcome(
                    parsed.Success && result.ExitCode == 0 ? SandboxTerminalStatus.Succeeded : SandboxTerminalStatus.Failed,
                    result.ExitCode,
                    parsed.ErrorMessage,
                    parsed)
                {
                    EnvelopeRead = envelopeRead,
                    StateDelta = delta,
                };
            }
            catch (OperationCanceledException)
            {
                var wasCancelled = cancellationToken.IsCancellationRequested;
                var message = wasCancelled
                    ? "Sandbox execution was cancelled."
                    : "Sandbox execution exceeded its server-owned duration limit.";
                return new SandboxExecutionOutcome(
                    wasCancelled
                        ? SandboxTerminalStatus.Cancelled
                        : SandboxTerminalStatus.Failed,
                    null,
                    message,
                    WithHostCounters(
                        new ScriptExecutionResult(
                            false,
                            0,
                            message,
                            WasCancelled: wasCancelled,
                            CountersAvailable: false),
                        counters));
            }
        }

        /// <summary>
        /// Puts the host's measurements on <paramref name="result"/>. Time at the end of the run that
        /// no successful read covers, beyond the grace period, is charged at the profile's limits:
        /// <c>MaxCpuCores</c> for every unread second and <c>MaxMemoryBytes</c> as the peak. The
        /// cgroup counters are cumulative, so a gap between two successful reads loses nothing;
        /// only the unread tail can hide usage.
        /// </summary>
        private ScriptExecutionResult WithHostCounters(ScriptExecutionResult result, HostCounters counters)
        {
            var unread = counters.UnreadTail(options.HostCounterGracePeriod);
            SandboxCounterObservability.RecordUnread(unread);
            if (unread <= TimeSpan.Zero)
            {
                return result with
                {
                    CpuTimeSeconds = counters.CpuMicroseconds / 1_000_000d,
                    PeakMemoryBytes = counters.PeakMemoryBytes
                };
            }

            Trace.TraceWarning(
                "Sandbox {0}: no counter read covered the last {1:F1} s; charging it at the profile limits.",
                containerName, unread.TotalSeconds);
            return result with
            {
                CpuTimeSeconds = counters.CpuMicroseconds / 1_000_000d + unread.TotalSeconds * limits.MaxCpuCores,
                PeakMemoryBytes = Math.Max(counters.PeakMemoryBytes, limits.MaxMemoryBytes)
            };
        }

        /// <summary>
        /// Reads the container's cgroup v2 counters until the run ends. The files are kernel-maintained
        /// and the root and <c>/sys</c> are read-only, so tenant code cannot rewrite them. A sample that
        /// fails (the container has exited, or the runtime exposes no cgroup v2 files) is skipped.
        /// </summary>
        private async Task SampleHostCountersAsync(HostCounters counters, Stopwatch clock, CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(options.HostCounterSampleInterval, stop);
                    // The counters a read returns are at least as fresh as the moment it was sent.
                    var sentAt = clock.Elapsed;
                    var sample = await commands.RunAsync(
                        options.DockerExecutable,
                        ["exec", containerName, "cat", "/sys/fs/cgroup/cpu.stat",
                         "/sys/fs/cgroup/memory.current", "/sys/fs/cgroup/memory.peak"],
                        stop);
                    var measured = counters.Observe(sample.StandardOutput, sentAt);
                    SandboxCounterObservability.RecordSample(measured);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // Any failed read, of any kind, is only a missed read: the run's outcome must
                    // never depend on the sampler, and the unread tail is charged fail-closed.
                    SandboxCounterObservability.RecordSample(measured: false);
                    System.Diagnostics.Trace.TraceWarning("Sandbox counter sample failed: {0}", ex.GetType().Name);
                }
            }
        }

        private async Task<ScriptExecutionResult> EnrichMissingEnvelopeFailureAsync(
            ScriptExecutionResult parsed,
            int exitCode)
        {
            try
            {
                var inspect = await commands.RunAsync(
                    options.DockerExecutable,
                    ["inspect", "--format", "{{.State.OOMKilled}}|{{.State.ExitCode}}", containerName],
                    CancellationToken.None);
                if (inspect.ExitCode == 0 && !string.IsNullOrWhiteSpace(inspect.StandardOutput))
                {
                    var parts = inspect.StandardOutput.Trim().Split('|', 2);
                    if (parts.Length >= 1 && bool.TryParse(parts[0], out var oomKilled) && oomKilled)
                    {
                        var oomMessage = $"Sandbox execution was terminated by out-of-memory kill (exit {exitCode}).";
                        return parsed with
                        {
                            Success = false,
                            ErrorMessage = oomMessage,
                            CountersAvailable = false
                        };
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                // Preserve original exit-code diagnostic when inspect is unavailable in unit doubles or after removal.
                System.Diagnostics.Trace.TraceWarning("Sandbox inspect after missing envelope failed: {0}", ex.GetType().Name);
            }

            return parsed;
        }

        public async Task DestroyAsync(CancellationToken cancellationToken)
        {
            var remove = await commands.RunAsync(
                options.DockerExecutable, ["rm", "--force", "--volumes", containerName], cancellationToken);
            if (remove.ExitCode != 0)
                throw new InvalidOperationException(
                    $"Sandbox removal failed: {LogSanitizer.Clean(remove.StandardError.Trim())}");
            var inspect = await commands.RunAsync(
                options.DockerExecutable, ["inspect", containerName], cancellationToken);
            if (!IsContainerAbsent(inspect))
                throw new InvalidOperationException("Sandbox removal did not prove runtime detachment.");
        }
    }
}

/// <summary>The largest host-observed cgroup counters of one sandbox attempt.</summary>
internal sealed class HostCounters
{
    private long _cpuMicroseconds;
    private long _peakMemoryBytes;
    private long _lastMeasuredTicks;
    private long _endTicks = -1;

    public long CpuMicroseconds => Interlocked.Read(ref _cpuMicroseconds);
    public long PeakMemoryBytes => Interlocked.Read(ref _peakMemoryBytes);

    /// <summary>Records when the run ended, measured on the same clock as the reads.</summary>
    public void End(TimeSpan elapsed) => Interlocked.Exchange(ref _endTicks, elapsed.Ticks);

    /// <summary>
    /// The end of the run that no successful CPU read covered, less <paramref name="grace"/>. A run
    /// with no successful read is unread from its start.
    /// </summary>
    public TimeSpan UnreadTail(TimeSpan grace)
    {
        var end = Interlocked.Read(ref _endTicks);
        if (end < 0) return TimeSpan.Zero;
        var unread = TimeSpan.FromTicks(end - Interlocked.Read(ref _lastMeasuredTicks)) - grace;
        return unread > TimeSpan.Zero ? unread : TimeSpan.Zero;
    }

    /// <summary>
    /// Observes one read sent at <paramref name="sentAt"/>. It covers the run up to that moment only
    /// when it carried both CPU usage and a memory value; a read missing either does not, so the
    /// fail-closed charge still applies to the dimension it lacked.
    /// </summary>
    public bool Observe(string output, TimeSpan sentAt)
    {
        var measured = Observe(output);
        if (measured) Raise(ref _lastMeasuredTicks, sentAt.Ticks);
        return measured;
    }

    /// <summary>
    /// Parses <c>cat cpu.stat memory.current memory.peak</c>: <c>usage_usec N</c> from cpu.stat, and
    /// bare numbers from the memory files, the largest of which is the peak. A partial read (an
    /// older kernel without <c>memory.peak</c>) still counts what it holds; anything else is ignored.
    /// </summary>
    public bool Observe(string output)
    {
        var cpuRead = false;
        var memoryRead = false;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("usage_usec ", StringComparison.Ordinal))
            {
                if (long.TryParse(line.AsSpan("usage_usec ".Length), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var usec))
                {
                    Raise(ref _cpuMicroseconds, usec);
                    cpuRead = true;
                }
            }
            else if (long.TryParse(line, System.Globalization.NumberStyles.None,
                         System.Globalization.CultureInfo.InvariantCulture, out var bytes))
            {
                Raise(ref _peakMemoryBytes, bytes);
                memoryRead = true;
            }
        }

        return cpuRead && memoryRead;
    }

    private static void Raise(ref long field, long value)
    {
        var current = Interlocked.Read(ref field);
        while (value > current)
        {
            var seen = Interlocked.CompareExchange(ref field, value, current);
            if (seen == current) return;
            current = seen;
        }
    }
}

public sealed class DockerSandboxRuntimeReconciler(
    DockerSandboxExecutionOptions options,
    ISandboxCommandRunner commands) : ISandboxRuntimeReconciler
{
    public async Task<SandboxRuntimeReconciliationState> ProbeAsync(
        Storage.SandboxAdmissionLedgerEntry admission,
        CancellationToken cancellationToken)
    {
        var filter = $"label={DockerSandboxExecutionProvider.AdmissionLabel}={admission.AdmissionId}";
        var list = await commands.RunAsync(
            options.DockerExecutable,
            ["ps", "--all", "--filter", filter, "--format", "{{.ID}}|{{.State}}"],
            cancellationToken);
        if (list.ExitCode != 0) return SandboxRuntimeReconciliationState.Unknown;
        var rows = list.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (rows.Length == 0) return SandboxRuntimeReconciliationState.Detached;
        if (rows.Length != 1) return SandboxRuntimeReconciliationState.Unknown;
        var parts = rows[0].Split('|', 2);
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]))
            return SandboxRuntimeReconciliationState.Unknown;
        if (parts[1].Trim().Equals("running", StringComparison.OrdinalIgnoreCase))
            return SandboxRuntimeReconciliationState.Running;

        var remove = await commands.RunAsync(
            options.DockerExecutable, ["rm", "--force", "--volumes", parts[0].Trim()], cancellationToken);
        if (remove.ExitCode != 0) return SandboxRuntimeReconciliationState.Unknown;
        var verify = await commands.RunAsync(
            options.DockerExecutable, ["inspect", parts[0].Trim()], cancellationToken);
        return DockerSandboxExecutionProvider.IsContainerAbsent(verify)
            ? SandboxRuntimeReconciliationState.Detached
            : SandboxRuntimeReconciliationState.Unknown;
    }
}
