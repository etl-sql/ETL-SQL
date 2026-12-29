using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>The external activation record a node must hold before any final authorizing transition.</summary>
    internal sealed record NodeActivationRecord(string ActivationId, long Generation, string StoreIdentity, long IssuedAtUs);

    internal enum NodeFileState
    {
        Valid,
        Missing,
        Corrupt,
        OtherGeneration,
    }

    internal readonly record struct NodeFileRead<T>(NodeFileState State, T? Value);

    /// <summary>
    /// Node-local authority files, kept outside the store's restore boundary.
    /// <list type="bullet">
    /// <item><c>dispatch-activation.json</c>: written only by the administrative activation; a missing,
    /// unreadable or tampered record fails closed.</item>
    /// <item><c>dispatch-mark.json</c>: the highest <c>authority_seq</c> this node has acknowledged in the
    /// current activation generation. Updates take a node-local lock, merge by maximum, and are written
    /// to a temporary file that is flushed to disk before it replaces the previous mark.</item>
    /// </list>
    /// Each file carries a SHA-256 over its canonical payload, so a torn or edited file reads as corrupt.
    /// Every read and write of either file takes the same node-local lock: a reader never opens a
    /// file while a writer is replacing it, which on Windows is a sharing violation rather than a stale read.
    /// </summary>
    internal sealed class NodeAuthorityStore
    {
        public const string ActivationFileName = "dispatch-activation.json";
        public const string MarkFileName = "dispatch-mark.json";
        private const string LockFileName = "dispatch-mark.lock";

        private static readonly SemaphoreSlim[] ProcessLocks = CreateProcessLocks();
        private readonly string _directory;
        private readonly TimeSpan _lockTimeout;

        public NodeAuthorityStore(string directory, TimeSpan? lockTimeout = null)
        {
            _directory = Path.GetFullPath(directory);
            _lockTimeout = lockTimeout ?? TimeSpan.FromSeconds(10);
        }

        public string Directory => _directory;

        // ---- activation record --------------------------------------------------------------------

        public NodeFileRead<NodeActivationRecord> ReadActivation()
        {
            // A node that was never provisioned has nothing to read; do not create its directory to say so.
            if (!System.IO.Directory.Exists(_directory)) return new(NodeFileState.Missing, null);
            using var _ = AcquireLock();
            return ReadActivationUnlocked();
        }

        private NodeFileRead<NodeActivationRecord> ReadActivationUnlocked()
        {
            var payload = ReadVerifiedPayload(Path.Combine(_directory, ActivationFileName), out var state);
            if (payload is null) return new(state, null);
            try
            {
                var root = payload.Value;
                var record = new NodeActivationRecord(
                    root.GetProperty("activation_id").GetString() ?? throw new FormatException(),
                    root.GetProperty("generation").GetInt64(),
                    root.GetProperty("store_identity").GetString() ?? throw new FormatException(),
                    root.GetProperty("issued_at_us").GetInt64());
                if (record.ActivationId.Length == 0 || record.StoreIdentity.Length == 0 || record.Generation <= 0)
                    return new(NodeFileState.Corrupt, null);
                return new(NodeFileState.Valid, record);
            }
            catch (Exception ex) when (ex is FormatException or KeyNotFoundException or InvalidOperationException)
            {
                return new(NodeFileState.Corrupt, null);
            }
        }

        /// <summary>Administrative provisioning only.</summary>
        public void WriteActivation(NodeActivationRecord record)
        {
            using var _ = AcquireLock();
            WriteActivationUnlocked(record);
        }

        private void WriteActivationUnlocked(NodeActivationRecord record)
        {
            System.IO.Directory.CreateDirectory(_directory);
            var payload = Canonical(w =>
            {
                w.WriteString("activation_id", record.ActivationId);
                w.WriteNumber("generation", record.Generation);
                w.WriteString("store_identity", record.StoreIdentity);
                w.WriteNumber("issued_at_us", record.IssuedAtUs);
            });
            WriteDurably(Path.Combine(_directory, ActivationFileName), payload);
        }

        /// <summary>
        /// Administrative activation: under the node lock, writes the activation record and resets
        /// the mark, unless the node already holds a record of the same or a newer generation. Two concurrent
        /// activations therefore cannot leave a node on the older one. Returns false when nothing was written.
        /// </summary>
        public bool ProvisionIfNewer(NodeActivationRecord record, long seq)
        {
            using var _ = AcquireLock();
            var current = ReadActivationUnlocked();
            if (current.State == NodeFileState.Valid && current.Value!.Generation >= record.Generation) return false;
            WriteActivationUnlocked(record);
            WriteMarkUnlocked(record.ActivationId, record.Generation, seq);
            return true;
        }

        /// <summary>Fencing deletes the activation record, so the node refuses until reactivated.</summary>
        public void DeleteActivation()
        {
            using var _ = AcquireLock();
            var path = Path.Combine(_directory, ActivationFileName);
            if (File.Exists(path)) File.Delete(path);
        }

        // ---- high-water mark ----------------------------------------------------------------------

        public NodeFileRead<long> ReadMark(string activationId, long generation)
        {
            // A node that was never provisioned has nothing to read; do not create its directory to say so.
            if (!System.IO.Directory.Exists(_directory)) return new(NodeFileState.Missing, 0);
            using var _ = AcquireLock();
            return ReadMarkUnlocked(activationId, generation);
        }

        private NodeFileRead<long> ReadMarkUnlocked(string activationId, long generation)
        {
            var payload = ReadVerifiedPayload(Path.Combine(_directory, MarkFileName), out var state);
            if (payload is null) return new(state, 0);
            try
            {
                var root = payload.Value;
                var markActivation = root.GetProperty("activation_id").GetString();
                var markGeneration = root.GetProperty("generation").GetInt64();
                var seq = root.GetProperty("seq").GetInt64();
                if (seq < 0) return new(NodeFileState.Corrupt, 0);
                if (!string.Equals(markActivation, activationId, StringComparison.Ordinal) || markGeneration != generation)
                    return new(NodeFileState.OtherGeneration, 0);
                return new(NodeFileState.Valid, seq);
            }
            catch (Exception ex) when (ex is FormatException or KeyNotFoundException or InvalidOperationException)
            {
                return new(NodeFileState.Corrupt, 0);
            }
        }

        /// <summary>Administrative reset at activation: the mark starts at the store's sequence for the new generation.</summary>
        public void ResetMark(string activationId, long generation, long seq)
        {
            using var _ = AcquireLock();
            WriteMarkUnlocked(activationId, generation, seq);
        }

        /// <summary>
        /// Raises the mark to at least <paramref name="seq"/>. Never lowers it: concurrent acknowledgements
        /// that arrive out of order merge by maximum under the node-local lock. Throws when the existing
        /// mark is missing, corrupt or from another generation, so the caller withholds the grant.
        /// </summary>
        public long AdvanceMark(string activationId, long generation, long seq)
        {
            using var _ = AcquireLock();
            var current = ReadMarkUnlocked(activationId, generation);
            if (current.State != NodeFileState.Valid)
                throw new IOException($"Node high-water mark is {current.State}; the node must be reprovisioned.");
            var next = Math.Max(current.Value, seq);
            if (next != current.Value) WriteMarkUnlocked(activationId, generation, next);
            return next;
        }

        private void WriteMarkUnlocked(string activationId, long generation, long seq)
        {
            System.IO.Directory.CreateDirectory(_directory);
            var payload = Canonical(w =>
            {
                w.WriteString("activation_id", activationId);
                w.WriteNumber("generation", generation);
                w.WriteNumber("seq", seq);
            });
            WriteDurably(Path.Combine(_directory, MarkFileName), payload);
        }

        private IDisposable AcquireLock()
        {
            System.IO.Directory.CreateDirectory(_directory);
            var processLock = ProcessLocks[(StringComparer.OrdinalIgnoreCase.GetHashCode(_directory) & int.MaxValue) % ProcessLocks.Length];
            if (!processLock.Wait(_lockTimeout))
                throw new IOException("Timed out waiting for the node high-water mark lock.");
            var deadline = DateTime.UtcNow + _lockTimeout;
            while (true)
            {
                try
                {
                    // FileShare.None makes the lock exclusive across processes on the same node.
                    var stream = new FileStream(Path.Combine(_directory, LockFileName), FileMode.OpenOrCreate,
                        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                    return new LockHandle(stream, processLock);
                }
                catch (IOException) when (DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(5);
                }
                catch
                {
                    processLock.Release();
                    throw;
                }
            }
        }

        private sealed class LockHandle : IDisposable
        {
            private readonly FileStream _stream;
            private readonly SemaphoreSlim _processLock;

            public LockHandle(FileStream stream, SemaphoreSlim processLock)
            {
                _stream = stream;
                _processLock = processLock;
            }

            public void Dispose()
            {
                _stream.Dispose();
                _processLock.Release();
            }
        }

        private static SemaphoreSlim[] CreateProcessLocks()
        {
            var locks = new SemaphoreSlim[16];
            for (var i = 0; i < locks.Length; i++) locks[i] = new SemaphoreSlim(1, 1);
            return locks;
        }

        // ---- file format --------------------------------------------------------------------------

        private static byte[] Canonical(Action<Utf8JsonWriter> writePayload)
        {
            using var payloadBuffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(payloadBuffer))
            {
                writer.WriteStartObject();
                writePayload(writer);
                writer.WriteEndObject();
            }

            var payloadBytes = payloadBuffer.ToArray();
            var digest = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
            using var fileBuffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(fileBuffer))
            {
                writer.WriteStartObject();
                writer.WriteString("payload", Convert.ToBase64String(payloadBytes));
                writer.WriteString("sha256", digest);
                writer.WriteEndObject();
            }

            return fileBuffer.ToArray();
        }

        private static JsonElement? ReadVerifiedPayload(string path, out NodeFileState state)
        {
            byte[] bytes;
            try
            {
                using var stream = OpenForRead(path);
                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                state = NodeFileState.Missing;
                return null;
            }

            try
            {
                using var file = JsonDocument.Parse(bytes);
                var payloadBytes = Convert.FromBase64String(file.RootElement.GetProperty("payload").GetString() ?? string.Empty);
                var expected = file.RootElement.GetProperty("sha256").GetString();
                var actual = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
                if (!string.Equals(expected, actual, StringComparison.Ordinal))
                {
                    state = NodeFileState.Corrupt;
                    return null;
                }

                using var payload = JsonDocument.Parse(payloadBytes);
                state = NodeFileState.Valid;
                return payload.RootElement.Clone();
            }
            catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
            {
                state = NodeFileState.Corrupt;
                return null;
            }
        }

        /// <summary>
        /// RG09: readers read without the lock, so they share write and delete access. A replace by the writer
        /// then never fails because a read is open (Windows denies replacing a file opened without delete sharing).
        /// </summary>
        internal static FileStream OpenForRead(string path) =>
            new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None);

        /// <summary>Observes each denied replace before it is retried. Tests only; null otherwise.</summary>
        internal static Action? ReplaceDenied;

        /// <summary>How long the writer keeps retrying a replace that a transient open handle denies.</summary>
        private static readonly TimeSpan ReplaceDeadline = TimeSpan.FromSeconds(2);

        private static void WriteDurably(string path, byte[] bytes)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                ReplaceWithRetry(temp, path);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        /// <summary>
        /// Replaces <paramref name="path"/> under the caller's lock. A handle opened by another process (an
        /// antivirus or indexer scan, or a reader of an older build) can deny the replace for a moment, so the
        /// writer retries until <see cref="ReplaceDeadline"/>, then fails. The target is never left partly written.
        /// </summary>
        private static void ReplaceWithRetry(string temp, string path)
        {
            var deadline = DateTime.UtcNow + ReplaceDeadline;
            for (var delayMs = 1; ; delayMs = Math.Min(delayMs * 2, 50))
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                                           && ex is not FileNotFoundException and not DirectoryNotFoundException
                                           && DateTime.UtcNow < deadline)
                {
                    ReplaceDenied?.Invoke();
                    Thread.Sleep(delayMs);
                }
            }
        }
    }
}
