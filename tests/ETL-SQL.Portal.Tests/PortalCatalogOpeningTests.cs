using System.IO.MemoryMappedFiles;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ETL_SQL.Portal.Tests;

/// <summary>#319: a Portal that starts right after it was killed waits for its database, and never advises a restore for that.</summary>
public sealed class PortalCatalogOpeningTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "portal_opening_" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_folder, "portal.db");

    public PortalCatalogOpeningTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task ADiskErrorThatGoesAway_IsWaitedOut()
    {
        var reads = 0;
        Assert.Equal(7, await PortalCatalogOpening.ReadAsync(
            () => ++reads < 3 ? throw IoError() : Task.FromResult(7), NullLogger.Instance));
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task ADiskErrorThatStays_SaysThatNothingIsDamaged()
    {
        var error = await Assert.ThrowsAsync<PortalCatalogUnreadableException>(() => PortalCatalogOpening.ReadAsync<int>(
            () => throw IoError(), NullLogger.Instance, TimeSpan.Zero));
        Assert.Contains("1546", error.Message);
        Assert.Contains("Nothing was changed", error.Message);
    }

    [Fact]
    public async Task AnyOtherError_IsReportedAtOnce()
    {
        var reads = 0;
        await Assert.ThrowsAsync<SqliteException>(() => PortalCatalogOpening.ReadAsync<int>(
            () => { reads++; throw new SqliteException("file is not a database", 26); }, NullLogger.Instance));
        Assert.Equal(1, reads);
    }

    /// <summary>
    /// The real error. A mapping of the -shm file, as Windows can keep for a killed process, stops SQLite from starting it again.
    /// Other systems allow that, so there the first read succeeds.
    /// </summary>
    [Fact]
    public async Task ACatalogWhoseIndexFileIsStillMapped_OpensWhenTheMappingIsGone()
    {
        var options = new DbContextOptionsBuilder<PortalDbContext>().UseSqlite($"Data Source={Database};Pooling=False").Options;
        await using (var db = new PortalDbContext(options))
        {
            await db.Database.MigrateAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        }
        await File.WriteAllBytesAsync(Database + "-shm", new byte[32768]);
        await File.WriteAllBytesAsync(Database + "-wal", []);

        var mapping = MemoryMappedFile.CreateFromFile(
            new FileStream(Database + "-shm", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete),
            null, 0, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
        var view = mapping.CreateViewAccessor();
        var failures = 0;
        await using var reopened = new PortalDbContext(options);
        var pending = await PortalCatalogOpening.ReadAsync(async () =>
        {
            try
            {
                return (await reopened.Database.GetPendingMigrationsAsync()).ToList();
            }
            catch (SqliteException)
            {
                if (++failures == 2)
                {
                    view.Dispose();
                    mapping.Dispose();
                }
                throw;
            }
        }, NullLogger.Instance);

        view.Dispose();
        mapping.Dispose();
        Assert.Empty(pending);
        Assert.Equal(OperatingSystem.IsWindows() ? 2 : 0, failures);
    }

    private static SqliteException IoError() => new("SQLite Error 10: 'disk I/O error'.", 10, 1546);
}
