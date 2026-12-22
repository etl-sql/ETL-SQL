using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance.WorkerProtocol;

namespace ETL_SQL.Orchestrator.Execution;

/// <summary>Observed container state from <c>docker inspect</c>.</summary>
internal enum DockerContainerLivenessState
{
    Unknown = 0,
    Absent = 1,
    Created = 2,
    Running = 3,
    Paused = 4,
    Restarting = 5,
    Exited = 6,
    Dead = 7,
    OomKilled = 8,
}

/// <summary>Parsed snapshot of a Docker container's state after client loss or timeout.</summary>
internal sealed record DockerContainerInspection(
    DockerContainerLivenessState State,
    int? ExitCode,
    bool OomKilled,
    bool Running);

/// <summary>Disposition when the Docker CLI process dies or disconnects during a sandbox run.</summary>
internal enum DockerClientDeathDisposition
{
    /// <summary>Container is still active or paused; host must terminate and prove removal before any retry.</summary>
    StillRunningRequiresTeardown = 1,
    /// <summary>Container exited after writing its acceptance marker; side effects may have occurred.</summary>
    AcceptedThenTerminated = 2,
    /// <summary>Container never started or assignment was never delivered.</summary>
    ExitedBeforeAcceptance = 3,
    /// <summary>Container state or acceptance status could not be determined safely; hold and require operator recovery.</summary>
    IndeterminateHold = 4,
}

/// <summary>Host-side paths for the framed Docker worker acceptance marker and per-run audit spool.</summary>
internal sealed record DockerSandboxOutputPaths(
    string OutputMountRoot,
    string AcceptanceMarkerPath,
    string AuditDirectoryPath,
    string AuditSpoolPath);

/// <summary>Outcome of a framed worker-protocol exchange over a container's stdin/stdout streams.</summary>
internal sealed record DockerWorkerExchangeResult(
    bool Accepted,
    WorkerReportFrame? FinalFrame,
    string? RejectionCode,
    string? FailureReason,
    bool AssignmentWriteUncertain = false);

/// <summary>
/// Dormant foundation for the framed Docker sandbox worker protocol: image protocol-label gating,
/// output-mount confinement for the acceptance marker and per-run audit spool, shared resource-limit
/// and hardening argument construction, container-state client-death classification, and framed
/// handshake exchange.
/// </summary>
internal static class DockerSandboxProtocolV2
{
    internal const string WorkerProtocolLabel = "etl-sql.sandbox.worker-protocol";
    internal const string RequiredWorkerProtocolVersion = "2";
    internal const string AcceptanceMarkerFileName = WorkerProtocolConstants.AcceptanceMarkerFileName;
    internal const string AuditSpoolRelativeDirectory = "audit";
    internal const string AuditSpoolFileName = "spool.db";
    internal const string ContainerOutputMountTarget = "/output";
    internal const string ContainerReadOnlyIdentityMountTarget = "/run/etl-sql/identity";

    /// <summary>Conservative default resource limits applied when a v2 caller omits explicit limits.</summary>
    internal static readonly SandboxResourceLimits DefaultProtocolV2Limits = new()
    {
        MaxDuration = TimeSpan.FromMinutes(10),
        MaxMemoryBytes = 512L * 1024 * 1024,
        MaxScratchBytes = 256L * 1024 * 1024,
        MaxProcesses = 64,
        MaxCpuCores = 1.0,
        MaxConnectorConcurrency = 4,
    };

    internal static void ValidateWorkerProtocolLabel(string? raw)
    {
        if (!string.Equals(raw?.Trim(), RequiredWorkerProtocolVersion, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"The sandbox worker image does not declare required label {WorkerProtocolLabel}={RequiredWorkerProtocolVersion}.");
    }

    internal static async Task InspectWorkerProtocolAsync(
        ISandboxCommandRunner commands,
        string dockerExecutable,
        string image,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentException.ThrowIfNullOrWhiteSpace(dockerExecutable);
        ArgumentException.ThrowIfNullOrWhiteSpace(image);

        var result = await commands.RunAsync(
            dockerExecutable,
            ["image", "inspect", "--format", $"{{{{index .Config.Labels \"{WorkerProtocolLabel}\"}}}}", image],
            cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException("Failed to inspect sandbox worker protocol label.");
        ValidateWorkerProtocolLabel(result.StandardOutput);
    }

    /// <summary>
    /// Appends the shared hardening and resource-limit flags used by both the legacy container
    /// create path and the framed worker-protocol v2 run path.
    /// </summary>
    internal static void AppendHardeningAndResourceLimits(
        List<string> args,
        string runtime,
        string user,
        SandboxResourceLimits limits)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtime);
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();

        args.Add("--runtime");
        args.Add(runtime);
        args.Add("--network");
        args.Add("none");
        args.Add("--read-only");
        args.Add("--user");
        args.Add(user);
        args.Add("--cap-drop");
        args.Add("ALL");
        args.Add("--security-opt");
        args.Add("no-new-privileges");
        args.Add("--pids-limit");
        args.Add(limits.MaxProcesses.ToString(CultureInfo.InvariantCulture));
        args.Add("--cpus");
        args.Add(SandboxCpuBudget.FormatDockerCpus(limits));
        args.Add("--memory");
        args.Add(limits.MaxMemoryBytes.ToString(CultureInfo.InvariantCulture));
        args.Add("--memory-swap");
        args.Add(limits.MaxMemoryBytes.ToString(CultureInfo.InvariantCulture));
        // .NET reads this value as hexadecimal.
        args.Add("--env");
        args.Add("DOTNET_GCHeapHardLimit=0x" + SandboxMemoryBudget.HeapLimitBytes(limits.MaxMemoryBytes)
            .ToString("x", CultureInfo.InvariantCulture));
        args.Add("--tmpfs");
        args.Add($"/workspace/scratch:rw,noexec,nosuid,nodev,size={limits.MaxScratchBytes}");
    }

    internal static DockerSandboxOutputPaths ResolveOutputPaths(string outputMountRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputMountRoot);
        if (!Path.IsPathFullyQualified(outputMountRoot))
            throw new ArgumentException("Output mount root must be fully qualified.", nameof(outputMountRoot));

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputMountRoot));
        if (Path.GetPathRoot(root) == root)
            throw new ArgumentException("Output mount root cannot be a filesystem root.", nameof(outputMountRoot));

        RejectIfReparsePoint(root, "Output mount root");
        var marker = Path.Combine(root, AcceptanceMarkerFileName);
        var auditDir = Path.Combine(root, AuditSpoolRelativeDirectory);
        var spool = Path.Combine(auditDir, AuditSpoolFileName);

        EnsureConfined(root, marker);
        EnsureConfined(root, auditDir);
        EnsureConfined(root, spool);

        RejectIfReparsePoint(marker, "Acceptance marker path");
        RejectIfReparsePoint(auditDir, "Audit spool directory path");
        RejectIfReparsePoint(spool, "Audit spool path");

        return new DockerSandboxOutputPaths(root, marker, auditDir, spool);
    }

    /// <summary>
    /// Host-side read of the container acceptance marker. Re-validates output-mount confinement
    /// and rejects symlinks/reparse points immediately before reading (since the container controls
    /// the writable <c>/output</c> mount).
    /// </summary>
    internal static bool TryReadAcceptanceMarker(string outputMountRoot, out string? content)
    {
        content = null;
        var paths = ResolveOutputPaths(outputMountRoot);
        if (!File.Exists(paths.AcceptanceMarkerPath))
            return false;

        RejectIfReparsePoint(paths.AcceptanceMarkerPath, "Acceptance marker path");
        var info = new FileInfo(paths.AcceptanceMarkerPath);
        if (info.Length > 4096)
            throw new IOException("Acceptance marker exceeds maximum permitted size.");

        using var stream = new FileStream(paths.AcceptanceMarkerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new StreamReader(stream);
        content = reader.ReadToEnd();
        return true;
    }

    /// <summary>
    /// Re-validates the container output mount's audit spool directory and file immediately before
    /// host ingestion, refusing symlinks, reparse points, or escaped paths.
    /// </summary>
    internal static string ValidateOutputSpoolForRead(string outputMountRoot)
    {
        var paths = ResolveOutputPaths(outputMountRoot);
        RejectIfReparsePoint(paths.AuditDirectoryPath, "Audit spool directory path");
        RejectIfReparsePoint(paths.AuditSpoolPath, "Audit spool path");
        return paths.AuditSpoolPath;
    }

    internal static DockerContainerInspection ParseContainerInspection(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new DockerContainerInspection(DockerContainerLivenessState.Unknown, null, false, false);

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 1)
                root = root[0];
            if (root.ValueKind != JsonValueKind.Object)
                return new DockerContainerInspection(DockerContainerLivenessState.Unknown, null, false, false);

            var stateEl = root.TryGetProperty("State", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;

            var running = stateEl.TryGetProperty("Running", out var runProp) && runProp.ValueKind == JsonValueKind.True;
            var oom = stateEl.TryGetProperty("OOMKilled", out var oomProp) && oomProp.ValueKind == JsonValueKind.True;
            int? exitCode = null;
            if (stateEl.TryGetProperty("ExitCode", out var exitProp) && exitProp.ValueKind == JsonValueKind.Number
                && exitProp.TryGetInt32(out var parsedExit))
            {
                exitCode = parsedExit;
            }

            var status = stateEl.TryGetProperty("Status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String
                ? statusProp.GetString()?.Trim().ToLowerInvariant()
                : null;

            var liveness = status switch
            {
                "created" => DockerContainerLivenessState.Created,
                "running" => DockerContainerLivenessState.Running,
                "paused" => DockerContainerLivenessState.Paused,
                "restarting" => DockerContainerLivenessState.Restarting,
                "dead" => DockerContainerLivenessState.Dead,
                "exited" => oom ? DockerContainerLivenessState.OomKilled : DockerContainerLivenessState.Exited,
                _ when running => DockerContainerLivenessState.Running,
                _ => DockerContainerLivenessState.Unknown,
            };

            return new DockerContainerInspection(liveness, exitCode, oom, running);
        }
        catch (JsonException)
        {
            return new DockerContainerInspection(DockerContainerLivenessState.Unknown, null, false, false);
        }
    }

    internal static DockerClientDeathDisposition ClassifyClientDeathOutcome(
        DockerContainerInspection? inspection,
        bool acceptanceMarkerPresent)
    {
        if (inspection is null || inspection.State == DockerContainerLivenessState.Unknown)
            return DockerClientDeathDisposition.IndeterminateHold;

        if (inspection.Running || inspection.State is DockerContainerLivenessState.Running
                or DockerContainerLivenessState.Paused
                or DockerContainerLivenessState.Restarting)
            return DockerClientDeathDisposition.StillRunningRequiresTeardown;

        if (inspection.State is DockerContainerLivenessState.Created)
        {
            return acceptanceMarkerPresent
                ? DockerClientDeathDisposition.AcceptedThenTerminated
                : DockerClientDeathDisposition.ExitedBeforeAcceptance;
        }

        if (inspection.State is DockerContainerLivenessState.Dead
                or DockerContainerLivenessState.Exited
                or DockerContainerLivenessState.OomKilled
                or DockerContainerLivenessState.Absent)
        {
            // A missing marker alone cannot prove an exited or absent container never accepted the
            // assignment; hold for operator reconciliation rather than permitting duplicate execution.
            return acceptanceMarkerPresent
                ? DockerClientDeathDisposition.AcceptedThenTerminated
                : DockerClientDeathDisposition.IndeterminateHold;
        }

        return DockerClientDeathDisposition.IndeterminateHold;
    }

    internal static IReadOnlyList<string> BuildProtocolV2RunArguments(
        string containerName,
        string image,
        string runtime,
        string user,
        string outputMountRoot,
        string? readOnlyIdentityMountRoot,
        WorkerLaunchMarker launchMarker,
        string entrypoint = "etl-sql",
        SandboxResourceLimits? limits = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerName);
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtime);
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        ArgumentException.ThrowIfNullOrWhiteSpace(entrypoint);
        ArgumentNullException.ThrowIfNull(launchMarker);

        var paths = ResolveOutputPaths(outputMountRoot);
        if (paths.OutputMountRoot.Contains(','))
            throw new ArgumentException("Output mount root cannot contain commas.", nameof(outputMountRoot));

        var args = new List<string>
        {
            "run",
            "-i",
            "--rm=false",
            "--name", containerName,
        };
        AppendHardeningAndResourceLimits(args, runtime, user, limits ?? DefaultProtocolV2Limits);

        args.Add("--env");
        args.Add($"{WorkerProtocolConstants.ProtocolMarkerEnvironmentName}={launchMarker.Format()}");
        args.Add("--env");
        args.Add($"{WorkerProtocolConstants.AcceptanceMarkerPathEnvironmentName}={ContainerOutputMountTarget}/{AcceptanceMarkerFileName}");
        args.Add("--mount");
        args.Add($"type=bind,source={paths.OutputMountRoot},target={ContainerOutputMountTarget}");

        if (!string.IsNullOrWhiteSpace(readOnlyIdentityMountRoot))
        {
            var identityRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(readOnlyIdentityMountRoot));
            if (identityRoot.Contains(','))
                throw new ArgumentException("Identity mount root cannot contain commas.", nameof(readOnlyIdentityMountRoot));
            RejectIfReparsePoint(identityRoot, "Identity mount root");
            args.Add("--mount");
            args.Add($"type=bind,source={identityRoot},target={ContainerReadOnlyIdentityMountTarget},readonly");
        }

        args.Add("--entrypoint");
        args.Add(entrypoint);
        args.Add(image);
        args.Add(WorkerProtocolConstants.WorkerCommand);
        return args;
    }

    /// <summary>
    /// Validates protocol-2 assignment binding invariants shared with the process worker transport
    /// and constructs the container run arguments for the framed <c>worker</c> command.
    /// Remains dormant unless <see cref="DockerSandboxExecutionOptions.RequireWorkerProtocolV2"/> is enabled.
    /// </summary>
    internal static IReadOnlyList<string> BuildProtocolV2ContainerArgsForAssignment(
        string containerName,
        string image,
        string runtime,
        string user,
        string outputMountRoot,
        string? readOnlyIdentityMountRoot,
        WorkerLaunchMarker launchMarker,
        WorkerAssignment assignment,
        SandboxResourceLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        if (assignment.AttemptId == Guid.Empty || assignment.AssignmentId == Guid.Empty)
            throw new ArgumentException("Protocol-2 assignment requires non-empty AttemptId and AssignmentId.", nameof(assignment));
        return BuildProtocolV2RunArguments(
            containerName, image, runtime, user, outputMountRoot, readOnlyIdentityMountRoot, launchMarker,
            entrypoint: "etl-sql", limits: limits);
    }

    internal static async Task<DockerWorkerExchangeResult> ExchangeFramesAsync(
        Stream toWorkerStdin,
        Stream fromWorkerStdout,
        WorkerAssignment assignment,
        string expectedBuild,
        TimeSpan startupTimeout,
        TimeSpan resultTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(toWorkerStdin);
        ArgumentNullException.ThrowIfNull(fromWorkerStdout);
        ArgumentNullException.ThrowIfNull(assignment);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedBuild);

        var helloRead = await WorkerFrameCodec.ReadAsync(
            fromWorkerStdout, WorkerProtocolConstants.HelloMaximumBytes, startupTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (helloRead.Status != WorkerFrameReadStatus.Frame || helloRead.Body is null)
            return new DockerWorkerExchangeResult(false, null, null, $"Hello frame unavailable ({helloRead.Status}).");

        WorkerHelloFrame hello;
        try
        {
            hello = WorkerHelloFrame.Parse(helloRead.Body);
        }
        catch (WorkerProtocolException ex)
        {
            return new DockerWorkerExchangeResult(false, null, WorkerProtocolException.Format(ex.Code), "Hello frame invalid.");
        }

        if (hello.Protocol != WorkerProtocolConstants.ProtocolVersion)
            return new DockerWorkerExchangeResult(false, null, null,
                $"Worker protocol mismatch: got {hello.Protocol}, expected {WorkerProtocolConstants.ProtocolVersion}.");

        if (!string.Equals(hello.Build, expectedBuild, StringComparison.Ordinal))
            return new DockerWorkerExchangeResult(false, null, null, "Worker build mismatch.");

        var assignmentBytes = WorkerAssignmentWriter.Serialize(assignment);
        try
        {
            await WorkerFrameCodec.WriteAsync(
                toWorkerStdin, assignmentBytes, WorkerProtocolConstants.AssignmentMaximumBytes, cancellationToken)
                .ConfigureAwait(false);
            toWorkerStdin.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Assignment delivery is uncertain when the worker pipe breaks during send; classify
            // rather than throwing a raw IOException so the caller holds fail-closed.
            return new DockerWorkerExchangeResult(
                false, null, null, "Assignment write failed; delivery uncertain.",
                AssignmentWriteUncertain: true);
        }

        var accepted = false;
        while (true)
        {
            var next = await WorkerFrameCodec.ReadAsync(
                fromWorkerStdout, WorkerProtocolConstants.ResultMaximumBytes, resultTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (next.Status != WorkerFrameReadStatus.Frame || next.Body is null)
            {
                return new DockerWorkerExchangeResult(
                    accepted, null, null,
                    accepted ? $"Result frame unavailable ({next.Status})." : $"Acceptance frame unavailable ({next.Status}).");
            }

            WorkerReportFrame frame;
            try
            {
                frame = WorkerReportFrame.Parse(next.Body);
            }
            catch (WorkerProtocolException ex)
            {
                return new DockerWorkerExchangeResult(accepted, null, WorkerProtocolException.Format(ex.Code), "Worker report frame invalid.");
            }

            if (frame.Kind == WorkerProtocolConstants.KindAccepted)
            {
                if (accepted)
                    return new DockerWorkerExchangeResult(true, null, null, "Duplicate acceptance frame.");
                if (frame.Correlation?.AttemptId != assignment.AttemptId || frame.Correlation?.AssignmentId != assignment.AssignmentId)
                    return new DockerWorkerExchangeResult(false, null, null, "Acceptance correlation mismatch.");
                accepted = true;
                continue;
            }

            if (frame.Kind == WorkerProtocolConstants.KindRejected)
            {
                if (frame.Correlation is { } corr
                    && (corr.AttemptId != assignment.AttemptId || corr.AssignmentId != assignment.AssignmentId))
                {
                    return new DockerWorkerExchangeResult(accepted, null, null, "Rejection correlation mismatch.");
                }
                return new DockerWorkerExchangeResult(accepted, frame, frame.RejectionCode, "Worker rejected assignment.");
            }

            if (frame.Kind == WorkerProtocolConstants.KindResult)
            {
                if (!accepted)
                    return new DockerWorkerExchangeResult(false, frame, null, "Result received before acceptance.");
                if (frame.Correlation?.AttemptId != assignment.AttemptId || frame.Correlation?.AssignmentId != assignment.AssignmentId)
                    return new DockerWorkerExchangeResult(true, frame, null, "Result correlation mismatch.");
                return new DockerWorkerExchangeResult(true, frame, null, null);
            }

            return new DockerWorkerExchangeResult(accepted, null, null, $"Unexpected frame kind '{frame.Kind}'.");
        }
    }

    private static void EnsureConfined(string root, string candidate)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullCandidate = Path.GetFullPath(candidate);
        var rel = Path.GetRelativePath(fullRoot, fullCandidate);
        if (Path.IsPathRooted(rel) || rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Resolved Docker output path escapes the output mount root.");
    }

    private static void RejectIfReparsePoint(string path, string label)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"{label} must not be a link or reparse point.");
        }
        var info = new FileInfo(path);
        if (info.LinkTarget is not null)
            throw new IOException($"{label} must not be a symlink.");
    }
}
