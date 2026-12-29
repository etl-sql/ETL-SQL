using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// The database that a test's environment uses. It is a new SQLite file unless the test class runs on PostgreSQL. Every
/// such class says so in its constructor, and the choice follows that one test.
/// </summary>
internal static class DispatchTestBackend
{
    private static readonly AsyncLocal<PostgresDispatchFixture?> Postgres = new();

    public static void Use(PostgresDispatchFixture postgres) => Postgres.Value = postgres;

    public static async Task<DispatchTestEnvironment> NewEnvironmentAsync()
    {
        if (Postgres.Value is { } postgres) return await postgres.NewEnvironmentAsync();
        var path = Path.Combine(Path.GetTempPath(), $"etlsql_so_{Guid.NewGuid():N}.db");
        var connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        return await DispatchTestEnvironment.CreateAsync(connection, new SqliteOrchestratorDialect(connection),
            DispatchStoreProvider.Sqlite(connection), () => SqliteFiles.DeleteAsync(path));
    }
}

/// <summary>One PostgreSQL container for every class below. Their tests run one at a time.</summary>
[CollectionDefinition(Name)]
public sealed class PostgresHostedRuns : ICollectionFixture<PostgresDispatchFixture>
{
    public const string Name = "hosted runs on PostgreSQL";
}

[Trait("Category", "Integration")]
[Collection(PostgresHostedRuns.Name)]
public sealed class PostgresBundleServiceOperationTests : BundleServiceOperationTests
{
    public PostgresBundleServiceOperationTests(PostgresDispatchFixture postgres) => DispatchTestBackend.Use(postgres);
}

[Trait("Category", "Integration")]
[Collection(PostgresHostedRuns.Name)]
public sealed class PostgresConnectionServiceOperationTests : ConnectionServiceOperationTests
{
    public PostgresConnectionServiceOperationTests(PostgresDispatchFixture postgres) => DispatchTestBackend.Use(postgres);
}

[Trait("Category", "Integration")]
[Collection(PostgresHostedRuns.Name)]
public sealed class PostgresHostedServiceOperationTests : HostedServiceOperationTests
{
    public PostgresHostedServiceOperationTests(PostgresDispatchFixture postgres) => DispatchTestBackend.Use(postgres);

    [Fact]
    public async Task TheseTests_UsePostgres()
    {
        await using var env = await DispatchTestBackend.NewEnvironmentAsync();
        Assert.Equal(DispatchProviderKind.Postgres, env.Provider.Kind);
    }
}

[Trait("Category", "Integration")]
[Collection(PostgresHostedRuns.Name)]
public sealed class PostgresJobServiceOperationTests : JobServiceOperationTests
{
    public PostgresJobServiceOperationTests(PostgresDispatchFixture postgres) => DispatchTestBackend.Use(postgres);
}

[Trait("Category", "Integration")]
[Collection(PostgresHostedRuns.Name)]
public sealed class PostgresLineageServiceOperationTests : LineageServiceOperationTests
{
    public PostgresLineageServiceOperationTests(PostgresDispatchFixture postgres) => DispatchTestBackend.Use(postgres);
}

[Trait("Category", "Integration")]
[Collection(PostgresHostedRuns.Name)]
public sealed class PostgresRunRecordServiceOperationTests : RunRecordServiceOperationTests
{
    public PostgresRunRecordServiceOperationTests(PostgresDispatchFixture postgres) => DispatchTestBackend.Use(postgres);
}

[Trait("Category", "Integration")]
[Collection(PostgresHostedRuns.Name)]
public sealed class PostgresServiceOperationSessionTests : ServiceOperationSessionTests
{
    public PostgresServiceOperationSessionTests(PostgresDispatchFixture postgres) => DispatchTestBackend.Use(postgres);
}

[Trait("Category", "Integration")]
[Collection(PostgresHostedRuns.Name)]
public sealed class PostgresColdJobDispatcherTests : ColdJobDispatcherTests
{
    public PostgresColdJobDispatcherTests(PostgresDispatchFixture postgres) => DispatchTestBackend.Use(postgres);
}
