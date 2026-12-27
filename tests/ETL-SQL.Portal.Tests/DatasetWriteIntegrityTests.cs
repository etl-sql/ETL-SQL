using System.Data.Common;
using System.Reflection;
using ETL_SQL.App;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;

namespace ETL_SQL.Portal.Tests;

[Trait("Category", "Portal")]
public sealed class DatasetWriteIntegritySqliteTests : DatasetWriteIntegrityContract
{
    protected override Task<string> StartDatabaseAsync(string root) =>
        Task.FromResult($"Data Source={Path.Combine(root, "portal.db")};Pooling=False;Default Timeout=30");

    protected override DbContextOptionsBuilder<PortalDbContext> Configure(string connection) =>
        new DbContextOptionsBuilder<PortalDbContext>().UseSqlite(connection);
}

[Trait("Category", "Integration")]
public sealed class DatasetWriteIntegrityPostgresTests : DatasetWriteIntegrityContract, IClassFixture<DatasetPostgresFixture>
{
    private readonly DatasetPostgresFixture _fixture;

    public DatasetWriteIntegrityPostgresTests(DatasetPostgresFixture fixture) => _fixture = fixture;

    protected override Task<string> StartDatabaseAsync(string root) => _fixture.NewDatabaseAsync();

    protected override DbContextOptionsBuilder<PortalDbContext> Configure(string connection) =>
        new DbContextOptionsBuilder<PortalDbContext>().UseNpgsql(
            connection, provider => provider.MigrationsAssembly(PortalDatabase.PostgresMigrationsAssembly));
}

/// <summary>One PostgreSQL container for the class; each test gets its own database.</summary>
public sealed class DatasetPostgresFixture : IAsyncLifetime
{
    /// <summary>A disposable server to use instead, where the tests cannot start a container themselves.</summary>
    private static readonly string? Existing = Environment.GetEnvironmentVariable("ETLSQL_TEST_POSTGRES");
    private readonly PostgreSqlContainer? _postgres =
        Existing is null ? new PostgreSqlBuilder("postgres:16-alpine").Build() : null;

    private string Server => Existing ?? _postgres!.GetConnectionString();

    public Task InitializeAsync() => _postgres?.StartAsync() ?? Task.CompletedTask;

    public Task DisposeAsync() => _postgres?.DisposeAsync().AsTask() ?? Task.CompletedTask;

    public async Task<string> NewDatabaseAsync()
    {
        var name = "t" + Guid.NewGuid().ToString("N");
        await using var connection = new Npgsql.NpgsqlConnection(Server);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE {name}";
        await command.ExecuteNonQueryAsync();
        return new Npgsql.NpgsqlConnectionStringBuilder(Server) { Database = name, Pooling = false }.ConnectionString;
    }
}

/// <summary>
/// A dataset's file and its catalog row must always describe the same data, whatever else writes at
/// the same time. Each test runs the real statement and the real rotation, and stops one of them at
/// a chosen point to let the other one finish. Generation N of the data is N rows that all hold N.
/// </summary>
public abstract class DatasetWriteIntegrityContract : IAsyncLifetime
{
    protected const string Name = "&sales";
    private string _root = Path.Combine(Path.GetTempPath(), $"ds_integrity_{Guid.NewGuid():N}");
    private string _connection = "";
    private bool _shared;

    protected abstract Task<string> StartDatabaseAsync(string root);
    protected abstract DbContextOptionsBuilder<PortalDbContext> Configure(string connection);

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _connection = await StartDatabaseAsync(_root);
        await using var db = Db();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    // ── Rotation interrupted by a writer ─────────────────────────────────────

    public static TheoryData<string, string, bool> RotationStages()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var stage in new[] { "read", "read2", "switch", "switched" })
            foreach (var key in new[] { "v1", "v2" })
                foreach (var shared in new[] { false, true })
                    data.Add(stage, key, shared);
        return data;
    }

    [Theory]
    [MemberData(nameof(RotationStages))]
    public async Task RefreshDuringRotation_KeepsTheRefreshedData(string stage, string refreshKey, bool shared)
    {
        _shared = shared;
        await CreateAsync(1);
        await SetSourceAsync(2);

        var result = await RotateAsync(new CommandHook(stage, () => RunAsync($"REFRESH DATASET {Name};", refreshKey)));

        Assert.Empty(result.FailedDatasets);
        await AssertGenerationAsync(2);

        await RotateAsync();
        Assert.Equal("v2", (await RowAsync()).AtRestKeyVersion);
        await AssertGenerationAsync(2);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("read2")]
    [InlineData("switch")]
    public async Task ReplaceDuringRotation_KeepsTheNewData(string stage)
    {
        await CreateAsync(1);

        await RotateAsync(new CommandHook(stage,
            () => RunAsync($"CREATE OR REPLACE DATASET {Name} AS ({Source(3)});", "v1")));

        await AssertGenerationAsync(3);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("read2")]
    [InlineData("switch")]
    public async Task DeleteDuringRotation_StaysDeletedAndIsNotAFailure(string stage)
    {
        await CreateAsync(1);

        var result = await RotateAsync(new CommandHook(stage, async () =>
        {
            await using var db = Db();
            await Registry(db, Config("v1")).Delete(Name);
        }));

        Assert.Empty(result.FailedDatasets);
        await using var check = Db();
        Assert.Equal(0, await check.Datasets.CountAsync());
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("switched")]
    public async Task RotationWhoseDatabaseCallFails_LeavesAReadableDataset(string stage)
    {
        await CreateAsync(1);

        await RotateAsync(new CommandHook(stage, () => throw new TimeoutException("Injected database failure.")));

        await AssertGenerationAsync(1);
        await RotateAsync();
        Assert.Equal("v2", (await RowAsync()).AtRestKeyVersion);
        await AssertGenerationAsync(1);
    }

    // ── A refresh interrupted by something else ──────────────────────────────

    [Theory]
    [InlineData("CanRefreshAsync", "v1", false)]
    [InlineData("CanRefreshAsync", "v2", true)]
    [InlineData("RegisterOrUpdate", "v1", false)]
    [InlineData("RegisterOrUpdate", "v1", true)]
    [InlineData("RegisterOrUpdate", "v2", false)]
    [InlineData("RegisterOrUpdate", "v2", true)]
    public async Task RotationDuringRefresh_KeepsTheRefreshedData(string before, string refreshKey, bool shared)
    {
        _shared = shared;
        await CreateAsync(1);
        await SetSourceAsync(2);

        await RunAsync($"REFRESH DATASET {Name};", refreshKey, new CallHook(before, () => RotateAsync()));

        await AssertGenerationAsync(2);
        await RotateAsync();
        await AssertGenerationAsync(2);
    }

    [Fact]
    public async Task OlderRefresh_IsRefusedAndDoesNotReplaceANewerOne()
    {
        await CreateAsync(1);
        await SetSourceAsync(2);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync($"REFRESH DATASET {Name};", "v1",
            new CallHook("RegisterOrUpdate", async () =>
            {
                await SetSourceAsync(3);
                await RunAsync($"REFRESH DATASET {Name};", "v1");
            })));

        Assert.Contains("run it again", error.Message, StringComparison.OrdinalIgnoreCase);
        await AssertGenerationAsync(3);
    }

    [Fact]
    public async Task RefreshDuringAnEdit_DoesNotUndoTheEdit()
    {
        await CreateAsync(1);
        await SetSourceAsync(2);

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync($"REFRESH DATASET {Name};", "v1",
            new CallHook("RegisterOrUpdate", async () =>
            {
                await using var db = Db();
                var row = await db.Datasets.SingleAsync();
                Assert.True(OptimisticConcurrency.Prepare(db, row, row.Version));
                row.Ttl = "7d";
                await db.SaveChangesAsync();
            })));

        Assert.Equal("7d", (await RowAsync()).Ttl);
        await AssertGenerationAsync(1);
    }

    [Fact]
    public async Task RefreshOfADatasetDeletedMeanwhile_DoesNotBringItBack()
    {
        await CreateAsync(1);

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync($"REFRESH DATASET {Name};", "v1",
            new CallHook("RegisterOrUpdate", async () =>
            {
                await using var db = Db();
                await Registry(db, Config("v1")).Delete(Name);
            })));

        await using var check = Db();
        Assert.Equal(0, await check.Datasets.CountAsync());
    }

    [Fact]
    public async Task RefreshWhoseDatabaseReplyIsLost_LeavesFileAndRowInStep()
    {
        await CreateAsync(1);
        await SetSourceAsync(2);

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync($"REFRESH DATASET {Name};", "v1",
            command: new CommandHook("switched", () => throw new TimeoutException("Injected lost reply."), fails: true)));

        // The row was committed before the reply was lost, so it must describe a file that is there.
        await AssertGenerationAsync(2);
    }

    [Fact]
    public async Task RefreshWhoseDatabaseCallFails_KeepsThePreviousData()
    {
        await CreateAsync(1);
        await SetSourceAsync(2);

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync($"REFRESH DATASET {Name};", "v1",
            command: new CommandHook("switch", () => throw new TimeoutException("Injected database failure."))));

        await AssertGenerationAsync(1);
    }

    [Fact]
    public async Task LongLivedRegistry_SeesWhatOthersWrote()
    {
        await CreateAsync(1);
        await using var db = Db();
        var registry = Registry(db, Config("v2"));
        var first = await registry.Lookup(Name, "IsAdmin=true");
        await RotateAsync();

        var second = await registry.Lookup(Name, "IsAdmin=true");

        Assert.Equal("v1", first!.AtRestKeyVersion);
        Assert.Equal("v2", second!.AtRestKeyVersion);
        Assert.Equal((await RowAsync()).ParquetFilePath, second.ParquetFilePath);
    }

    [Fact]
    public async Task MarkingStaleAfterARefresh_IsNotRefusedAndKeepsTheData()
    {
        await CreateAsync(1);
        await SetSourceAsync(2);
        await using var db = Db();
        var tracked = await db.Datasets.SingleAsync();
        await RunAsync($"REFRESH DATASET {Name};", "v1");

        await Registry(db, Config("v1")).SetStale(tracked.Name);

        Assert.Null((await RowAsync()).LastRefresh);
        await AssertGenerationAsync(2);
    }

    // ── Readers ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task ReaderThatLookedUpTheDatasetEarlier_CanStillReadIt()
    {
        await CreateAsync(1);
        var before = await RowAsync();
        await SetSourceAsync(2);
        await RunAsync($"REFRESH DATASET {Name};", "v1");
        await RotateAsync();

        await AssertFileAsync(before, 1);
        await AssertGenerationAsync(2);
    }

    // ── Create and publish ───────────────────────────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OverlappingCreates_KeepTheOneThatFinishedFirst(int registerCall)
    {
        // Two report runs that define the same dataset: the second to finish keeps its own rows for
        // its own report and must not blank, delete or replace what the first one stored.
        var sql = $"CREATE OR ALTER DATASET {Name} AS ({Source(2)});";
        var stored = default(Dataset);

        await RunAsync(sql, "v1", new CallHook("RegisterOrUpdate", async () =>
        {
            await RunAsync(sql, "v1");
            stored = await RowAsync();
        }, registerCall));

        await AssertGenerationAsync(2);
        Assert.Equal(stored!.ParquetFilePath, (await RowAsync()).ParquetFilePath);
    }

    [Theory]
    [InlineData("RegisterOrUpdate", 1)]
    [InlineData("RegisterOrUpdate", 2)]
    [InlineData("BuildDatasetFilePath|NewDatasetFilePath", 1)]
    public async Task CreateThatFails_DoesNotDeleteAnotherRunsDataset(string before, int call)
    {
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(
            $"CREATE DATASET {Name} AS ({Source(1)});", "v1", new CallHook(before, async () =>
            {
                await RunAsync($"CREATE OR ALTER DATASET {Name} AS ({Source(2)});", "v1");
                throw new IOException("Injected failure after the other run finished.");
            }, call)));

        await AssertGenerationAsync(2);
    }

    [Fact]
    public async Task CreateWhoseQueryStartedBeforeARefresh_DoesNotReplaceTheRefreshedData()
    {
        await CreateAsync(1);
        await SetSourceAsync(2);

        // The definition changes too, so there is nothing safe to keep silently: it is refused.
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(
            $"CREATE OR ALTER DATASET {Name} AS ({Source(3)});", "v1",
            new CallHook("RegisterOrUpdate", () => RunAsync($"REFRESH DATASET {Name};", "v1"))));

        await AssertGenerationAsync(2);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task PublishOverlappingACreate_IsRefusedAndKeepsTheCreatedData(int registerCall)
    {
        await using (var db = Db())
        {
            db.Users.Add(new PortalUser { UserName = "owner", Email = "owner@synthetic.test" });
            await db.SaveChangesAsync();
            db.Folders.Add(new Folder { Name = "Imports", Path = "/imports", OwnerId = (await db.Users.SingleAsync()).Id });
            await db.SaveChangesAsync();
        }
        var portable = Path.Combine(_root, "portable.etlds");
        var plain = Path.Combine(_root, "plain.bin");
        await File.WriteAllTextAsync(plain, "SYNTH_SEC_MARKER_001");
        await Password("synthetic-transport").EncryptFileAsync(plain, portable);

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(
            $"PUBLISH DATASET {Name} FROM '{portable.Replace('\\', '/')}' INTO '/imports' " +
            "ENCRYPT = PASSWORD PASSWORD = 'synthetic-transport';", "v1",
            new CallHook("RegisterOrUpdate",
                () => RunAsync($"CREATE OR ALTER DATASET {Name} AS ({Source(2)});", "v1"), registerCall)));

        await AssertGenerationAsync(2);
    }

    // ── Everything at once ───────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentRefreshesRotationsAndReads_AlwaysAgree(bool shared)
    {
        _shared = shared;
        await CreateAsync(1);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var generation = 1;
        var completed = 1;
        var refreshes = 0;
        var reads = 0;

        var refresher = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var next = ++generation % 20 + 1;
                await SetSourceAsync(next);
                await RunAsync($"REFRESH DATASET {Name};", refreshes % 2 == 0 ? "v1" : "v2");
                completed = next;
                refreshes++;
            }
        });
        var rotator = Task.Run(async () =>
        {
            var target = "v2";
            while (!stop.IsCancellationRequested)
            {
                await RotateAsync(target: target);
                target = target == "v2" ? "v1" : "v2";
            }
        });
        var reader = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var row = await RowAsync();
                await AssertFileAsync(row, row.RowCount);
                reads++;
            }
        });

        await Task.WhenAll(refresher, rotator, reader).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(refreshes > 2 && reads > 2, $"{refreshes} refreshes, {reads} reads");
        await AssertGenerationAsync(completed);
    }

    // ── The narrowest windows ────────────────────────────────────────────────

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task RotationJustBeforeARefreshIsStored_LeavesTheRightKeyVersion(string refreshKey)
    {
        await CreateAsync(1);
        await SetSourceAsync(2);

        await RunAsync($"REFRESH DATASET {Name};", refreshKey, command: new CommandHook("switch", () => RotateAsync()));

        Assert.Equal(refreshKey, (await RowAsync()).AtRestKeyVersion);
        await AssertGenerationAsync(2);
    }

    [Fact]
    public async Task EditDuringRotation_KeepsBothTheEditAndTheNewKey()
    {
        await CreateAsync(1);

        await RotateAsync(new CommandHook("switch", async () =>
        {
            await using var db = Db();
            var row = await db.Datasets.SingleAsync();
            Assert.True(OptimisticConcurrency.Prepare(db, row, row.Version));
            row.Ttl = "7d";
            await db.SaveChangesAsync();
        }));

        var stored = await RowAsync();
        Assert.Equal(("7d", "v2"), (stored.Ttl, stored.AtRestKeyVersion));
        await AssertGenerationAsync(1);
    }

    [Fact]
    public async Task DatasetThatKeepsChanging_IsReportedAndStaysReadable()
    {
        await CreateAsync(1);
        var changes = 0;
        var config = Config("v2");
        await using var db = Db(new CommandHook("switch", async () =>
        {
            await SetSourceAsync(++changes % 5 + 1);
            await RunAsync($"REFRESH DATASET {Name};", "v1");
        }, repeat: true));

        var result = await new DatasetAtRestKeyRotationService(
            db, config, NullLogger<DatasetAtRestKeyRotationService>.Instance).RotateAsync();

        Assert.Equal([Name], result.FailedDatasets);
        Assert.Equal(5, changes);
        await AssertGenerationAsync(changes % 5 + 1);
    }

    // ── Replaced files ───────────────────────────────────────────────────────

    [Fact]
    public async Task ReplacedFiles_AreRemovedOnlyAfterTheRetentionPeriod()
    {
        await CreateAsync(1);
        await SetSourceAsync(2);
        await RunAsync($"REFRESH DATASET {Name};", "v1");
        await RotateAsync();
        Assert.Equal(3, DataFiles().Length);

        Assert.Equal(0, await SweepAsync(TimeSpan.FromMinutes(59)));
        Assert.Equal(3, DataFiles().Length);
        Assert.Equal(2, await SweepAsync(TimeSpan.FromMinutes(61)));

        Assert.Equal((await RowAsync()).ParquetFilePath, Assert.Single(DataFiles()));
        Assert.Empty(Directory.GetFiles(DatasetRoot, "*" + DatasetFileVersions.MarkerSuffix, SearchOption.AllDirectories));
        await AssertGenerationAsync(2);
    }

    [Fact]
    public async Task FileLeftByAStoppedWrite_IsMarkedFirstAndRemovedLater()
    {
        await CreateAsync(1);
        var id = (await RowAsync()).Id;
        var abandoned = DatasetFileVersions.NewPath(DatasetRoot, Name, id);
        await File.WriteAllTextAsync(abandoned, "SYNTH_SEC_MARKER_001");
        File.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddDays(-30));

        Assert.Equal(0, await SweepAsync(TimeSpan.Zero));
        Assert.True(File.Exists(abandoned));
        Assert.Equal(1, await SweepAsync(TimeSpan.FromMinutes(61)));

        Assert.False(File.Exists(abandoned));
        await AssertGenerationAsync(1);
    }

    [Fact]
    public async Task Sweep_NeverRemovesTheCurrentFileOrAnOperatorsFile()
    {
        await CreateAsync(1);
        var current = (await RowAsync()).ParquetFilePath;
        DatasetFileVersions.Supersede(current, NullLogger.Instance);
        var other = Path.Combine(DatasetRoot, "operator_export_7.parquet");
        await File.WriteAllTextAsync(other, "SYNTH_SEC_MARKER_001");

        Assert.Equal(0, await SweepAsync(TimeSpan.FromDays(30)));
        Assert.Equal(0, await SweepAsync(TimeSpan.FromDays(30)));

        Assert.True(File.Exists(other));
        Assert.False(File.Exists(current + DatasetFileVersions.MarkerSuffix));
        await AssertGenerationAsync(1);
    }

    [Fact]
    public async Task CatalogThatNamesAFileAgainBeforeRemoval_KeepsTheFile()
    {
        await CreateAsync(1);
        var first = await RowAsync();
        await SetSourceAsync(2);
        await RunAsync($"REFRESH DATASET {Name};", "v1");

        // A restored catalog names the earlier file again, after the sweep listed what is current.
        var config = Config("v1");
        await using var db = Db(new CommandHook("read", async () =>
        {
            await using var restore = Db();
            await restore.Datasets.ExecuteUpdateAsync(set => set
                .SetProperty(d => d.ParquetFilePath, first.ParquetFilePath)
                .SetProperty(d => d.RowCount, 1L));
        }));
        Assert.Equal(0, await DatasetFileVersions.SweepAsync(db, config, DateTime.UtcNow.AddHours(2), NullLogger.Instance));

        await AssertGenerationAsync(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletedDataset_LeavesNoVersionOfItsData(bool shared)
    {
        _shared = shared;
        await CreateAsync(1);
        await RunAsync($"REFRESH DATASET {Name};", "v1");
        await RotateAsync();

        await using var db = Db();
        await Registry(db, Config("v2")).Delete(Name);

        Assert.Empty(DataFiles());
    }

    [Fact]
    public async Task DeletingADataset_KeepsAFileAnotherDatasetNames()
    {
        // A restored catalog can number datasets differently from the ids in their file names.
        await CreateAsync(1);
        await using var db = Db();
        var deleted = await db.Datasets.SingleAsync();
        var kept = DatasetFileVersions.NewPath(DatasetRoot, "&other", deleted.Id);
        File.Copy(deleted.ParquetFilePath, kept);
        db.Datasets.Add(new Dataset
        {
            TenantId = deleted.TenantId,
            Name = "&other",
            FolderPath = "/",
            ParquetFilePath = kept,
            AtRestKeyVersion = "v1",
            RowCount = 1
        });
        await db.SaveChangesAsync();

        await Registry(db, Config("v1")).Delete(Name);

        Assert.Equal(kept, Assert.Single(DataFiles()));
        await AssertGenerationAsync(1);
    }

    [Fact]
    public async Task RefusedRefresh_LeavesNoExtraFile()
    {
        await CreateAsync(1);
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync($"REFRESH DATASET {Name};", "v1",
            new CallHook("RegisterOrUpdate", () => RunAsync($"REFRESH DATASET {Name};", "v1"))));

        Assert.Equal(2, DataFiles().Length); // the current file and the one it replaced
    }

    [Fact]
    public async Task StartupCleanup_KeepsARowThatWasRefreshedMeanwhile()
    {
        await CreateAsync(1);
        await SetSourceAsync(2);
        File.Delete((await RowAsync()).ParquetFilePath);

        await using var db = Db(new CommandHook("read", () => RunAsync($"REFRESH DATASET {Name};", "v1")));
        await DatasetStorageMaintenance.ReconcileAsync(db, Config("v1"), NullLogger.Instance, deepOrphanScan: true);

        await AssertGenerationAsync(2);
    }

    // ── Separate processes ───────────────────────────────────────────────────

    public static TheoryData<string, string, bool> StopPoints() => new()
    {
        // operation, point where the process is stopped, whether the new data was stored by then
        { "refresh", "CanRefreshAsync", false },
        { "refresh", "NewDatasetFilePath", false },
        { "refresh", "RegisterOrUpdate", false },
        { "refresh", "switch", false },
        { "refresh", "switched", true },
        { "rotate", "read2", false },
        { "rotate", "switch", false },
        { "rotate", "switched", true },
    };

    [Theory]
    [MemberData(nameof(StopPoints))]
    public async Task ProcessStoppedAtAnyPoint_LeavesAReadableDatasetThatOthersCanStillChange(
        string operation, string point, bool stored)
    {
        await CreateAsync(1);
        await SetSourceAsync(2);
        // Keep an idle catalog reader attached while the writer is killed. On Windows
        // this keeps SQLite's WAL mapping alive until the writer's handles are gone.
        await using var observer = Db();
        await observer.Database.OpenConnectionAsync();
        await observer.Datasets.AsNoTracking().SingleAsync();
        using var stopped = StartWorker(operation, point);
        Assert.Equal("AT " + point, await stopped.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60)));
        stopped.Kill(entireProcessTree: true);
        await stopped.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        // Reopen from scratch for every post-crash assertion.
        await observer.Database.CloseConnectionAsync();
        await WaitUntilCatalogOpensAsync($"{operation} at {point}");

        await AssertGenerationAsync(operation == "refresh" && stored ? 2 : 1);
        Assert.Equal(operation == "rotate" && stored ? "v2" : "v1", (await RowAsync()).AtRestKeyVersion);

        // Recovery: a restarted Portal cleans up, then both operations work at once (no lock is left).
        await using (var db = Db())
            await DatasetStorageMaintenance.ReconcileAsync(db, Config("v2"), NullLogger.Instance);
        await AssertGenerationAsync(operation == "refresh" && stored ? 2 : 1);
        await SetSourceAsync(3);
        await RotateAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await RunAsync($"REFRESH DATASET {Name};", "v2").WaitAsync(TimeSpan.FromSeconds(30));
        await AssertGenerationAsync(3);
        await SweepAsync(TimeSpan.Zero);
        await SweepAsync(TimeSpan.FromMinutes(61));
        Assert.Single(DataFiles());
        await AssertGenerationAsync(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeparateProcesses_NeverLoseAFinishedRefreshOrServeAMismatch(bool shared)
    {
        _shared = shared;
        await CreateAsync(1);
        // Open before the writers start so lock contention on connection setup cannot
        // consume the entire observation window. Every query still reads a fresh snapshot.
        await using var observer = Db();
        await observer.Database.OpenConnectionAsync();
        var start = (await observer.Datasets.AsNoTracking().SingleAsync()).Version;
        var workers = new[] { StartWorker("refresh-loop", "v1"), StartWorker("refresh-loop", "v2"), StartWorker("rotate-loop", "-") };
        var output = workers.Select(w => w.StandardOutput.ReadToEndAsync()).ToArray();

        var reads = 0;
        var seen = start;
        while (workers.Any(w => !w.HasExited))
        {
            var row = await observer.Datasets.AsNoTracking().SingleAsync();
            Assert.True(row.Version >= seen, "The catalog went back to an earlier version.");
            seen = row.Version;
            await AssertFileAsync(row, row.RowCount);
            reads++;
        }

        var lines = (await Task.WhenAll(output)).SelectMany(o => o.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToArray();
        Assert.All(workers, w => Assert.Equal(0, w.ExitCode));
        var done = lines.Count(l => l.StartsWith("DONE refresh", StringComparison.Ordinal));
        var rotated = lines.Count(l => l.StartsWith("DONE rotate", StringComparison.Ordinal));
        Assert.True(done > 3 && rotated > 3 && reads > 3, $"{done} refreshes, {rotated} rotations, {reads} reads");
        // Each finished refresh moves the version by exactly one, so none was overwritten unseen.
        var final = await RowAsync();
        Assert.Equal(start + done, final.Version);
        await AssertFileAsync(final, final.RowCount);
    }

    private System.Diagnostics.Process StartWorker(string operation, string argument)
    {
        var info = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        foreach (var value in new[]
                 {
                     Path.Combine(AppContext.BaseDirectory, "ETL-SQL.Portal.Tests.dll"),
                     GetType().Name, _root, _connection, _shared.ToString(), operation, argument
                 })
            info.ArgumentList.Add(value);
        return System.Diagnostics.Process.Start(info)!;
    }

    /// <summary>The entry point of a worker process started by <see cref="StartWorker"/>.</summary>
    internal static async Task<int> RunWorkerAsync(string[] args)
    {
        DatasetWriteIntegrityContract world = args[0] == nameof(DatasetWriteIntegritySqliteTests)
            ? new DatasetWriteIntegritySqliteTests()
            : new DatasetWriteIntegrityPostgresTests(null!);
        (world._root, world._connection, world._shared) = (args[1], args[2], bool.Parse(args[3]));
        var (operation, argument) = (args[4], args[5]);
        var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        Console.SetOut(TextWriter.Null); // engine messages must not mix with the protocol
        async Task Stop()
        {
            await output.WriteLineAsync("AT " + argument);
            await Task.Delay(Timeout.Infinite);
        }

        var refresh = $"REFRESH DATASET {Name};";
        var isCommand = argument is "switch" or "switched";
        var until = DateTime.UtcNow.AddSeconds(10);
        switch (operation)
        {
            case "refresh":
                await world.RunAsync(refresh, "v1", isCommand ? null : new CallHook(argument, Stop),
                    isCommand ? new CommandHook(argument, Stop, fails: true) : null);
                return 1;
            case "rotate":
                await world.RotateAsync(new CommandHook(argument, Stop));
                return 1;
            case "refresh-loop":
                for (var i = 0; DateTime.UtcNow < until; i++)
                {
                    await world.SetSourceAsync(Random.Shared.Next(1, 20));
                    try
                    {
                        await world.RunAsync(refresh, argument);
                        await output.WriteLineAsync("DONE refresh");
                    }
                    catch (Exception ex) when (ex.Message.Contains("run it again", StringComparison.Ordinal))
                    {
                        await output.WriteLineAsync("REFUSED refresh");
                    }
                }
                return 0;
            case "rotate-loop":
                // Slower databases still need four completed rotations to exercise the contract.
                var deadline = until.AddSeconds(20); // flaky-wait-budget-ok: Cap the extra time for four rotations without changing the minimum count.
                for (var i = 0; DateTime.UtcNow < until || (i < 4 && DateTime.UtcNow < deadline); i++)
                {
                    await world.RotateAsync(target: i % 2 == 0 ? "v2" : "v1");
                    await output.WriteLineAsync("DONE rotate");
                }
                return 0;
        }
        return 2;
    }

    private string DatasetRoot => Path.Combine(_root, "datasets");

    private string[] DataFiles() => Directory.GetFiles(DatasetRoot, "*.parquet", SearchOption.AllDirectories);

    private async Task<int> SweepAsync(TimeSpan later)
    {
        await using var db = Db();
        return await DatasetFileVersions.SweepAsync(db, Config("v2"), DateTime.UtcNow + later, NullLogger.Instance);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    protected static string Key(string version) =>
        Convert.ToBase64String(Enumerable.Repeat((byte)(version == "v1" ? 1 : 2), 32).ToArray());

    protected static string Source(int generation) =>
        string.Join(" UNION ALL ", Enumerable.Repeat($"SELECT {generation} AS v", generation));

    private static EncryptionOptions Password(string value) =>
        EncryptionOptions.ForDatasetFile(new() { ["ENCRYPT"] = "PASSWORD", ["PASSWORD"] = value });

    protected PortalConfig Config(string current)
    {
        var config = new PortalConfig
        {
            DatasetRootPath = Path.Combine(_root, "datasets"),
            Dataset = new DatasetConfig { AtRestKey = Key(current), AtRestKeyVersion = current }
        };
        var other = current == "v1" ? "v2" : "v1";
        config.Dataset.PreviousAtRestKeys[other] = Key(other);
        config.SharedTenancy.Enabled = _shared;
        return config;
    }

    protected PortalDbContext Db(CommandHook? hook = null)
    {
        var builder = Configure(_connection);
        if (hook is not null) builder.AddInterceptors(hook);
        return new PortalDbContext(builder.Options);
    }

    private DatasetTenantScope Scope(PortalConfig config) =>
        new(config, _shared ? TenantContext.FromVerifiedCredential("tenant-alpha") : null);

    protected DatasetRegistryService Registry(PortalDbContext db, PortalConfig config)
    {
        var scope = Scope(config);
        return new DatasetRegistryService(db, NullLogger<DatasetRegistryService>.Instance, config,
            new DatasetPermissionService(db, new FolderPermissionService(db), scope), scope);
    }

    private Task CreateAsync(int generation) =>
        RunAsync($"CREATE DATASET {Name} AS ({Source(generation)});", "v1");

    /// <summary>What the next refresh will read: the source data changed, not the catalog entry.</summary>
    protected async Task SetSourceAsync(int generation)
    {
        await using var db = Db();
        await db.Datasets.ExecuteUpdateAsync(set => set.SetProperty(d => d.SourceQuery, Source(generation)));
    }

    protected async Task RunAsync(string sql, string key, CallHook? hook = null, CommandHook? command = null)
    {
        var config = Config(key);
        await using var db = Db(command);
        IDatasetRegistry registry = Registry(db, config);
        if (hook is not null) registry = hook.Wrap(registry);
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.DatasetRegistry = registry;
        evaluator.DatasetCallerContext = "IsAdmin=true";
        evaluator.DatasetAtRestKey = config.Dataset.AtRestKey;
        try
        {
            await evaluator.Evaluate(Parse(sql));
        }
        finally
        {
            Assert.True(hook?.Fired != false && command?.Fired != false, "The chosen interruption point was never reached.");
        }
    }

    protected async Task<DatasetKeyRotationResult> RotateAsync(CommandHook? hook = null, string target = "v2")
    {
        var config = Config(target);
        await using var db = Db(hook);
        var result = await new DatasetAtRestKeyRotationService(
            db, config, NullLogger<DatasetAtRestKeyRotationService>.Instance, null, Scope(config)).RotateAsync();
        Assert.True(hook?.Fired != false, "The chosen interruption point was never reached.");
        return result;
    }

    /// <summary>
    /// Windows can hold a killed process's mapping of the SQLite WAL index briefly after the process
    /// exits, and opening the catalog then fails with SQLITE_IOERR. Only that error is retried, and a
    /// catalog that stays unreadable fails the test with it. Every retry prints the extended SQLite error and
    /// the catalog files, so a hosted run shows which failure was waited out (#319).
    /// </summary>
    private Task WaitUntilCatalogOpensAsync(string stoppedAt)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        return ETL_SQL.TestSupport.LoadAwareWait.UntilAsync(
            $"the catalog to open after {stoppedAt}",
            async _ =>
            {
                try
                {
                    await RowAsync();
                    return "open";
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 10)
                {
                    var files = new DirectoryInfo(_root).GetFiles("portal.db*").Select(file => $"{file.Name}={file.Length}");
                    var state = $"extended={ex.SqliteExtendedErrorCode} after={waited.ElapsedMilliseconds}ms {string.Join(' ', files)}";
                    Console.WriteLine($"CATALOG-REOPEN {stoppedAt}: {state}");
                    return state;
                }
            },
            state => state == "open",
            TimeSpan.FromSeconds(15));
    }

    protected async Task<Dataset> RowAsync()
    {
        await using var db = Db();
        return await db.Datasets.AsNoTracking().SingleAsync();
    }

    protected async Task AssertGenerationAsync(int generation)
    {
        var row = await RowAsync();
        Assert.Equal(generation, row.RowCount);
        await AssertFileAsync(row, generation);
    }

    /// <summary>The file opens with the key version the row names, and holds exactly that generation.</summary>
    protected static async Task AssertFileAsync(Dataset row, long generation)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var reader = services.GetRequiredService<Evaluator>();
        await reader.Evaluate(Parse(
            $"CREATE CONNECTION c AS PARQUET('{row.ParquetFilePath.Replace('\\', '/')}', ENCRYPT = 'PASSWORD', " +
            $"PASSWORD = '{Key(row.AtRestKeyVersion!)}'); SELECT v FROM c.FILE;"));
        var values = reader.LastResult!.Rows.Select(r => Convert.ToInt64(r["v"])).ToArray();
        Assert.Equal(Enumerable.Repeat(generation, (int)generation), values);
    }

    private static ETL_SQL.Core.Script Parse(string sql)
    {
        var script = new Parser(new Lexer(sql).Tokenize()).Parse();
        Assert.Empty(script.Diagnostics);
        return script;
    }
}

/// <summary>
/// Runs an action, once unless told to repeat, at a chosen database command against the dataset table: after it is read
/// ("read", and "read2" for the second read), just before it is updated ("switch"), or just after ("switched").
/// </summary>
public sealed class CommandHook(string stage, Func<Task> action, bool fails = false, bool repeat = false) : DbCommandInterceptor
{
    private int _fired;
    private int _reads;

    public bool Fired => _fired != 0;

    private Task AtAsync(string current) =>
        current == stage && (Interlocked.Exchange(ref _fired, 1) == 0 || repeat) ? action() : Task.CompletedTask;

    private static bool Updates(DbCommand command) =>
        System.Text.RegularExpressions.Regex.IsMatch(command.CommandText, "UPDATE \"?datasets\"? ");

    private static bool Reads(DbCommand command) =>
        !Updates(command) && System.Text.RegularExpressions.Regex.IsMatch(command.CommandText, "FROM \"?datasets\"? ");

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (Updates(command)) await AtAsync("switch");
        return result;
    }

    public override async ValueTask<InterceptionResult> DataReaderClosingAsync(
        DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
    {
        if (Reads(command)) await AtAsync(++_reads == 1 ? "read" : $"read{_reads}");
        return result;
    }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        if (!Updates(command) || !fails || stage != "switched" || Fired) return result;
        await result.DisposeAsync();
        await AtAsync("switched");
        throw new InvalidOperationException("A hook after a reader update must throw.");
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Updates(command)) await AtAsync("switch");
        return result;
    }

    public override async ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (Updates(command)) await AtAsync("switched");
        return result;
    }
}

/// <summary>Lets the test assembly run as the separate processes that the tests start.</summary>
internal static class DatasetWorkerProgram
{
    private static Task<int> Main(string[] args) => DatasetWriteIntegrityContract.RunWorkerAsync(args);
}

/// <summary>Runs an action once, just before the nth call of a registry member.</summary>
public sealed class CallHook(string member, Func<Task> action, int call = 1)
{
    private readonly string[] _members = member.Split('|');
    private int _calls;

    public bool Fired => _calls >= call;

    public IDatasetRegistry Wrap(IDatasetRegistry inner)
    {
        var proxy = DispatchProxy.Create<IDatasetRegistry, Proxy>();
        ((Proxy)proxy).Inner = inner;
        ((Proxy)proxy).Hook = this;
        return proxy;
    }

    public class Proxy : DispatchProxy
    {
        internal IDatasetRegistry Inner = null!;
        internal CallHook Hook = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (Hook._members.Contains(method!.Name) && ++Hook._calls == Hook.Call)
                Task.Run(Hook.Action).GetAwaiter().GetResult();
            try
            {
                return method.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerException!);
                throw;
            }
        }
    }

    private int Call => call;
    private Func<Task> Action => action;
}
