using System;
using System.IO;
using System.Text;

namespace ETL_SQL.Core.Governance.WorkerProtocol;

/// <summary>The workspace policy a protocol worker admitted, or none.</summary>
/// <param name="Path">The policy file in the run directory, or null when the run has none.</param>
/// <param name="Policy">The validated policy, or null when the run has none.</param>
public sealed record WorkspacePolicyAdmission(string? Path, WorkspacePolicyDocument? Policy)
{
    public static WorkspacePolicyAdmission None { get; } = new(null, null);

    /// <summary>SHA-256 of the exact bytes read and parsed; null when no workspace policy exists (governed absence).</summary>
    public string? Sha256 { get; init; }

    /// <summary>Length of those bytes; null when no workspace policy exists.</summary>
    public long? Length { get; init; }
}

/// <summary>
/// What a protocol worker reads from its run directory before <c>accepted</c>. The run directory is the directory the parent staged the script in; the
/// worker reads only files directly inside it, each once, from one handle, with a bound.
/// </summary>
public static class WorkerRunDirectory
{
    /// <summary>Largest workspace policy file a worker reads.</summary>
    public const int WorkspacePolicyMaximumBytes = 1024 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Reads a staged file exactly once from one handle. It must be the run directory's own regular
    /// file: opened inside its directory without following a link and without blocking, with exactly
    /// one link (<see cref="WorkerStagedFile"/>), at most <paramref name="maximumBytes"/> long, or
    /// exactly <paramref name="exactLength"/> long when given. Throws <see cref="IOException"/> for
    /// any file that does not qualify, so callers map every failure to one fixed rejection code.
    /// With <paramref name="consume"/> the file is removed, whatever its content.
    /// </summary>
    public static byte[] ReadOnce(string path, long maximumBytes, long? exactLength = null, bool consume = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var handle = WorkerStagedFile.Open(path, consume);

        var length = RandomAccess.GetLength(handle);
        if (length > maximumBytes || (exactLength is { } exact && length != exact))
            throw new IOException("The staged file has an unexpected length.");

        var bytes = new byte[length];
        var total = 0;
        while (total < bytes.Length)
        {
            var read = RandomAccess.Read(handle, bytes.AsSpan(total), total);
            if (read == 0) throw new IOException("The staged file ended early.");
            total += read;
        }
        // Nothing beyond the length read: the file did not grow while it was read.
        if (RandomAccess.Read(handle, new byte[1], total) != 0)
            throw new IOException("The staged file grew while it was read.");
        return bytes;
    }

    /// <summary>
    /// Admits the run's workspace policy (contract): only <c>etlsql-policy.json</c> directly inside the
    /// run directory is read, once, with a bound, and validated; its content never reaches a
    /// diagnostic. A policy file in any directory above the run directory refuses the assignment:
    /// silently ignoring it could drop a restriction, and reading it would cross the run directory.
    /// Throws <see cref="WorkerProtocolException"/> (<see cref="WorkerRejectionCode.WorkspacePolicy"/>).
    /// </summary>
    public static WorkspacePolicyAdmission AdmitWorkspacePolicy(string runDirectory)
    {
        ArgumentNullException.ThrowIfNull(runDirectory);
        try
        {
            for (var above = Directory.GetParent(Path.TrimEndingDirectorySeparator(runDirectory)); above is not null; above = above.Parent)
            {
                // Presence only: nothing above the run directory is opened or read.
                if (EntryExists(Path.Combine(above.FullName, WorkspacePolicyLoader.FileName)))
                    throw new WorkerProtocolException(WorkerRejectionCode.WorkspacePolicy);
            }

            var path = Path.Combine(runDirectory, WorkspacePolicyLoader.FileName);
            if (!EntryExists(path)) return WorkspacePolicyAdmission.None;

            // One read: the bytes hashed for the execution binding are the bytes parsed.
            var bytes = ReadOnce(path, WorkspacePolicyMaximumBytes);
            var text = StrictUtf8.GetString(bytes);
            if (text.Length > 0 && text[0] == '﻿') text = text[1..];
            var loaded = WorkspacePolicyLoader.Parse(path, text);
            if (!loaded.IsValid)
                throw new WorkerProtocolException(WorkerRejectionCode.WorkspacePolicy);
            return new WorkspacePolicyAdmission(path, loaded.Policy)
            {
                Sha256 = WorkerExecutionBindings.Sha256(bytes),
                Length = bytes.LongLength,
            };
        }
        catch (Exception ex) when (ex is not WorkerProtocolException and not OutOfMemoryException)
        {
            // Whatever the staged content makes parsing or validation do, the answer is the one fixed,
            // value-free refusal before accepted (AT-C4): no exception text reaches a frame or a log.
            throw new WorkerProtocolException(WorkerRejectionCode.WorkspacePolicy);
        }
    }

    /// <summary>Anything at all at <paramref name="path"/>: a file, a directory or a link (even a dangling one).</summary>
    private static bool EntryExists(string path) =>
        File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;
}
