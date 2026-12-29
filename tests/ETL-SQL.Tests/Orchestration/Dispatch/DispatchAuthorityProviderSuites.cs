using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>durable dispatch conformance on a real SQLite file (default lane; no Docker).</summary>
    public sealed class SqliteDispatchAuthorityTests : DispatchAuthorityConformanceTests
    {
        private protected override async Task<DispatchTestEnvironment> NewEnvironmentAsync(bool activate = true)
        {
            var path = Path.Combine(Path.GetTempPath(), $"etlsql_dd_{Guid.NewGuid():N}.db");
            var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
            return await DispatchTestEnvironment.CreateAsync(connectionString, new SqliteOrchestratorDialect(connectionString),
                DispatchStoreProvider.Sqlite(connectionString), () => SqliteFiles.DeleteAsync(path), activate);
        }

        private protected override IOrchestratorStoreDialect DialectFor(DispatchTestEnvironment env) =>
            new SqliteOrchestratorDialect(env.ConnectionString);
    }

    internal static class SqliteFiles
    {
        public static Task DeleteAsync(string path)
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                try
                {
                    if (File.Exists(file)) File.Delete(file);
                }
                catch (IOException ex)
                {
                    // Temp files left behind do not affect the result; say which one so it can be removed.
                    System.Diagnostics.Trace.TraceWarning($"durable dispatch test temp file not deleted: {file}: {ex.Message}");
                }
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>One PostgreSQL 16 container per test class; each test gets a fresh database.</summary>
    public sealed class PostgresDispatchFixture : IAsyncLifetime
    {
        // The Testcontainers module starts PostgreSQL with fsync, synchronous_commit and full_page_writes
        // off for speed. The dispatch provider refuses that (fail-closed), so this fixture restores the
        // durable server settings; later -c options override the module's.
        private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:16-alpine")
            .WithCommand("-c", "fsync=on", "-c", "synchronous_commit=on", "-c", "full_page_writes=on")
            .Build();

        public string AdminConnectionString => _container.GetConnectionString();

        public Task InitializeAsync() => _container.StartAsync();

        public Task DisposeAsync() => _container.DisposeAsync().AsTask();

        public async Task<string> CreateDatabaseAsync()
        {
            var name = "dd_" + Guid.NewGuid().ToString("N");
            await using (var connection = new NpgsqlConnection(AdminConnectionString))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = $"CREATE DATABASE {name};";
                await command.ExecuteNonQueryAsync();
            }

            return new NpgsqlConnectionStringBuilder(AdminConnectionString) { Database = name }.ToString();
        }

        internal async Task<DispatchTestEnvironment> NewEnvironmentAsync(bool activate = true)
        {
            var connectionString = await CreateDatabaseAsync();
            return await DispatchTestEnvironment.CreateAsync(connectionString, new NpgsqlOrchestratorDialect(connectionString),
                DispatchStoreProvider.Postgres(connectionString), () =>
                {
                    // Each test has its own database: close its idle pooled connections, or the shared container
                    // runs out of connection slots (53300) once the class passes ~90 tests.
                    using var pooled = new NpgsqlConnection(connectionString);
                    NpgsqlConnection.ClearPool(pooled);
                    return Task.CompletedTask;
                }, activate);
        }
    }

    /// <summary>Durable dispatch conformance on a real PostgreSQL server (Integration lane; Docker).</summary>
    [Trait("Category", "Integration")]
    public sealed class PostgresDispatchAuthorityTests : DispatchAuthorityConformanceTests, IClassFixture<PostgresDispatchFixture>
    {
        private readonly PostgresDispatchFixture _fixture;

        public PostgresDispatchAuthorityTests(PostgresDispatchFixture fixture) => _fixture = fixture;

        private protected override Task<DispatchTestEnvironment> NewEnvironmentAsync(bool activate = true) => _fixture.NewEnvironmentAsync(activate);

        private protected override IOrchestratorStoreDialect DialectFor(DispatchTestEnvironment env) =>
            new NpgsqlOrchestratorDialect(env.ConnectionString);

        /// <summary>Proves the second claim is really waiting on the job-row lock before the first is released.</summary>
        private protected override async Task WaitForLockWaiterAsync(DispatchTestEnvironment env)
        {
            var database = new NpgsqlConnectionStringBuilder(env.ConnectionString).Database;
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

            throw new TimeoutException("The second transaction never waited on the job lock.");
        }
    }
}
