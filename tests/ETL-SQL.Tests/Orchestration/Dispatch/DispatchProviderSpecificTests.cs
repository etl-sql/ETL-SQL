using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Npgsql;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>SQLite-specific durable dispatch proofs.</summary>
    public sealed class SqliteDispatchProviderTests
    {
        private static string NewPath() => Path.Combine(Path.GetTempPath(), $"etlsql_ddp_{Guid.NewGuid():N}.db");

        private static string Cs(string path) => new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();

        [Fact]
        public async Task PooledConnectionSettingsAreReappliedAndReadBackOnEveryOpen()
        {
            var path = NewPath();
            try
            {
                var provider = DispatchStoreProvider.Sqlite(Cs(path));
                await using (var first = await provider.OpenAsync(CancellationToken.None))
                {
                    using var weaken = first.CreateCommand();
                    weaken.CommandText = "PRAGMA synchronous=OFF;";
                    await weaken.ExecuteNonQueryAsync();
                }

                // Negative control: a plain open from the same pool inherits the weakened setting.
                await using (var plain = new SqliteConnection(Cs(path)))
                {
                    await plain.OpenAsync();
                    using var read = plain.CreateCommand();
                    read.CommandText = "PRAGMA synchronous;";
                    Assert.Equal(0L, Convert.ToInt64(await read.ExecuteScalarAsync()));
                }

                await using var again = await provider.OpenAsync(CancellationToken.None);
                using var check = again.CreateCommand();
                check.CommandText = "PRAGMA synchronous;";
                Assert.Equal(2L, Convert.ToInt64(await check.ExecuteScalarAsync()));
            }
            finally
            {
                await SqliteFiles.DeleteAsync(path);
            }
        }

        [Fact]
        public async Task DispatchTransactionHoldsTheWriteLockFromItsFirstStatement()
        {
            var path = NewPath();
            try
            {
                var provider = DispatchStoreProvider.Sqlite(Cs(path));
                await using var holder = await provider.OpenAsync(CancellationToken.None);
                await using var tx = await provider.BeginAsync(holder, CancellationToken.None);

                await using var other = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 1 }.ToString());
                await other.OpenAsync();
                using var noWait = other.CreateCommand();
                noWait.CommandText = "BEGIN IMMEDIATE;"; // one statement: busy is reported after DefaultTimeout (1 s)
                var busy = await Assert.ThrowsAsync<SqliteException>(() => noWait.ExecuteNonQueryAsync());
                Assert.Equal(5, busy.SqliteErrorCode); // SQLITE_BUSY
                await tx.RollbackAsync();
            }
            finally
            {
                await SqliteFiles.DeleteAsync(path);
            }
        }

        [Fact]
        public async Task NegativeControl_UncoalescedNullComparisonDoesNotRaise()
        {
            // Why every ticket comparison is wrapped in COALESCE(..., 0): NOT(NULL) is NULL, so a trigger
            // WHERE clause on it selects nothing and RAISE never fires.
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText =
                "CREATE TABLE bare(x INTEGER); CREATE TABLE guarded(x INTEGER);" +
                "CREATE TRIGGER bare_guard BEFORE INSERT ON bare BEGIN SELECT RAISE(ABORT, 'refused') WHERE NOT (NEW.x = 1); END;" +
                "CREATE TRIGGER guarded_guard BEFORE INSERT ON guarded BEGIN SELECT RAISE(ABORT, 'refused') WHERE NOT COALESCE((NEW.x = 1), 0); END;";
            await command.ExecuteNonQueryAsync();
            command.CommandText = "INSERT INTO bare(x) VALUES (NULL);";
            await command.ExecuteNonQueryAsync(); // slips through
            command.CommandText = "INSERT INTO guarded(x) VALUES (NULL);";
            var refused = await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteNonQueryAsync());
            Assert.Contains("refused", refused.Message, StringComparison.Ordinal);
        }

        private static async Task<(DispatchTestEnvironment Env, string Path)> NewEnvAsync()
        {
            var path = NewPath();
            var cs = Cs(path);
            var env = await DispatchTestEnvironment.CreateAsync(cs, new SqliteOrchestratorDialect(cs), DispatchStoreProvider.Sqlite(cs),
                () => SqliteFiles.DeleteAsync(path));
            return (env, path);
        }

        private static async Task CheckpointAndCopyAsync(DispatchTestEnvironment env, string from, string to)
        {
            await env.ExecAsync("PRAGMA wal_checkpoint(TRUNCATE);");
            SqliteConnection.ClearAllPools();
            File.Copy(from, to, overwrite: true);
        }

        [Fact]
        public async Task FileRestoreToAnOlderCopyIsDetectedByTheNodeMarkAndSuspends()
        {
            var (env, path) = await NewEnvAsync();
            await using var _ = env;
            var job = await env.CreateJobAsync("file-restore");
            var fence = await env.LeaseAsync(job);
            var backup = path + ".bak";
            await CheckpointAndCopyAsync(env, path, backup);

            await env.AdmitAsync(job, fence); // a grant the backup does not contain

            await CheckpointAndCopyAsync(env, backup, path);
            File.Delete(backup);
            var request = new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now", DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job));
            var outcome = await env.Store.AdmitAsync(request, env.Node);
            Assert.Equal(DispatchCodes.StoreBehindNodeMark, outcome.Code);
            Assert.Equal(1, await env.CountAsync("SELECT dispatch_suspended FROM orchestrator_store_compat WHERE id = 1;"));
        }

        [Fact]
        public async Task DocumentedLimit_StoreAndNodeStateRestoredTogetherIsNotDetected()
        {
            // Record 42c F-4: a host snapshot that restores the store and the node state together is not
            // detected. This test pins that limit so the product documentation cannot drift from it; the
            // supported recovery procedure (fence first) is what covers this case.
            var (env, path) = await NewEnvAsync();
            await using var _ = env;
            var job = await env.CreateJobAsync("snapshot");
            var fence = await env.LeaseAsync(job);
            var backup = path + ".bak";
            await CheckpointAndCopyAsync(env, path, backup);
            var nodeBackup = env.NodeDirectory + ".bak";
            CopyDirectory(env.NodeDirectory, nodeBackup);

            await env.AdmitAsync(job, fence);

            await CheckpointAndCopyAsync(env, backup, path);
            File.Delete(backup);
            Directory.Delete(env.NodeDirectory, recursive: true);
            CopyDirectory(nodeBackup, env.NodeDirectory);
            Directory.Delete(nodeBackup, recursive: true);
            var request = new AdmitRequest(Guid.NewGuid().ToString("N"), "user:alice", "run-now", DispatchTestEnvironment.Script, job, "owner-a", fence, await env.GenerationAsync(job));
            Assert.Equal(DispatchOutcomeKind.Acknowledged, (await env.Store.AdmitAsync(request, env.Node)).Kind);
        }

        private static void CopyDirectory(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var file in Directory.GetFiles(from))
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        }
    }

    /// <summary>PostgreSQL-specific durable dispatch proofs.</summary>
    [Trait("Category", "Integration")]
    public sealed class PostgresDispatchProviderTests : IClassFixture<PostgresDispatchFixture>
    {
        private readonly PostgresDispatchFixture _fixture;

        public PostgresDispatchProviderTests(PostgresDispatchFixture fixture) => _fixture = fixture;

        private async Task<DispatchTestEnvironment> NewEnvAsync()
        {
            var cs = await _fixture.CreateDatabaseAsync();
            return await DispatchTestEnvironment.CreateAsync(cs, new NpgsqlOrchestratorDialect(cs), DispatchStoreProvider.Postgres(cs), () => Task.CompletedTask);
        }

        private async Task<long> DbNowAsync()
        {
            await using var connection = new NpgsqlConnection(_fixture.AdminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT (EXTRACT(EPOCH FROM clock_timestamp()) * 1000000)::bigint;";
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        private async Task WaitForLockWaiterAsync(string connectionString)
        {
            var database = new NpgsqlConnectionStringBuilder(connectionString).Database;
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(30))
            {
                await using var connection = new NpgsqlConnection(_fixture.AdminConnectionString);
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = @db AND wait_event_type = 'Lock';";
                command.Parameters.AddWithValue("db", database!);
                if (Convert.ToInt64(await command.ExecuteScalarAsync()) > 0) return;
                await Task.Yield();
            }

            throw new TimeoutException("No transaction waited on the lock.");
        }

        [Fact]
        public async Task StatementClockIsReadAfterTheLockWait()
        {
            await using var env = await NewEnvAsync();
            var job = await env.CreateJobAsync("clock");
            var fence = await env.LeaseAsync(job);
            var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = 0;
            env.Hooks.OnPoint = async (t, p, ct) =>
            {
                if (t == "LEASE-RENEW" && p == DispatchHookPoint.AfterLock && Interlocked.Exchange(ref first, 1) == 0)
                {
                    locked.SetResult();
                    await release.Task;
                }
            };

            var a = Task.Run(() => env.Store.RenewJobLeaseAsync(job, "owner-a", fence, 1_000_000));
            await locked.Task.WaitAsync(TimeSpan.FromSeconds(30));
            const long duration = 900_000_000;
            var b = Task.Run(() => env.Store.RenewJobLeaseAsync(job, "owner-a", fence, duration));
            await WaitForLockWaiterAsync(env.ConnectionString);
            var released = await DbNowAsync();
            release.SetResult();
            Assert.Equal(DispatchOutcomeKind.Acknowledged, (await a).Kind);
            Assert.Equal(DispatchOutcomeKind.Acknowledged, (await b).Kind);

            var expires = await env.CountAsync("SELECT dd_lease_expires_us FROM jobs WHERE id = @j;", ("@j", job));
            Assert.True(expires - duration >= released, $"B read its clock at {expires - duration}, before the lock was released at {released}.");
        }

        [Fact]
        public async Task NegativeControl_CurrentTimestampIsStaleAfterALockWait()
        {
            await using var env = await NewEnvAsync();
            var job = await env.CreateJobAsync("stale-clock");
            await using var holder = new NpgsqlConnection(env.ConnectionString);
            await holder.OpenAsync();
            await using var holdTx = await holder.BeginTransactionAsync();
            await using (var lockCommand = new NpgsqlCommand("UPDATE jobs SET lease_fence_token = lease_fence_token WHERE id = @j;", holder, holdTx))
            {
                lockCommand.Parameters.AddWithValue("j", job);
                await lockCommand.ExecuteNonQueryAsync();
            }

            await using var waiter = new NpgsqlConnection(env.ConnectionString);
            await waiter.OpenAsync();
            await using var waitTx = await waiter.BeginTransactionAsync();
            await using (var start = new NpgsqlCommand("SELECT 1;", waiter, waitTx)) await start.ExecuteScalarAsync(); // transaction start time fixed here
            var blocked = Task.Run(async () =>
            {
                await using var wait = new NpgsqlCommand("UPDATE jobs SET lease_fence_token = lease_fence_token WHERE id = @j;", waiter, waitTx);
                wait.Parameters.AddWithValue("j", job);
                await wait.ExecuteNonQueryAsync();
            });
            await WaitForLockWaiterAsync(env.ConnectionString);
            var released = await DbNowAsync();
            await holdTx.CommitAsync();
            await blocked;

            await using var read = new NpgsqlCommand(
                "SELECT (EXTRACT(EPOCH FROM CURRENT_TIMESTAMP) * 1000000)::bigint, (EXTRACT(EPOCH FROM clock_timestamp()) * 1000000)::bigint;", waiter, waitTx);
            await using var reader = await read.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.GetInt64(0) < released, "CURRENT_TIMESTAMP is the transaction start, before the wait ended.");
            Assert.True(reader.GetInt64(1) >= released, "clock_timestamp() is read after the wait.");
        }

        [Fact]
        public async Task FixtureServerRunsWithDurableSettings()
        {
            await using var connection = new NpgsqlConnection(_fixture.AdminConnectionString);
            await connection.OpenAsync();
            foreach (var setting in new[] { "fsync", "synchronous_commit", "full_page_writes" })
            {
                await using var command = new NpgsqlCommand($"SHOW {setting};", connection);
                Assert.Equal("on", Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        [Fact]
        public async Task NonDurableSynchronousCommitIsRefused()
        {
            var cs = await _fixture.CreateDatabaseAsync();
            var weak = new NpgsqlConnectionStringBuilder(cs) { Options = "-c synchronous_commit=off" }.ToString();
            await Assert.ThrowsAsync<DispatchStoreSelfCheckException>(() => DispatchStoreProvider.Postgres(weak).OpenAsync(CancellationToken.None));
        }

        /// <summary>durable dispatch-R1 (dispatch rule): fsync and full_page_writes are read back too; synchronous_commit alone is not durability.</summary>
        [Theory]
        [InlineData("fsync=off", "full_page_writes=on")]
        [InlineData("fsync=on", "full_page_writes=off")]
        public async Task R1_05_NonDurableServerIsRefusedEvenWithSynchronousCommitOn(string fsync, string fullPageWrites)
        {
            var container = new Testcontainers.PostgreSql.PostgreSqlBuilder("postgres:16-alpine")
                .WithCommand("-c", fsync, "-c", "synchronous_commit=on", "-c", fullPageWrites)
                .Build();
            await container.StartAsync();
            try
            {
                await Assert.ThrowsAsync<DispatchStoreSelfCheckException>(() =>
                    DispatchStoreProvider.Postgres(container.GetConnectionString()).OpenAsync(CancellationToken.None));
            }
            finally
            {
                await container.DisposeAsync();
            }
        }

        [Fact]
        public async Task StoreIdentityIsReadableByAnOrdinaryApplicationRole()
        {
            await using var env = await NewEnvAsync();
            var database = new NpgsqlConnectionStringBuilder(env.ConnectionString).Database;
            var role = "dd_app_" + Guid.NewGuid().ToString("N")[..8];
            await using (var admin = new NpgsqlConnection(env.ConnectionString))
            {
                await admin.OpenAsync();
                await using var command = admin.CreateCommand();
                command.CommandText = $"CREATE ROLE {role} LOGIN PASSWORD 'pw' NOSUPERUSER NOCREATEDB NOCREATEROLE; " +
                                      $"GRANT CONNECT ON DATABASE {database} TO {role};";
                await command.ExecuteNonQueryAsync();
            }

            var appCs = new NpgsqlConnectionStringBuilder(env.ConnectionString) { Username = role, Password = "pw" }.ToString();
            var provider = DispatchStoreProvider.Postgres(appCs);
            await using var connection = await provider.OpenAsync(CancellationToken.None);
            await using var tx = await provider.BeginAsync(connection, CancellationToken.None);
            var asApp = await provider.ReadStoreIdentityAsync(connection, tx, CancellationToken.None);
            var stored = await env.TextAsync("SELECT identity_hash FROM orchestrator_store_compat WHERE id = 1;");
            Assert.Equal(stored, asApp);
        }

        [Fact]
        public async Task ConcurrentJoblessAdmissionWithOneOperationIdIsSerializedAndReplays()
        {
            await using var env = await NewEnvAsync();
            var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = 0;
            env.Hooks.OnPoint = async (t, p, ct) =>
            {
                if (t == "T1" && p == DispatchHookPoint.BeforeCommit && Interlocked.Exchange(ref first, 1) == 0)
                {
                    locked.SetResult();
                    await release.Task;
                }
            };

            var request = new AdmitRequest("op-same", "svc:portal", "adhoc", DispatchTestEnvironment.Script, TenantKey: "tenant-a",
                AdhocKind: "portal-report", OccurrenceLeaseOwner: "owner-a", OccurrenceLeaseUs: DispatchTestEnvironment.LeaseUs);
            var a = Task.Run(() => env.Store.AdmitAsync(request, env.Node));
            await locked.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var b = Task.Run(() => env.Store.AdmitAsync(request, env.Node));
            await WaitForLockWaiterAsync(env.ConnectionString);
            release.SetResult();
            var results = await Task.WhenAll(a, b);

            // The second admission waits on the authority row, then sees the committed operation and
            // replays it; it never creates a second occurrence.
            Assert.Single(results, r => r.Kind == DispatchOutcomeKind.Acknowledged);
            Assert.Single(results, r => r.Kind == DispatchOutcomeKind.Replayed);
            Assert.Equal(results[0].Value, results[1].Value);
            Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM occurrences WHERE adhoc_kind = 'portal-report';"));
        }

        [Fact]
        public async Task DdB_CompletionThatCommitsAfterARegistrationIsDeliveredWhateverItsClock()
        {
            await using var env = await NewEnvAsync();
            var job = await env.CreateJobAsync("ddb-outbox-late-commit");
            var fence = await env.LeaseAsync(job);
            var admit = await env.AdmitAsync(job, fence);
            var grant = await env.AuthorizeAsync(admit.AttemptId);
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            env.Hooks.OnPoint = async (t, p, ct) =>
            {
                if (t == "T7" && p == DispatchHookPoint.BeforeCommit)
                {
                    paused.SetResult();
                    await release.Task;
                }
            };

            // The resolution has read its clock and written its completion, but not committed, when the
            // consumer registers. It commits afterwards and must still be delivered.
            var resolution = Task.Run(() => env.Store.RecordTerminalAsync(grant.AttemptId, TerminalEvidenceClass.Tte1Success, new string('e', 64)));
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(DispatchOutcomeKind.Acknowledged, (await env.Store.RegisterConsumerAsync("late-consumer")).Kind);
            release.SetResult();
            Assert.Equal(DispatchOutcomeKind.Acknowledged, (await resolution).Kind);
            env.Hooks.OnPoint = null;

            var read = await env.Store.ReadUnacknowledgedAsync("late-consumer");
            Assert.Equal(DispatchOutcomeKind.Replayed, read.Kind);
            Assert.Equal(admit.AttemptId, Assert.Single(read.Value!).CompletionId);
            Assert.True(await env.CountAsync("SELECT resolved_at_us FROM completion_outbox;")
                        < await env.CountAsync("SELECT registered_at_us FROM completion_consumers WHERE consumer_id = 'late-consumer';"),
                "The completion's clock must precede the registration for this case to mean anything.");
        }
    }
}
