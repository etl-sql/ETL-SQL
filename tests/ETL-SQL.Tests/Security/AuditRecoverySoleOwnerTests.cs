using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using ETL_SQL.Tests.Orchestration.Dispatch;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Verifies exclusive ownership enforcement and startup live-worker refusal for cold-worker audit recovery.
/// </summary>
public sealed class AuditRecoverySoleOwnerTests
{
    private static async Task<DispatchTestEnvironment> CreateEnvAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql-sole-owner-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        return await DispatchTestEnvironment.CreateAsync(connectionString, new SqliteOrchestratorDialect(connectionString),
            DispatchStoreProvider.Sqlite(connectionString), () => SqliteFiles.DeleteAsync(path));
    }

    private static (string RunRoot, string QuarantineRoot, string OutboxPath) CreateRoots(DispatchTestEnvironment env)
    {
        var runRoot = Directory.CreateDirectory(Path.Combine(env.NodeDirectory, "runs")).FullName;
        var quarantineRoot = Directory.CreateDirectory(Path.Combine(env.NodeDirectory, "quarantine")).FullName;
        var outboxPath = Path.Combine(env.NodeDirectory, "parent", "outbox.db");
        return (runRoot, quarantineRoot, outboxPath);
    }

    private static DispatchAuthorityStore CreateStore(DispatchTestEnvironment env, string runRoot, string nodeId = "node-a") =>
        new(env.Provider, new FixedStepSchedule(), env.Hooks.Build(), coldRunRoot: runRoot, coldNodeId: nodeId)
        {
            ActivityPolicy = DispatchTestEnvironment.Policy,
        };

    private static void ClearOutboxPool(string outboxPath)
    {
        if (!File.Exists(outboxPath)) return;
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = outboxPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = true,
        }.ToString());
        SqliteConnection.ClearPool(conn);
    }

    [Fact]
    public async Task SingleOwner_StartupAndRetrySweep_SucceedsAndReleasesForTakeover()
    {
        await using var env = await CreateEnvAsync();
        var (runRoot, quarantineRoot, outboxPath) = CreateRoots(env);
        var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });
        var store = CreateStore(env, runRoot, env.Node.NodeId);

        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using (var sweeps = store.AuditSweepsAsync(
                quarantineRoot, outbox, TimeSpan.FromMilliseconds(10), stop.Token,
                hasLiveWorkers: _ => Task.FromResult(false))
                .GetAsyncEnumerator())
            {
                Assert.True(await sweeps.MoveNextAsync());
                Assert.Equal(new AuditSweep(0, 0, 0, 0, 0), sweeps.Current);
                Assert.True(File.Exists(Path.Combine(runRoot, AuditRecoveryOwnershipLease.LockFileName)));
                Assert.True(File.Exists(Path.Combine(quarantineRoot, AuditRecoveryOwnershipLease.LockFileName)));
                Assert.True(await sweeps.MoveNextAsync());
                Assert.Equal(new AuditSweep(0, 0, 0, 0, 0), sweeps.Current);
            }

            // Once the first owner disposes its sweep enumerator, a restarted host can take over cleanly.
            var restarted = CreateStore(env, runRoot, env.Node.NodeId);
            Assert.Equal(new AuditSweep(0, 0, 0, 0, 0),
                await restarted.RecoverAuditsAsync(quarantineRoot, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false)));
        }
        finally
        {
            ClearOutboxPool(outboxPath);
        }
    }

    [Fact]
    public async Task SecondHost_SameRunOrQuarantineRoot_RefusesWithoutMutatingOrphan()
    {
        await using var env = await CreateEnvAsync();
        var (runRoot, quarantineRoot, outboxPath) = CreateRoots(env);
        var otherRunRoot = Directory.CreateDirectory(Path.Combine(env.NodeDirectory, "runs-other")).FullName;
        var otherQuarantineRoot = Directory.CreateDirectory(Path.Combine(env.NodeDirectory, "quarantine-other")).FullName;
        var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });

        var orphan = Directory.CreateDirectory(Path.Combine(runRoot, "orphan-attempt"));
        Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(orphan.FullName));

        var owner = CreateStore(env, runRoot, env.Node.NodeId);
        var rivalSameBoth = CreateStore(env, runRoot, env.Node.NodeId);
        var rivalSameRun = CreateStore(env, runRoot, env.Node.NodeId);
        var rivalSameQuarantine = CreateStore(env, otherRunRoot, env.Node.NodeId);

        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var sweeps = owner.AuditSweepsAsync(
                quarantineRoot, outbox, TimeSpan.FromSeconds(5), stop.Token,
                hasLiveWorkers: _ => Task.FromResult(false))
                .GetAsyncEnumerator();
            Assert.True(await sweeps.MoveNextAsync());

            // Same both roots (also testing reversed acquisition order via direct lease check).
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                rivalSameBoth.RecoverAuditsAsync(quarantineRoot, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false)));
            Assert.Throws<InvalidOperationException>(() =>
                AuditRecoveryOwnershipLease.Acquire(quarantineRoot, runRoot));

            // Overlapping run root only.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                rivalSameRun.RecoverAuditsAsync(otherQuarantineRoot, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false)));

            // Overlapping quarantine root only.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                rivalSameQuarantine.RecoverAuditsAsync(quarantineRoot, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false)));

            // Orphan directory was untouched by every refused host (only the first owner ran, wait: first owner quarantined it!).
            Assert.True(Directory.Exists(Path.Combine(quarantineRoot, WorkerSpoolReconciler.OrphanPrefix + orphan.Name)));

            // Add a second orphan after owner's startup sweep; rival cannot touch it.
            var orphan2 = Directory.CreateDirectory(Path.Combine(runRoot, "orphan-attempt-2"));
            Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(orphan2.FullName));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                rivalSameBoth.RecoverAuditsAsync(quarantineRoot, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false)));
            Assert.True(Directory.Exists(orphan2.FullName));
            Assert.False(Directory.Exists(Path.Combine(quarantineRoot, WorkerSpoolReconciler.OrphanPrefix + orphan2.Name)));
        }
        finally
        {
            ClearOutboxPool(outboxPath);
        }
    }

    [Fact]
    public async Task CrossProcessExclusiveLock_RefusesStartupWithoutMutatingOrphan()
    {
        await using var env = await CreateEnvAsync();
        var (runRoot, quarantineRoot, outboxPath) = CreateRoots(env);
        var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });
        var orphan = Directory.CreateDirectory(Path.Combine(runRoot, "orphan-xproc"));
        Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(orphan.FullName));

        var store = CreateStore(env, runRoot, env.Node.NodeId);
        var lockPath = Path.Combine(quarantineRoot, AuditRecoveryOwnershipLease.LockFileName);

        try
        {
            // Simulate a second OS process holding the quarantine root lock with read/write share:
            // our exclusive FileShare.None request must still be rejected fail-closed.
            using (var externalLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                await Assert.ThrowsAsync<IOException>(() =>
                    store.RecoverAuditsAsync(quarantineRoot, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false)));
                Assert.True(Directory.Exists(orphan.FullName));
                Assert.False(Directory.Exists(Path.Combine(quarantineRoot, WorkerSpoolReconciler.OrphanPrefix + orphan.Name)));
            }

            // While our lease is active, another handle cannot open the lock file even with FileShare.ReadWrite.
            using (var lease = AuditRecoveryOwnershipLease.Acquire(runRoot, quarantineRoot))
            {
                Assert.Throws<IOException>(() =>
                    new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite));
            }

            // Releasing the OS lock allows startup recovery to proceed cleanly.
            var sweep = await store.RecoverAuditsAsync(quarantineRoot, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false));
            Assert.Equal(1, sweep.Orphans);
            Assert.False(Directory.Exists(orphan.FullName));
            Assert.True(Directory.Exists(Path.Combine(quarantineRoot, WorkerSpoolReconciler.OrphanPrefix + orphan.Name)));
        }
        finally
        {
            ClearOutboxPool(outboxPath);
        }
    }

    [Fact]
    public async Task LiveWorkerAtStartup_RefusesFailClosedWithoutMutatingOrphan()
    {
        await using var env = await CreateEnvAsync();
        var (runRoot, quarantineRoot, outboxPath) = CreateRoots(env);
        var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });
        var orphan = Directory.CreateDirectory(Path.Combine(runRoot, "orphan-live"));
        Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(orphan.FullName));

        var store = CreateStore(env, runRoot, env.Node.NodeId);

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.RecoverAuditsAsync(quarantineRoot, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(true)));
            Assert.True(Directory.Exists(orphan.FullName));
            Assert.False(Directory.Exists(Path.Combine(quarantineRoot, WorkerSpoolReconciler.OrphanPrefix + orphan.Name)));

            // AuditSweepsAsync must also refuse at startup and release its lease so a later startup can succeed.
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using (var sweeps = store.AuditSweepsAsync(
                quarantineRoot, outbox, TimeSpan.FromMilliseconds(10), stop.Token,
                hasLiveWorkers: _ => Task.FromResult(true)).GetAsyncEnumerator())
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => sweeps.MoveNextAsync().AsTask());
            }
            Assert.True(Directory.Exists(orphan.FullName));

            // Timed retry (startup: false) does not invoke the startup live-worker gate.
            var called = false;
            var retrySweep = await store.RecoverAuditsAsync(
                quarantineRoot, outbox, startup: false,
                hasLiveWorkers: _ => { called = true; return Task.FromResult(true); });
            Assert.False(called);
            Assert.Equal(0, retrySweep.Orphans);
            Assert.True(Directory.Exists(orphan.FullName));

            // Startup succeeds once no live worker is reported.
            var clean = await store.RecoverAuditsAsync(
                quarantineRoot, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false));
            Assert.Equal(1, clean.Orphans);
            Assert.False(Directory.Exists(orphan.FullName));
            Assert.True(Directory.Exists(Path.Combine(quarantineRoot, WorkerSpoolReconciler.OrphanPrefix + orphan.Name)));
        }
        finally
        {
            ClearOutboxPool(outboxPath);
        }
    }

    [Fact]
    public async Task MissingProbeAtStartup_RefusesFailClosedAndReleasesOwnership()
    {
        await using var env = await CreateEnvAsync();
        var (runRoot, quarantineRoot, outboxPath) = CreateRoots(env);
        var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });
        var orphan = Directory.CreateDirectory(Path.Combine(runRoot, "orphan-missing-probe"));
        Directory.CreateDirectory(WorkerAuditSpoolLayout.DirectoryOf(orphan.FullName));
        var store = CreateStore(env, runRoot, env.Node.NodeId);

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.RecoverAuditsAsync(quarantineRoot, outbox, startup: true));
            Assert.True(Directory.Exists(orphan.FullName));

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using (var sweeps = store.AuditSweepsAsync(
                quarantineRoot, outbox, TimeSpan.FromMilliseconds(10), stop.Token).GetAsyncEnumerator())
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => sweeps.MoveNextAsync().AsTask());
            }
            Assert.True(Directory.Exists(orphan.FullName));

            // Lease was released cleanly; supplying a probe now succeeds.
            using var lease = AuditRecoveryOwnershipLease.Acquire(runRoot, quarantineRoot);
        }
        finally
        {
            ClearOutboxPool(outboxPath);
        }
    }

    [Fact]
    public async Task LockPathAsDirectoryOrSymlink_RefusesFailClosed()
    {
        await using var env = await CreateEnvAsync();
        var (runRoot, quarantineRoot, outboxPath) = CreateRoots(env);
        var outbox = new SecurityEventOutbox(new SecurityEventOutboxOptions { DatabasePath = outboxPath });
        var store = CreateStore(env, runRoot, env.Node.NodeId);

        var lockPath = Path.Combine(runRoot, AuditRecoveryOwnershipLease.LockFileName);
        Directory.CreateDirectory(lockPath);
        try
        {
            await Assert.ThrowsAsync<IOException>(() =>
                store.RecoverAuditsAsync(quarantineRoot, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false)));
        }
        finally
        {
            Directory.Delete(lockPath);
        }

        // Symlink check (best-effort when OS allows unprivileged symlink creation).
        var target = Path.Combine(env.NodeDirectory, "symlink-target.txt");
        await File.WriteAllTextAsync(target, "x");
        var createdLink = false;
        try
        {
            File.CreateSymbolicLink(lockPath, target);
            createdLink = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // OS policy disallows unprivileged symlinks on this host.
        }
        if (createdLink)
        {
            try
            {
                await Assert.ThrowsAsync<IOException>(() =>
                    store.RecoverAuditsAsync(quarantineRoot, outbox, startup: true, hasLiveWorkers: _ => Task.FromResult(false)));
            }
            finally
            {
                File.Delete(lockPath);
            }
        }
    }
}
