using System;
using System.Collections.Generic;
using System.IO;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

/// <summary>
/// Exclusive ownership lease over the private cold-worker run root and quarantine root used by
/// audit recovery. Enforces both in-process uniqueness and cross-process OS file-lock exclusivity
/// so two hosts cannot reconcile or remove the same audit directories concurrently.
/// </summary>
internal sealed class AuditRecoveryOwnershipLease : IDisposable
{
    internal const string LockFileName = ".etlsql-audit-owner.lock";

    private static readonly StringComparer RootComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly object Gate = new();
    private static readonly HashSet<string> ActiveRoots = new(RootComparer);

    private readonly string[] _reservedRoots;
    private readonly FileStream[] _streams;
    private bool _disposed;

    private AuditRecoveryOwnershipLease(string[] reservedRoots, FileStream[] streams)
    {
        _reservedRoots = reservedRoots;
        _streams = streams;
    }

    internal static AuditRecoveryOwnershipLease Acquire(string runRoot, string quarantineRoot)
    {
        var ordered = new[]
        {
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(runRoot)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(quarantineRoot)),
        };
        Array.Sort(ordered, RootComparer);

        if (RootComparer.Equals(ordered[0], ordered[1]))
            throw new InvalidOperationException("Audit recovery requires separate private directories.");

        foreach (var root in ordered)
        {
            if (!HasUnlinkedAncestors(root))
                throw new IOException("Audit recovery roots are unavailable or linked.");
        }

        var reserved = new List<string>(2);
        var streams = new List<FileStream>(2);
        try
        {
            lock (Gate)
            {
                foreach (var root in ordered)
                {
                    if (ActiveRoots.Contains(root))
                        throw new InvalidOperationException("Audit recovery roots are already owned by another host instance.");
                }
                foreach (var root in ordered)
                {
                    ActiveRoots.Add(root);
                    reserved.Add(root);
                }
            }

            foreach (var root in ordered)
            {
                var lockPath = Path.Combine(root, LockFileName);
                RejectLinkedLockPath(lockPath);
                try
                {
                    var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    streams.Add(stream);
                }
                catch (IOException ex)
                {
                    throw new IOException("Audit recovery root ownership is already held by another process.", ex);
                }
            }

            return new AuditRecoveryOwnershipLease(reserved.ToArray(), streams.ToArray());
        }
        catch
        {
            foreach (var stream in streams)
                stream.Dispose();
            if (reserved.Count > 0)
            {
                lock (Gate)
                {
                    foreach (var root in reserved)
                        ActiveRoots.Remove(root);
                }
            }
            throw;
        }
    }

    internal static bool HasUnlinkedAncestors(string path)
    {
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
        {
            if (!current.Exists || (current.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                return false;
        }
        return true;
    }

    private static void RejectLinkedLockPath(string lockPath)
    {
        if (Directory.Exists(lockPath))
            throw new IOException("Audit recovery ownership lock path is a directory.");

        var info = new FileInfo(lockPath);
        if (info.LinkTarget is not null)
            throw new IOException("Audit recovery ownership lock path must not be a link.");

        if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Audit recovery ownership lock path must not be a reparse point.");
    }

    internal bool OwnsRoots(string runRoot, string quarantineRoot)
    {
        if (_disposed || string.IsNullOrWhiteSpace(runRoot) || string.IsNullOrWhiteSpace(quarantineRoot))
            return false;
        var ordered = new[]
        {
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(runRoot)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(quarantineRoot)),
        };
        Array.Sort(ordered, RootComparer);
        return _reservedRoots.Length == 2
            && RootComparer.Equals(_reservedRoots[0], ordered[0])
            && RootComparer.Equals(_reservedRoots[1], ordered[1]);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var stream in _streams)
            stream.Dispose();
        lock (Gate)
        {
            foreach (var root in _reservedRoots)
                ActiveRoots.Remove(root);
        }
    }
}
