using System;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Npgsql;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Record 42b §3 AST-DD2-08 item 4: retiring a store credential ends its established sessions, not only new logins,
/// and is complete only when none remain.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresStoreRoleRetirementTests(PostgresDispatchFixture fixture) : IClassFixture<PostgresDispatchFixture>
{
    private const string Password = "retire-me-0";

    private async Task<DispatchTestEnvironment> NewEnvironmentAsync()
    {
        var connectionString = await fixture.CreateDatabaseAsync();
        return await DispatchTestEnvironment.CreateAsync(connectionString, new NpgsqlOrchestratorDialect(connectionString),
            DispatchStoreProvider.Postgres(connectionString), () =>
            {
                using var pooled = new NpgsqlConnection(connectionString);
                NpgsqlConnection.ClearPool(pooled);
                return Task.CompletedTask;
            });
    }

    private async Task<string> CreateRoleAsync()
    {
        var role = "dd_old_" + Guid.NewGuid().ToString("N")[..12];
        await using var admin = new NpgsqlConnection(fixture.AdminConnectionString);
        await admin.OpenAsync();
        await using var command = admin.CreateCommand();
        command.CommandText = $"CREATE ROLE {role} LOGIN PASSWORD '{Password}';";
        await command.ExecuteNonQueryAsync();
        return role;
    }

    private string ConnectionAs(string role, string database) =>
        new NpgsqlConnectionStringBuilder(fixture.AdminConnectionString) { Username = role, Password = Password, Database = database, Pooling = false }.ToString();

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task RetiringARoleEndsItsSessionsRefusesNewLoginsAndAdvancesTheGeneration()
    {
        await using var env = await NewEnvironmentAsync();
        var role = await CreateRoleAsync();
        var database = new NpgsqlConnectionStringBuilder(env.ConnectionString).Database!;
        await using var established = new NpgsqlConnection(ConnectionAs(role, database));
        await established.OpenAsync();
        Assert.Equal(1, await ScalarAsync(established, "SELECT 1;"));
        var before = await env.CountAsync("SELECT authority_generation FROM orchestrator_store_compat WHERE id = 1;");

        var retired = await env.Store.RetireStoreRoleAsync(role, "operator", "fenced primary");

        Assert.True(retired.Kind == DispatchOutcomeKind.Acknowledged, retired + " " + retired.Error);
        Assert.Equal(1, retired.Value!.SessionsTerminated);
        Assert.Equal(before + 1, retired.Value.Generation);
        await Assert.ThrowsAnyAsync<Exception>(() => ScalarAsync(established, "SELECT 1;"));
        await using var fresh = new NpgsqlConnection(ConnectionAs(role, database));
        var login = await Assert.ThrowsAsync<PostgresException>(() => fresh.OpenAsync());
        Assert.Equal("28000", login.SqlState);
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind = 'CREDENTIAL-NOLOGIN';"));
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind = 'CREDENTIAL-RETIRE';"));
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind = 'CREDENTIAL-RETIRE-INCOMPLETE';"));
    }

    // A pass that fails after NOLOGIN committed: the old credential stays fenced (no login, grants unusable), and the
    // end is recorded as incomplete with why, never as a retirement.
    [Fact]
    public async Task AFailedSessionPassIsRecordedIncompleteAndLeavesTheCredentialFenced()
    {
        await using var env = await NewEnvironmentAsync();
        var role = await CreateRoleAsync();
        var database = new NpgsqlConnectionStringBuilder(env.ConnectionString).Database!;
        await using var established = new NpgsqlConnection(ConnectionAs(role, database));
        await established.OpenAsync();
        var job = await env.CreateJobAsync("retire-incomplete");
        var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
        var before = await env.CountAsync("SELECT authority_generation FROM orchestrator_store_compat WHERE id = 1;");
        env.Store.BeforeSessionPass = _ => throw new InvalidOperationException("store connection lost");

        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Store.RetireStoreRoleAsync(role, "operator", "fenced primary"));

        env.Store.BeforeSessionPass = null;
        Assert.Equal(before + 1, await env.CountAsync("SELECT authority_generation FROM orchestrator_store_compat WHERE id = 1;"));
        await using var fresh = new NpgsqlConnection(ConnectionAs(role, database));
        Assert.Equal("28000", (await Assert.ThrowsAsync<PostgresException>(() => fresh.OpenAsync())).SqlState);
        var grant = await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer("r1", "n#1", null), env.Node);
        await env.ExecuteIfGrantedAsync(grant);
        Assert.Equal(DispatchOutcomeKind.Refused, grant.Kind);
        Assert.Equal(0, await env.EffectCountAsync());
        Assert.Equal(1, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind = 'CREDENTIAL-NOLOGIN';"));
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind = 'CREDENTIAL-RETIRE';"));
        var detail = await env.TextAsync("SELECT details FROM reconciliation_dispositions WHERE kind = 'CREDENTIAL-RETIRE-INCOMPLETE';");
        Assert.Equal($"role={role};terminated=0;generation={before + 1};problem=InvalidOperationException", detail);
        // Nothing claimed the established session ended, and it did not: the record says terminated=0.
        Assert.Equal(1, await ScalarAsync(established, "SELECT 1;"));
    }

    // Cancelled mid-way: the store reports the cancelled pass as an outcome, not a throw. The retirement is refused as not
    // proven and the incomplete record is still written (it is not cancellable), naming the cancellation.
    [Fact]
    public async Task ACancelledRetirementIsStillRecordedIncomplete()
    {
        await using var env = await NewEnvironmentAsync();
        var role = await CreateRoleAsync();
        using var cancel = new System.Threading.CancellationTokenSource();
        env.Store.BeforeSessionPass = _ => { cancel.Cancel(); return Task.CompletedTask; };

        var retired = await env.Store.RetireStoreRoleAsync(role, "operator", "fenced primary", ct: cancel.Token);

        env.Store.BeforeSessionPass = null;
        Assert.Equal(DispatchOutcomeKind.Refused, retired.Kind);
        Assert.Equal(DispatchCodes.SessionsRemain, retired.Code);
        var detail = await env.TextAsync("SELECT details FROM reconciliation_dispositions WHERE kind = 'CREDENTIAL-RETIRE-INCOMPLETE';");
        Assert.StartsWith($"role={role};terminated=0;generation=", detail);
        Assert.Contains(";problem=", detail);
        Assert.DoesNotContain(";problem=SESSIONS_REMAIN", detail);
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind = 'CREDENTIAL-RETIRE';"));
    }

    [Fact]
    public async Task TheStoresOwnRoleAndMalformedNamesAreRefused()
    {
        await using var env = await NewEnvironmentAsync();
        var own = new NpgsqlConnectionStringBuilder(env.ConnectionString).Username!;

        Assert.Equal(DispatchCodes.RoleInvalid, (await env.Store.RetireStoreRoleAsync(own, "operator", "mistake")).Code);
        Assert.Equal(DispatchCodes.RoleInvalid, (await env.Store.RetireStoreRoleAsync("x\"; DROP ROLE postgres; --", "operator", "probe")).Code);
        Assert.Equal(DispatchCodes.NotFound, (await env.Store.RetireStoreRoleAsync("dd_no_such_role", "operator", "typo")).Code);
        Assert.Equal(DispatchCodes.AcknowledgementRequired, (await env.Store.RetireStoreRoleAsync("dd_role", "operator", " ")).Code);
        Assert.Equal(0, await env.CountAsync("SELECT COUNT(*) FROM reconciliation_dispositions WHERE kind LIKE 'CREDENTIAL-%';"));
    }
}

/// <summary>SQLite has no store roles: retirement is refused, and the file's access is retired by the host.</summary>
public sealed class SqliteStoreRoleRetirementTests
{
    [Fact]
    public async Task RoleRetirementIsUnsupportedOnSqlite()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql_dd_{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        await using var env = await DispatchTestEnvironment.CreateAsync(connectionString, new SqliteOrchestratorDialect(connectionString),
            DispatchStoreProvider.Sqlite(connectionString), () => SqliteFiles.DeleteAsync(path));

        Assert.Equal(DispatchCodes.ProviderUnsupported, (await env.Store.RetireStoreRoleAsync("dd_role", "operator", "retire")).Code);
    }
}
