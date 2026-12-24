using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Apache.Arrow;
using Apache.Arrow.Arrays;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Spill;
using ETL_SQL.Data;
using ETL_SQL.Engine.Engines;

namespace ETL_SQL.Engine.Spill;

/// <summary>
/// Implements encrypted, compressed storage for spilling large data sets to disk.
/// This implementation is session-aware and dynamically reacts to changes in
/// SessionId or SessionRoot after initialization.
/// </summary>
public partial class SpillStore : ISpillStore
{
    // COMPAT_BREAK: 0.22 — untyped JSON spills cannot distinguish text from dates or numbers.
    // Saved sessions containing those chunks must be recreated; never guess their scalar types.
    private const string JsonHeader = "ETLSQL-JSON-1";

    private string? _cachedRootPath;
    // Held open while this store owns a disposable temp root; see SpillRootOwnership.
    private IDisposable? _ownerClaim;
    private byte[]? _cachedSessionKey;
    private string? _cachedSessionId;
    private bool _usingTemporaryFallback;
    private volatile bool _cacheInitialized;
    private readonly object _initLock = new();
    private readonly object _spillWriteGate = new();
    private readonly Queue<TaskCompletionSource<bool>> _spillWriteWaiters = new();
    private readonly IExecutionContext _context;
    private bool _disposed;
    private const double HighCpuCompressionThreshold = 0.70;
    private readonly object _cpuSampleLock = new();
    private TimeSpan _lastSampledCpuTime;
    private long _lastCpuSampleTimestamp;
    private double _cachedCpuUtilization;
    private int _activeSpillWrites;
    private int _waitingSpillWrites;
    private int _openSpillWriters;
    private long _adaptiveFastestSelections;
    private long _adaptiveOptimalSelections;
    private long _bytesSinceReserveCheck;

    public bool IsPersistent { get; set; }

    internal CompressionLevel? CompressionLevelOverride { get; set; }
    internal Func<double>? CpuUtilizationProvider { get; set; }
    internal Func<string, long?>? AvailableBytesProvider { get; set; }
    internal CompressionLevel LastResolvedCompressionLevel { get; private set; } = CompressionLevel.Optimal;
    internal long AdaptiveFastestSelections => Volatile.Read(ref _adaptiveFastestSelections);
    internal long AdaptiveOptimalSelections => Volatile.Read(ref _adaptiveOptimalSelections);

    public string RootPath
    {
        get
        {
            EnsureInitialized();
            return _cachedRootPath!;
        }
    }

    public SpillStore(IExecutionContext context)
    {
        _context = context;
    }

    /// <summary>
    /// Ensures that the spill directory and encryption keys are correctly initialized
    /// based on the current context state.
    /// </summary>
    private void EnsureInitialized()
    {
        // If already initialized and context hasn't changed its persistent/session state, skip.
        if (CacheMatchesContext())
        {
            return;
        }

        lock (_initLock)
        {
            if (CacheMatchesContext())
            {
                return;
            }

            // Invalidate fast-path readers while updating root directory and key state.
            _cacheInitialized = false;
            IsPersistent = _context.IsPersistentSession;
            _cachedSessionId = _context.SessionId;

            if (IsPersistent)
            {
                // Stable path in the session directory.
                //
                // SessionRoot is the root that *contains* session directories, not one session's
                // own: every production caller passes a parent (EngineRunner passes
                // sessionManager.SessionRoot; the Orchestrator and DashboardService pass
                // storageAuthority.CheckpointRoot), and both SessionStateManager and
                // SqliteSessionMetadataStore append the session id to it. This did not, so every
                // session's spill files landed together in <root>/spill while
                // SessionStateManager.CleanupSession looked under <root>/<id>/spill and found
                // nothing — concurrent sessions sharing a directory, and spill data surviving the
                // session that produced it.
                _cachedRootPath = _context.StorageCapability?.TryGetGrantRoot(
                    "checkpoint",
                    ETL_SQL.Core.Multitenancy.TenantStorageAccess.Write,
                    out var checkpointRoot) == true
                    ? Path.Combine(checkpointRoot!, "spill")
                    : Path.Combine(SessionDirectory(_context), "spill");

                // Deterministic Key based on MachineKey + SessionId (Centralized)
                _cachedSessionKey = NormalizeAesKey(
                    _context.SessionStateManager.GetSpillKey(_context.SessionId ?? "DEFAULT"),
                    _context.SessionId ?? "DEFAULT");
                _usingTemporaryFallback = false;
            }
            else if (_cachedRootPath == null || IsPersistent != _context.IsPersistentSession)
            {
                // Disposable temp path
                _cachedRootPath = _context.StorageCapability?.TryGetGrantRoot(
                    "scratch",
                    ETL_SQL.Core.Multitenancy.TenantStorageAccess.Write,
                    out var scratchRoot) == true
                    ? scratchRoot
                    : Path.Combine(Path.GetTempPath(), "ETL-SQL-Spill", Guid.NewGuid().ToString("N"));
                _cachedSessionKey = RandomNumberGenerator.GetBytes(32);
                _usingTemporaryFallback = false;
            }

            try
            {
                if (!Directory.Exists(_cachedRootPath))
                {
                    Directory.CreateDirectory(_cachedRootPath!);
                }
            }
            catch (UnauthorizedAccessException ex) when (IsPersistent)
            {
                _context.Logger.Warning("Persistent spill directory is not writable for session {SessionId}: {Message}. Falling back to temporary spill storage.", _context.SessionId, ex.Message);
                IsPersistent = false;
                _usingTemporaryFallback = true;
                _cachedRootPath = Path.Combine(Path.GetTempPath(), "ETL-SQL-Spill", Guid.NewGuid().ToString("N"));
                _cachedSessionKey = RandomNumberGenerator.GetBytes(32);
                Directory.CreateDirectory(_cachedRootPath);
            }

            // A crashed process cannot delete its temp root; the marker lets the Orchestrator's
            // sweep remove it at once instead of after the 24-hour age-out.
            if (!IsPersistent && IsSweptTempRoot(_cachedRootPath!))
            {
                try
                {
                    _ownerClaim?.Dispose();
                    _ownerClaim = SpillRootOwnership.Claim(_cachedRootPath!);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _context.Logger.Warning("Could not record the owner of spill directory {Path}: {Message}", _cachedRootPath, ex.Message);
                }
            }

            _cacheInitialized = true;
        }
    }

    private static bool IsSweptTempRoot(string root) => string.Equals(
        Path.GetDirectoryName(Path.GetFullPath(root)),
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ETL-SQL-Spill")),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private bool CacheMatchesContext()
    {
        if (!_cacheInitialized || _cachedRootPath == null) return false;

        if (_usingTemporaryFallback)
        {
            return _context.IsPersistentSession && _cachedSessionId == _context.SessionId;
        }

        return IsPersistent == _context.IsPersistentSession &&
            (!IsPersistent || _cachedSessionId == _context.SessionId);
    }

    /// <summary>
    /// The directory belonging to this session, matching what <c>SessionStateManager</c> resolves
    /// so that cleanup finds what spill wrote. Falls back to the root itself when there is no
    /// session id to scope by, which is the pre-existing behaviour for an unnamed session.
    /// </summary>
    private static string SessionDirectory(IExecutionContext context) =>
        string.IsNullOrWhiteSpace(context.SessionId)
            ? context.SessionRoot
            : Path.Combine(context.SessionRoot, context.SessionId);

    private static byte[] NormalizeAesKey(byte[]? key, string _)
    {
        if (key is { Length: 16 or 24 or 32 }) return key;

        if (key is { Length: > 0 })
            return SHA256.HashData(key);

        throw new ExecutionException("Persistent spill encryption key is missing or empty.");
    }

    public Task<ISpillWriter> CreateWriterAsync(string chunkName) =>
        CreateWriterAsync(chunkName, _context.EffectiveBatchSize, _context.EffectiveBatchTargetBytes);

    public Task<ISpillWriter> CreateWriterAsync(string chunkName, int flushBatchRows) =>
        CreateWriterAsync(chunkName, flushBatchRows, _context.EffectiveBatchTargetBytes);

    public async Task<ISpillWriter> CreateWriterAsync(string chunkName, int flushBatchRows, long flushBatchBytes)
    {
        EnsureInitialized();
        AdmitNewExtent();
        var path = Path.Combine(_cachedRootPath!, chunkName);
        var encrypt = _context.SpillEncryptionEnabled;
        var compress = _context.SpillCompressionEnabled;
        var openWriters = Interlocked.Increment(ref _openSpillWriters);
        ISpillWriter writer;
        try
        {
            var compressionLevel = ResolveCompressionLevel(openWriters);
            LastResolvedCompressionLevel = compressionLevel;

            if (_context.SpillFormat == "Json")
                writer = new SecureSpillWriter(path, chunkName, _cachedSessionKey!, _context, encrypt, compress, compressionLevel);
            else
                writer = new ArrowSpillWriter(path, chunkName, _cachedSessionKey!, _context, encrypt, compress, flushBatchRows, compressionLevel, flushBatchBytes);
        }
        catch
        {
            Interlocked.Decrement(ref _openSpillWriters);
            throw;
        }

        var telemetry = _context.Telemetry;
        if (telemetry != null)
        {
            lock (telemetry)
                telemetry.SpillExtentCount++;
        }
        writer = writer is IColumnarSpillWriter
            ? new GatedColumnarSpillWriter(writer, this, _context)
            : new GatedSpillWriter(writer, this, _context);
        return await Task.FromResult(writer);
    }

    internal CompressionLevel ResolveCompressionLevel(int openWriters)
    {
        if (CompressionLevelOverride.HasValue)
            return CompressionLevelOverride.Value;

        var configured = _context.SpillCompressionLevel?.Trim();
        if (string.Equals(configured, "Fastest", StringComparison.OrdinalIgnoreCase))
            return CompressionLevel.Fastest;
        if (string.Equals(configured, "Optimal", StringComparison.OrdinalIgnoreCase))
            return CompressionLevel.Optimal;
        if (string.Equals(configured, "SmallestSize", StringComparison.OrdinalIgnoreCase))
            return CompressionLevel.SmallestSize;

        // Adaptive mode: conserve disk reserve when tight; otherwise drop to Fastest under high CPU or concurrent writer pressure.
        var reserve = _context.SpillMinimumFreeBytes;
        if (reserve > 0 && _cachedRootPath != null)
        {
            var available = AvailableBytesProvider != null
                ? AvailableBytesProvider(_cachedRootPath)
                : TryGetAvailableBytes(_cachedRootPath);
            if (available is long freeBytes && freeBytes < reserve * 4L)
            {
                Interlocked.Increment(ref _adaptiveOptimalSelections);
                return CompressionLevel.Optimal;
            }
        }

        var cpuUtilization = CpuUtilizationProvider != null
            ? CpuUtilizationProvider()
            : SampleProcessCpuUtilization();

        if (cpuUtilization >= HighCpuCompressionThreshold || openWriters >= 2)
        {
            Interlocked.Increment(ref _adaptiveFastestSelections);
            return CompressionLevel.Fastest;
        }

        Interlocked.Increment(ref _adaptiveOptimalSelections);
        return CompressionLevel.Optimal;
    }

    private double SampleProcessCpuUtilization()
    {
        lock (_cpuSampleLock)
        {
            var nowTicks = Stopwatch.GetTimestamp();
            if (_lastCpuSampleTimestamp == 0)
            {
                _lastSampledCpuTime = Process.GetCurrentProcess().TotalProcessorTime;
                _lastCpuSampleTimestamp = nowTicks;
                return _cachedCpuUtilization;
            }

            var elapsedTicks = nowTicks - _lastCpuSampleTimestamp;
            var elapsedMs = elapsedTicks * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs < 250.0)
                return _cachedCpuUtilization;

            var currentCpu = Process.GetCurrentProcess().TotalProcessorTime;
            var cpuSeconds = (currentCpu - _lastSampledCpuTime).TotalSeconds;
            var elapsedSeconds = elapsedMs / 1000.0;
            _cachedCpuUtilization = elapsedSeconds > 0
                ? Math.Clamp(cpuSeconds / elapsedSeconds / Math.Max(1, Environment.ProcessorCount), 0.0, 1.0)
                : 0.0;
            _lastSampledCpuTime = currentCpu;
            _lastCpuSampleTimestamp = nowTicks;
            return _cachedCpuUtilization;
        }
    }

    internal void ReleaseOpenWriter() => Interlocked.Decrement(ref _openSpillWriters);

    // Refuse a new extent while the spill volume is below its reserve, before any byte is written.
    // The message names the setting, not the path: it reaches script authors and job history.
    private void AdmitNewExtent()
    {
        var reserve = _context.SpillMinimumFreeBytes;
        if (reserve <= 0 || TryGetAvailableBytes(_cachedRootPath!) is not long available || available >= reserve)
            return;
        const long mb = 1024 * 1024;
        throw new ExecutionException(
            $"Spill storage is low on space: {available / mb:N0} MB free, below the {reserve / mb:N0} MB reserve " +
            "(Engine:SpillMinimumFreeDiskMB). Free space on the spill volume or move the spill root to a larger one.");
    }

    private static long? TryGetAvailableBytes(string directory)
    {
        try
        {
            var full = Path.GetFullPath(directory);
            // On Unix DriveInfo reports the file system holding any path; Windows needs the root.
            var drive = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(full)! : full);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null; // Unknown free space never blocks a spill; the write itself still fails on a full disk.
        }
    }

    private void TrackBytesWrittenAndCheckReserve(long bytesDelta)
    {
        if (bytesDelta <= 0 || _context.SpillMinimumFreeBytes <= 0 || _cachedRootPath == null)
            return;

        const long checkIntervalBytes = 4L * 1024 * 1024;
        var accumulated = Interlocked.Add(ref _bytesSinceReserveCheck, bytesDelta);
        if (accumulated >= checkIntervalBytes)
        {
            Interlocked.Exchange(ref _bytesSinceReserveCheck, 0);
            AdmitNewExtent();
        }
    }

    private ValueTask<SpillWriteSlot> AcquireWriteSlotAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_spillWriteGate)
        {
            var limit = Math.Max(1, _context.EffectiveSpillWriteConcurrency);
            if (_activeSpillWrites < limit)
            {
                _activeSpillWrites++;
                return ValueTask.FromResult(new SpillWriteSlot(this));
            }

            _waitingSpillWrites++;
            if (_context.AdaptiveExecutionEnabled)
                _context.AdaptiveMetrics.ReportQueueDepth(_waitingSpillWrites);
        }

        return WaitForWriteSlotAsync(cancellationToken);
    }

    private async ValueTask<SpillWriteSlot> WaitForWriteSlotAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool>? waiter = null;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_spillWriteGate)
                {
                    var limit = Math.Max(1, _context.EffectiveSpillWriteConcurrency);
                    if (_activeSpillWrites < limit)
                    {
                        _activeSpillWrites++;
                        return new SpillWriteSlot(this);
                    }

                    waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _spillWriteWaiters.Enqueue(waiter);
                }

                await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            waiter?.TrySetCanceled(cancellationToken);
            WakeNextWriteWaiter();
            throw;
        }
        finally
        {
            lock (_spillWriteGate)
            {
                _waitingSpillWrites--;
                if (_context.AdaptiveExecutionEnabled)
                    _context.AdaptiveMetrics.ReportQueueDepth(_waitingSpillWrites);
            }
        }
    }

    private void ReleaseWriteSlot()
    {
        lock (_spillWriteGate)
        {
            if (_activeSpillWrites > 0)
                _activeSpillWrites--;
        }

        WakeNextWriteWaiter();
    }

    private void WakeNextWriteWaiter()
    {
        while (true)
        {
            TaskCompletionSource<bool>? waiter;
            lock (_spillWriteGate)
            {
                if (!_spillWriteWaiters.TryDequeue(out waiter))
                    return;
            }

            if (waiter.TrySetResult(true))
                return;
        }
    }

    private readonly struct SpillWriteSlot : IDisposable
    {
        private readonly SpillStore _owner;

        public SpillWriteSlot(SpillStore owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            _owner.ReleaseWriteSlot();
        }
    }

    private interface IFaultableSpillWriter
    {
        void MarkFaulted();
    }

    private class GatedSpillWriter : ISpillWriter
    {
        protected readonly ISpillWriter Inner;
        protected readonly SpillStore Store;
        protected readonly IExecutionContext Context;

        public GatedSpillWriter(ISpillWriter inner, SpillStore store, IExecutionContext context)
        {
            Inner = inner;
            Store = store;
            Context = context;
        }

        public string ChunkName => Inner.ChunkName;
        public long BytesWritten => Inner.BytesWritten;

        public async Task WriteRowAsync(Row row)
        {
            try
            {
                using var slot = await Store.AcquireWriteSlotAsync(Context.CancellationToken);
                // Timed whether or not adaptive execution is on: the profile reports spill write cost.
                var before = Inner.BytesWritten;
                var started = Stopwatch.GetTimestamp();
                ProtectionBoundary.ForSpill(row, row.ColumnCount);
                await Inner.WriteRowAsync(row);
                var delta = Inner.BytesWritten - before;
                Context.AdaptiveMetrics.ReportSpillWrite(
                    delta,
                    Stopwatch.GetElapsedTime(started));
                Store.TrackBytesWrittenAndCheckReserve(delta);
            }
            catch
            {
                (Inner as IFaultableSpillWriter)?.MarkFaulted();
                throw;
            }
        }

        public async Task WriteRowsAsync(IEnumerable<Row> rows)
        {
            try
            {
                using var slot = await Store.AcquireWriteSlotAsync(Context.CancellationToken);
                // Timed whether or not adaptive execution is on: the profile reports spill write cost.
                var before = Inner.BytesWritten;
                var started = Stopwatch.GetTimestamp();
                // Keep reserve checks inside enumeration: a caller may stream an entire external
                // operator through this single call.
                foreach (var row in rows)
                {
                    var rowBefore = Inner.BytesWritten;
                    ProtectionBoundary.ForSpill(row, row.ColumnCount);
                    await Inner.WriteRowAsync(row);
                    Store.TrackBytesWrittenAndCheckReserve(Inner.BytesWritten - rowBefore);
                }
                var delta = Inner.BytesWritten - before;
                Context.AdaptiveMetrics.ReportSpillWrite(
                    delta,
                    Stopwatch.GetElapsedTime(started));
            }
            catch
            {
                (Inner as IFaultableSpillWriter)?.MarkFaulted();
                throw;
            }
        }

        private int _releasedOpenWriter;

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Inner.DisposeAsync();
                SpillObservation.Current?.RecordChunk(ChunkName, BytesWritten, Inner is SecureSpillWriter);
            }
            finally
            {
                if (Interlocked.Exchange(ref _releasedOpenWriter, 1) == 0)
                    Store.ReleaseOpenWriter();
            }
        }
    }

    private sealed class GatedColumnarSpillWriter : GatedSpillWriter, IColumnarSpillWriter
    {
        public GatedColumnarSpillWriter(ISpillWriter inner, SpillStore store, IExecutionContext context)
            : base(inner, store, context)
        {
        }

        public async Task WriteBatchAsync(ColumnBatch batch)
        {
            if (Inner is not IColumnarSpillWriter columnar)
                throw new NotSupportedException("The underlying spill writer does not support columnar batches.");

            try
            {
                using var slot = await Store.AcquireWriteSlotAsync(Context.CancellationToken);
                // Timed whether or not adaptive execution is on: the profile reports spill write cost.
                var before = Inner.BytesWritten;
                var started = Stopwatch.GetTimestamp();
                await columnar.WriteBatchAsync(batch);
                var delta = Inner.BytesWritten - before;
                Context.AdaptiveMetrics.ReportSpillWrite(
                    delta,
                    Stopwatch.GetElapsedTime(started));
                Store.TrackBytesWrittenAndCheckReserve(delta);
            }
            catch
            {
                (Inner as IFaultableSpillWriter)?.MarkFaulted();
                throw;
            }
        }
    }

    public async Task<ISpillReader> CreateReaderAsync(string chunkName)
    {
        EnsureInitialized();
        var path = Path.Combine(_cachedRootPath!, chunkName);
        var encrypt = _context.SpillEncryptionEnabled;
        var compress = _context.SpillCompressionEnabled;

        ISpillReader reader;
        if (_context.SpillFormat == "Json")
        {
            var jsonReader = new SecureSpillReader(path, chunkName, _cachedSessionKey!, encrypt, compress, _context.CancellationToken);
            await jsonReader.InitializeAsync();
            reader = jsonReader;
        }
        else
        {
            var arrowReader = new ArrowSpillReader(path, chunkName, _cachedSessionKey!, encrypt, compress, _context.CancellationToken);
            await arrowReader.InitializeAsync();
            reader = arrowReader;
        }

        if (File.Exists(path))
        {
            var telemetry = _context.Telemetry;
            if (telemetry != null)
            {
                lock (telemetry)
                    telemetry.SpillReadBytes += new FileInfo(path).Length;
            }
        }
        return reader;
    }

    public void DeleteChunk(string chunkName)
    {
        EnsureInitialized();
        var path = Path.Combine(_cachedRootPath!, chunkName);
        if (File.Exists(path))
        {
            try { File.Delete(path); }
            catch (Exception ex)
            {
                _context.Logger.Warning("Failed to delete spill chunk {ChunkName}: {Message}", chunkName, ex.Message);
            }
        }
    }

    public void Cleanup()
    {
        EnsureInitialized();
        if (Directory.Exists(_cachedRootPath))
        {
            try
            {
                Directory.Delete(_cachedRootPath!, true);
            }
            catch (Exception ex)
            {
                _context.Logger.Warning("Failed to cleanup spill directory {Path}: {Message}", _cachedRootPath, ex.Message);
            }
        }
        if (!Directory.Exists(_cachedRootPath)) ReleaseOwnership(_cachedRootPath!);
    }

    private void ReleaseOwnership(string root)
    {
        _ownerClaim?.Dispose();
        _ownerClaim = null;
        SpillRootOwnership.Release(root);
    }

    public void Dispose()
    {
        if (_disposed) return;

        // Clean up non-persistent spill directories
        if (!IsPersistent && _cachedRootPath != null && Directory.Exists(_cachedRootPath))
        {
            try
            {
                Directory.Delete(_cachedRootPath, true);
            }
            catch (Exception ex)
            {
                _context.Logger.Warning("Failed to cleanup spill directory on dispose {Path}: {Message}", _cachedRootPath, ex.Message);
            }
        }
        if (!IsPersistent && _cachedRootPath != null && !Directory.Exists(_cachedRootPath))
            ReleaseOwnership(_cachedRootPath);
        _ownerClaim?.Dispose();
        _ownerClaim = null;

        if (_cachedSessionKey != null)
        {
            CryptographicOperations.ZeroMemory(_cachedSessionKey);
            _cachedSessionKey = null;
        }
        _disposed = true;
        GC.SuppressFinalize(this);
    }

    // ── Typed JSON ───────────────────────────────────────────────────────────

    private class SecureSpillWriter : ISpillWriter, IFaultableSpillWriter
    {
        private readonly FileStream _fileStream;
        private readonly AuthenticatedSpillEncryption.FramedEncryptionWriter? _encryptionWriter;
        private bool _disposed;
        private bool _faulted;
        public void MarkFaulted() => _faulted = true;
        private readonly GZipStream? _gzipStream;
        private readonly StreamWriter _writer;
        private readonly IExecutionContext _context;
        private readonly string _chunkName;
        private bool _headerWritten;

        public string ChunkName => _chunkName;
        public long BytesWritten { get; private set; }

        public SecureSpillWriter(string path, string chunkName, byte[] key, IExecutionContext context, bool encrypt, bool compress, CompressionLevel compressionLevel = CompressionLevel.Optimal)
        {
            _chunkName = chunkName;
            _context = context;
            _fileStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);

            try
            {
                Stream current = _fileStream;

                if (encrypt)
                {
                    _encryptionWriter = AuthenticatedSpillEncryption.CreateWriter(_fileStream, key, chunkName, 1, compress, context.CancellationToken);
                    current = _encryptionWriter;
                }

                if (compress)
                {
                    _gzipStream = new GZipStream(current, compressionLevel, leaveOpen: true);
                    current = _gzipStream;
                }

                _writer = new StreamWriter(current, Encoding.UTF8, 1024, leaveOpen: true);
            }
            catch
            {
                _gzipStream?.Dispose();
                _encryptionWriter?.Dispose();
                _fileStream.Dispose();
                throw;
            }
        }

        public async Task WriteRowAsync(Row row)
        {
            try
            {
                await WriteHeaderAsync();
                var dict = row.Columns;
                // Expand schema aliases into real entries so qualified names survive JSON round-trip.
                if (row.Schema != null)
                {
                    for (int i = 0; i < row.Schema.ColumnCount; i++)
                    {
                        var canon = row.Schema.GetName(i);
                        foreach (var alias in row.Schema.EnumerateAliasesOf(canon))
                            dict.TryAdd(alias, row[i]);
                    }
                }
                var json = SpillCell.RowToJson(dict);
                // Spill accounting runs whatever SET TELEMETRY says: it backs the enterprise
                // Security:MaxSpillBytesPerScript ceiling, which a script must not be able to switch off.
                if (_context.Telemetry != null)
                {
                    // Fast approximation (+2 for newline)
                    long inc = json.Length + 2;
                    _context.Telemetry.TotalSpilledBytes += inc;
                    BytesWritten += inc;
                    ETL_SQL.Core.Governance.OperationPolicyBoundary.EnforceSpillCeiling(
                        _context, _context.Telemetry.TotalSpilledBytes);
                }
                await _writer.WriteLineAsync(json.AsMemory(), _context.CancellationToken);
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }

        public async Task WriteRowsAsync(IEnumerable<Row> rows)
        {
            try
            {
                foreach (var r in rows) await WriteRowAsync(r);
            }
            catch
            {
                _faulted = true;
                throw;
            }
        }

        private async Task WriteHeaderAsync()
        {
            if (_headerWritten) return;
            await _writer.WriteLineAsync(JsonHeader.AsMemory(), _context.CancellationToken);
            _headerWritten = true;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (!_faulted)
                {
                    await WriteHeaderAsync();
                    await _writer.DisposeAsync();
                    if (_gzipStream != null) await _gzipStream.DisposeAsync();
                    if (_encryptionWriter != null) await _encryptionWriter.CompleteAsync();
                }
            }
            finally
            {
                try
                {
                    if (_gzipStream != null) await _gzipStream.DisposeAsync();
                }
                finally
                {
                    try { if (_encryptionWriter != null) await _encryptionWriter.DisposeAsync(); }
                    finally
                    {
                        await _fileStream.DisposeAsync();
                    }
                }
            }
        }
    }

    private class SecureSpillReader : ISortSpillReader
    {
        private readonly string _path;
        private readonly byte[] _key;
        private readonly bool _encrypt;
        private readonly bool _compress;
        private readonly CancellationToken _cancellationToken;
        private readonly string _chunkName;
        private FileStream? _fileStream;
        private Stream? _cryptoStream;
        private GZipStream? _gzipStream;
        private StreamReader? _reader;
        private bool _headerRead;

        public string ChunkName => _chunkName;
        public bool SupportsSortFastPath => false;

        public SecureSpillReader(string path, string chunkName, byte[] key, bool encrypt, bool compress, CancellationToken cancellationToken)
        {
            _path = path;
            _chunkName = chunkName;
            _key = key;
            _encrypt = encrypt;
            _compress = compress;
            _cancellationToken = cancellationToken;
        }

        public async Task InitializeAsync()
        {
            if (!File.Exists(_path))
            {
                // COMPAT_BREAK: 0.22 — a missing spill chunk must not silently remove rows.
                throw new ExecutionException("Spill chunk is missing. Rerun the statement or recreate the saved session.");
            }

            _fileStream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            try
            {
                Stream current = _fileStream;

                if (_encrypt)
                {
                    _cryptoStream = await AuthenticatedSpillEncryption.CreateReaderAsync(_fileStream, _key, _chunkName, 1, _compress, _cancellationToken);
                    current = _cryptoStream;
                }

                if (_compress)
                {
                    _gzipStream = new GZipStream(current, CompressionMode.Decompress);
                    current = _gzipStream;
                }

                _reader = new StreamReader(current, Encoding.UTF8);
            }
            catch
            {
                _reader?.Dispose();
                _reader = null;
                if (_gzipStream != null) { await _gzipStream.DisposeAsync(); _gzipStream = null; }
                if (_cryptoStream != null) { await _cryptoStream.DisposeAsync(); _cryptoStream = null; }
                if (_fileStream != null) { await _fileStream.DisposeAsync(); _fileStream = null; }
                throw;
            }
        }

        public async Task<Row?> ReadRowAsync()
        {
            if (_reader == null) return null;
            if (!_headerRead)
            {
                if (await _reader.ReadLineAsync(_cancellationToken) != JsonHeader)
                    throw new ExecutionException("Unsupported JSON spill format. Rerun the statement or recreate the saved session.");
                _headerRead = true;
            }
            var line = await _reader.ReadLineAsync(_cancellationToken);
            if (line == null) return null;

            var row = new Row();
            foreach (var kvp in SpillCell.RowFromJson(line)) row[kvp.Key] = kvp.Value;
            return row;
        }

        public ValueTask<Row?> ReadRowValueTaskAsync() => new(ReadRowAsync());

        public bool TryReadBufferedSortRow(
            string[] keyColumnNames,
            string[]? sentinelColumnNames,
            bool stripSentinelColumns,
            [NotNullWhen(true)] out Row? row,
            out SortKey key0,
            Span<SortKey> extraKeys)
        {
            row = null;
            key0 = default;
            return false;
        }

        public ValueTask<bool> MoveToNextBatchAsync() => ValueTask.FromResult(false);

        public async IAsyncEnumerable<Row> AsEnumerableAsync()
        {
            while (true)
            {
                var row = await ReadRowAsync();
                if (row == null) break;
                yield return row;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_reader != null) _reader.Dispose();
            if (_gzipStream != null) await _gzipStream.DisposeAsync();
            if (_cryptoStream != null) await _cryptoStream.DisposeAsync();
            if (_fileStream != null) await _fileStream.DisposeAsync();
        }
    }
}
