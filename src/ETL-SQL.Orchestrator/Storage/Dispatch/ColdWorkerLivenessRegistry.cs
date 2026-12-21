using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

internal sealed record ColdWorkerLivenessRecord(
    string AttemptId,
    string NodeIncarnation,
    string RunDirectory,
    int ProcessId,
    long ProcessStartTimeUtcTicks,
    string ExecutablePath,
    long? LinuxStartTicks = null,
    string? LinuxBootId = null,
    string? HostIdentity = null,
    string? ContainerIdentity = null)
{
    /// <summary>
    /// Captures a stable process identity from a live <see cref="Process"/>. Records host and
    /// container identities so entries from another machine or container fail closed as alive,
    /// and on Linux captures kernel start ticks (field 22 of <c>/proc/&lt;pid&gt;/stat</c>) and
    /// <c>/proc/sys/kernel/random/boot_id</c> to avoid clock-granularity drift across readers.
    /// </summary>
    internal static ColdWorkerLivenessRecord FromProcess(
        string attemptId,
        string nodeIncarnation,
        string runDirectory,
        Process process,
        string executablePath)
    {
        ArgumentNullException.ThrowIfNull(process);
        var startTicks = process.StartTime.ToUniversalTime().Ticks;
        long? linuxTicks = null;
        string? linuxBootId = null;
        if (OperatingSystem.IsLinux())
        {
            linuxTicks = ColdWorkerLivenessRegistry.TryReadLinuxStartTicks(process.Id);
            linuxBootId = ColdWorkerLivenessRegistry.TryReadLinuxBootId();
        }
        return new ColdWorkerLivenessRecord(
            attemptId, nodeIncarnation, runDirectory, process.Id, startTicks, executablePath,
            linuxTicks, linuxBootId,
            ColdWorkerLivenessRegistry.GetCurrentHostIdentity(),
            ColdWorkerLivenessRegistry.GetCurrentContainerIdentity());
    }
}

internal sealed record ColdWorkerLivenessInspection(
    string FileName,
    ColdWorkerLivenessRecord? Record,
    bool IsLiveOrIndeterminate,
    bool IsConfirmedLocalLive,
    string Reason);

/// <summary>
/// Durable on-disk registry of cold-worker child processes owned by this host under a single
/// run root. Records are written atomically before the first assignment byte is sent and removed
/// only after both process exit and diagnostics stream termination are confirmed.
/// Any unreadable, corrupted, linked, or inconclusive record fails closed by reporting a live worker.
/// </summary>
internal sealed class ColdWorkerLivenessRegistry
{
    internal const string RegistryDirectoryName = ".live-workers";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly string ProcessEphemeralContainerId = $"ephemeral:{Guid.NewGuid():N}";

    private readonly string _runRoot;
    private readonly string _registryDirectory;

    internal ColdWorkerLivenessRegistry(string runRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runRoot);
        if (!Path.IsPathFullyQualified(runRoot))
            throw new ArgumentException("Run root must be fully qualified.", nameof(runRoot));
        _runRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runRoot));
        _registryDirectory = Path.Combine(_runRoot, RegistryDirectoryName);
    }

    internal string RegistryDirectory => _registryDirectory;

    internal string GetRecordPath(string attemptId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);
        if (attemptId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || attemptId.Contains('/') || attemptId.Contains('\\') || attemptId.Contains(".."))
        {
            throw new ArgumentException("Attempt ID contains invalid path characters.", nameof(attemptId));
        }
        return Path.Combine(_registryDirectory, $"{attemptId}.json");
    }

    /// <summary>
    /// Durably persists the worker process identity before the parent sends the first assignment byte.
    /// Throws on any I/O, symlink, or validation failure so launch is refused fail-closed.
    /// </summary>
    internal void RecordBeforeLaunch(ColdWorkerLivenessRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.AttemptId)
            || string.IsNullOrWhiteSpace(record.NodeIncarnation)
            || string.IsNullOrWhiteSpace(record.RunDirectory)
            || string.IsNullOrWhiteSpace(record.ExecutablePath)
            || record.ProcessId <= 0
            || record.ProcessStartTimeUtcTicks <= 0)
        {
            throw new ArgumentException("Worker liveness record is incomplete or invalid.", nameof(record));
        }

        EnsureSafeDirectory();
        var finalPath = GetRecordPath(record.AttemptId);
        RejectIfReparsePoint(finalPath, "Worker liveness record");

        var tmpPath = finalPath + $".{Guid.NewGuid():N}.tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        try
        {
            using (var stream = new FileStream(
                tmpPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmpPath, finalPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Removes a worker liveness record after confirmed process exit and diagnostics termination.
    /// </summary>
    internal void RemoveAfterRetirement(string attemptId)
    {
        var path = GetRecordPath(attemptId);
        if (File.Exists(path))
        {
            RejectIfReparsePoint(path, "Worker liveness record");
            File.Delete(path);
        }
    }

    /// <summary>
    /// Inspects ALL persisted records under this run root regardless of recorded node incarnation
    /// so a live worker started under an earlier identity on the same folders always blocks startup.
    /// Returns <c>true</c> (fail-closed) on any live matching process, corrupt/temp entry, or I/O error.
    /// Does not kill processes or retire store producers.
    /// </summary>
    internal Task<bool> HasLiveWorkerOnNodeAsync(
        string nodeIncarnation,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeIncarnation);
        return HasAnyLiveWorkerAsync(ct);
    }

    internal Task<bool> HasAnyLiveWorkerAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!Directory.Exists(_registryDirectory))
            return Task.FromResult(false);

        try
        {
            RejectIfReparsePoint(_runRoot, "Run root");
            RejectIfReparsePoint(_registryDirectory, "Worker liveness registry directory");

            foreach (var file in Directory.EnumerateFiles(_registryDirectory))
            {
                ct.ThrowIfCancellationRequested();
                RejectIfReparsePoint(file, "Worker liveness entry");

                if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(true);

                ColdWorkerLivenessRecord? record;
                try
                {
                    var bytes = File.ReadAllBytes(file);
                    record = JsonSerializer.Deserialize<ColdWorkerLivenessRecord>(bytes, JsonOptions);
                }
                catch
                {
                    return Task.FromResult(true);
                }

                if (record is null
                    || string.IsNullOrWhiteSpace(record.AttemptId)
                    || string.IsNullOrWhiteSpace(record.NodeIncarnation)
                    || record.ProcessId <= 0
                    || record.ProcessStartTimeUtcTicks <= 0)
                {
                    return Task.FromResult(true);
                }

                if (IsRecordedProcessAlive(record))
                    return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return Task.FromResult(true);
        }
    }

    internal static long? TryReadLinuxStartTicks(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var closeParen = stat.LastIndexOf(')');
            if (closeParen < 0 || closeParen + 2 >= stat.Length)
                return null;
            var fields = stat[(closeParen + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // Field 22 in /proc/<pid>/stat is index 19 after comm (field 2).
            if (fields.Length <= 19)
                return null;
            return long.TryParse(fields[19], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
                ? ticks
                : null;
        }
        catch
        {
            return null;
        }
    }

    internal static string? TryReadLinuxBootId()
    {
        try
        {
            var text = File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    internal static string GetCurrentHostIdentity()
    {
        var machine = string.IsNullOrWhiteSpace(Environment.MachineName) ? "unknown-host" : Environment.MachineName.Trim();
        try
        {
            if (OperatingSystem.IsLinux())
            {
                foreach (var path in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id", "/proc/sys/kernel/random/boot_id" })
                {
                    if (!File.Exists(path)) continue;
                    var text = File.ReadAllText(path).Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                        return $"{machine}:{text}";
                }
            }
            else if (OperatingSystem.IsWindows())
            {
                var guid = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", null) as string;
                if (!string.IsNullOrWhiteSpace(guid))
                    return $"{machine}:{guid.Trim()}";
            }
        }
        catch
        {
            // Fall back to machine name when platform machine ID cannot be read.
        }
        return machine;
    }

    internal IReadOnlyList<ColdWorkerLivenessInspection> InspectAllRecords()
    {
        if (!Directory.Exists(_registryDirectory))
            return [];

        RejectIfReparsePoint(_runRoot, "Run root");
        RejectIfReparsePoint(_registryDirectory, "Worker liveness registry directory");

        var currentHost = GetCurrentHostIdentity();
        var currentContainer = GetCurrentContainerIdentity();
        var results = new List<ColdWorkerLivenessInspection>();

        foreach (var file in Directory.EnumerateFiles(_registryDirectory).OrderBy(p => p, StringComparer.Ordinal))
        {
            var fileName = Path.GetFileName(file);
            try
            {
                RejectIfReparsePoint(file, "Worker liveness entry");
            }
            catch
            {
                results.Add(new ColdWorkerLivenessInspection(fileName, null, true, false, "linked-entry"));
                continue;
            }

            if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new ColdWorkerLivenessInspection(fileName, null, true, false, "non-json-entry"));
                continue;
            }

            ColdWorkerLivenessRecord? record;
            try
            {
                record = JsonSerializer.Deserialize<ColdWorkerLivenessRecord>(File.ReadAllBytes(file), JsonOptions);
            }
            catch
            {
                results.Add(new ColdWorkerLivenessInspection(fileName, null, true, false, "corrupt-json"));
                continue;
            }

            if (record is null
                || string.IsNullOrWhiteSpace(record.AttemptId)
                || string.IsNullOrWhiteSpace(record.NodeIncarnation)
                || record.ProcessId <= 0
                || record.ProcessStartTimeUtcTicks <= 0)
            {
                results.Add(new ColdWorkerLivenessInspection(fileName, record, true, false, "incomplete-record"));
                continue;
            }

            if (string.IsNullOrWhiteSpace(record.HostIdentity) || string.IsNullOrWhiteSpace(record.ContainerIdentity))
            {
                results.Add(new ColdWorkerLivenessInspection(fileName, record, true, false, "missing-host-or-container-identity"));
                continue;
            }

            if (!string.Equals(record.HostIdentity, currentHost, StringComparison.Ordinal))
            {
                results.Add(new ColdWorkerLivenessInspection(fileName, record, true, false, "foreign-host"));
                continue;
            }

            if (!string.Equals(record.ContainerIdentity, currentContainer, StringComparison.Ordinal))
            {
                results.Add(new ColdWorkerLivenessInspection(fileName, record, true, false, "foreign-container"));
                continue;
            }

            var alive = IsLocalRecordedProcessAlive(record);
            results.Add(new ColdWorkerLivenessInspection(
                fileName, record, alive, alive, alive ? "local-live-or-indeterminate" : "local-exited"));
        }

        return results;
    }

    /// <summary>
    /// Removes a specific liveness record file during an audited operator clear. Validates that the
    /// name is a plain file name directly inside <see cref="RegistryDirectoryName"/> and not a link.
    /// </summary>
    internal void RemoveRecordFileByOperator(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..")
            || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new ArgumentException("Liveness record file name is invalid.", nameof(fileName));
        }

        RejectIfReparsePoint(_runRoot, "Run root");
        RejectIfReparsePoint(_registryDirectory, "Worker liveness registry directory");
        var path = Path.Combine(_registryDirectory, fileName);
        if (!File.Exists(path))
            return;
        RejectIfReparsePoint(path, "Worker liveness record");
        File.Delete(path);
    }

    internal static string? TryReadSymlinkTarget(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }

    internal static string ComputeLinuxContainerIdentity(
        bool hasContainerMarker,
        string? pidNsTarget,
        string? mntNsTarget,
        long? pid1StartTicks,
        string? mountInfo,
        string? cgroup,
        string machineName)
    {
        var isContainer = hasContainerMarker
            || (!string.IsNullOrWhiteSpace(mountInfo)
                && (mountInfo.Contains("/docker/containers/", StringComparison.OrdinalIgnoreCase)
                    || mountInfo.Contains("/containerd/", StringComparison.OrdinalIgnoreCase)
                    || mountInfo.Contains("/kubepods/", StringComparison.OrdinalIgnoreCase)))
            || (!string.IsNullOrWhiteSpace(cgroup)
                && (cgroup.Contains("docker", StringComparison.OrdinalIgnoreCase)
                    || cgroup.Contains("containerd", StringComparison.OrdinalIgnoreCase)
                    || cgroup.Contains("kubepods", StringComparison.OrdinalIgnoreCase)));

        if (string.IsNullOrWhiteSpace(pidNsTarget))
            return ProcessEphemeralContainerId;

        var payload = string.Join('\n',
            isContainer ? "container" : "host",
            machineName,
            pidNsTarget.Trim(),
            mntNsTarget?.Trim() ?? string.Empty,
            pid1StartTicks?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            cgroup?.Trim() ?? string.Empty);
        var kind = isContainer ? "container" : "host";
        return $"{kind}:{ShortStableHash(payload)}";
    }

    internal static string GetCurrentContainerIdentity()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var hasMarker = File.Exists("/.dockerenv") || File.Exists("/run/.containerenv");
                var pidNs = TryReadSymlinkTarget("/proc/self/ns/pid");
                var mntNs = TryReadSymlinkTarget("/proc/self/ns/mnt");
                var pid1Ticks = TryReadLinuxStartTicks(1);
                var mountInfo = TryReadText("/proc/self/mountinfo");
                var cgroup = TryReadText("/proc/self/cgroup");
                return ComputeLinuxContainerIdentity(
                    hasMarker, pidNs, mntNs, pid1Ticks, mountInfo, cgroup, Environment.MachineName);
            }

            var containerEnv = Environment.GetEnvironmentVariable("CONTAINER_ID")
                ?? Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST");
            if (!string.IsNullOrWhiteSpace(containerEnv))
                return $"container:{ShortStableHash($"{Environment.MachineName}\n{containerEnv.Trim()}")}";
        }
        catch
        {
            return ProcessEphemeralContainerId;
        }
        return "host";
    }

    private static string ShortStableHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    private static bool IsRecordedProcessAlive(ColdWorkerLivenessRecord record)
    {
        // Fail closed when host or container identity is missing or differs: a local PID lookup
        // cannot prove that a worker recorded on another machine or container has exited.
        if (string.IsNullOrWhiteSpace(record.HostIdentity)
            || string.IsNullOrWhiteSpace(record.ContainerIdentity)
            || !string.Equals(record.HostIdentity, GetCurrentHostIdentity(), StringComparison.Ordinal)
            || !string.Equals(record.ContainerIdentity, GetCurrentContainerIdentity(), StringComparison.Ordinal))
        {
            return true;
        }

        return IsLocalRecordedProcessAlive(record);
    }

    private static bool IsLocalRecordedProcessAlive(ColdWorkerLivenessRecord record)
    {
        Process? proc = null;
        try
        {
            proc = Process.GetProcessById(record.ProcessId);
            if (proc.HasExited)
                return false;

            if (OperatingSystem.IsLinux())
            {
                // On Linux, compare kernel boot ID and exact start ticks when captured; if either
                // is missing or unreadable, fail closed as alive rather than risking a false negative.
                var currentBootId = TryReadLinuxBootId();
                var currentStartTicks = TryReadLinuxStartTicks(record.ProcessId);
                if (record.LinuxStartTicks is { } expectedTicks && !string.IsNullOrWhiteSpace(record.LinuxBootId))
                {
                    if (currentBootId is null || currentStartTicks is null)
                        return true;
                    return string.Equals(currentBootId, record.LinuxBootId, StringComparison.Ordinal)
                        && currentStartTicks.Value == expectedTicks;
                }
                return true;
            }

            var observedStartTicks = proc.StartTime.ToUniversalTime().Ticks;
            var diffTicks = Math.Abs(observedStartTicks - record.ProcessStartTimeUtcTicks);
            return diffTicks <= TimeSpan.TicksPerMillisecond;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch
        {
            return true;
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private void EnsureSafeDirectory()
    {
        RejectIfReparsePoint(_runRoot, "Run root");
        Directory.CreateDirectory(_registryDirectory);
        RejectIfReparsePoint(_registryDirectory, "Worker liveness registry directory");

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                _registryDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void RejectIfReparsePoint(string path, string label)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"{label} must not be a link or reparse point.");
        }
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException($"{label} must not be a symlink.");
    }
}
