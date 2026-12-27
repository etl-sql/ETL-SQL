using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Security;
using ETL_SQL.Portal;
using ETL_SQL.Portal.Data;
using ETL_SQL.Portal.Models;
using ETL_SQL.Portal.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ETL_SQL.Portal.Tests;

/// <summary>
/// 2g: dataset row viewing must decrypt the at-rest cache by config (the portal at-rest key when set,
/// else the stored mode) — not by Dataset.EncryptionMode, which records the CREATE transport clause and
/// is unreliable at rest. Constructs DatasetViewerService directly over a temp SQLite PortalDbContext.
/// </summary>
[Trait("CompatBreak", "0.21.0")]
public sealed class DatasetViewerServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dsv_test_" + Guid.NewGuid().ToString("N")[..8]);

    public DatasetViewerServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task View_PortalKeyEncrypted_DecryptsWithConfiguredKey()
    {
        // The regression: a CREATEd dataset stores EncryptionMode=MachineBound but, with a portal at-rest
        // key configured, the file is portal-key (PASSWORD) encrypted. The viewer must decrypt with the key.
        const string atRestKey = "cG9ydGFsLWF0LXJlc3Qta2V5LXZpZXdlcg==";
        var parquet = await WriteParquetAsync("ds_portalkey.parquet",
            new Dictionary<string, string> { ["ENCRYPT"] = "PASSWORD", ["PASSWORD"] = atRestKey });

        await using var db = NewDb(out var config, atRestKey);
        var id = AddDataset(db, "#pk", parquet, DatasetEncryptionMode.MachineBound);

        var rows = (await NewViewer(db, config).QueryAsync(id, 1, 100, null, null, null, [])).Rows.ToList();
        AssertSeedRows(rows);
    }

    [Fact]
    public async Task DecryptedCopy_IsInAPrivateFolderThatIsRemovedWithIt()
    {
        var options = new Dictionary<string, string> { ["ENCRYPT"] = "PASSWORD", ["PASSWORD"] = "cG9ydGFsLWtleS1BLTAwMA==" };
        var parquet = await WriteParquetAsync("ds_private.parquet", options);

        var copy = await DatasetViewerService.DecryptToPrivateCopyAsync(options, parquet);

        var folder = Path.GetDirectoryName(copy)!;
        Assert.True(new FileInfo(copy).Length > 0);
        if (!OperatingSystem.IsWindows()) // on Windows the temporary folder itself belongs to the account
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));

        ETL_SQL.Common.TempFileHelper.SafeDelete(copy);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task View_PortalKeyEncrypted_WrongKey_Throws()
    {
        var parquet = await WriteParquetAsync("ds_wrongkey.parquet",
            new Dictionary<string, string> { ["ENCRYPT"] = "PASSWORD", ["PASSWORD"] = "cG9ydGFsLWtleS1BLTAwMA==" });

        await using var db = NewDb(out var config, atRestKey: "cG9ydGFsLWtleS1CLTk5OQ==");   // different key
        var id = AddDataset(db, "#wk", parquet, DatasetEncryptionMode.MachineBound);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewViewer(db, config).QueryAsync(id, 1, 100, null, null, null, []));
    }

    [Fact]
    public async Task View_PreviousKeyVersion_UsesConfiguredPreviousKey()
    {
        var oldKey = Convert.ToBase64String(Enumerable.Repeat((byte)4, 32).ToArray());
        var newKey = Convert.ToBase64String(Enumerable.Repeat((byte)5, 32).ToArray());
        var parquet = await WriteParquetAsync(
            "ds_previous.parquet",
            new Dictionary<string, string> { ["ENCRYPT"] = "PASSWORD", ["PASSWORD"] = oldKey });

        await using var db = NewDb(out var config, newKey);
        config.Dataset.AtRestKeyVersion = "v2";
        config.Dataset.PreviousAtRestKeys["v1"] = oldKey;
        var id = AddDataset(db, "#previous", parquet, DatasetEncryptionMode.MachineBound);
        (await db.Datasets.SingleAsync(d => d.Id == id)).AtRestKeyVersion = "v1";
        await db.SaveChangesAsync();

        var rows = (await NewViewer(db, config).QueryAsync(id, 1, 100, null, null, null, [])).Rows.ToList();
        AssertSeedRows(rows);
    }

    [Fact]
    public async Task View_NoKey_MachineEncrypted_Decrypts()
    {
        var parquet = await WriteParquetAsync("ds_machine.parquet",
            new Dictionary<string, string> { ["ENCRYPT"] = "MACHINE" });

        await using var db = NewDb(out var config, atRestKey: null);
        var id = AddDataset(db, "#mc", parquet, DatasetEncryptionMode.MachineBound);

        var rows = (await NewViewer(db, config).QueryAsync(id, 1, 100, null, null, null, [])).Rows.ToList();
        AssertSeedRows(rows);
    }

    [Fact]
    public async Task View_NoKey_Plaintext_Reads()
    {
        var parquet = await WriteParquetAsync("ds_plain.parquet", encryptOptions: null);   // plaintext

        await using var db = NewDb(out var config, atRestKey: null);
        var id = AddDataset(db, "#pl", parquet, DatasetEncryptionMode.None);

        var rows = (await NewViewer(db, config).QueryAsync(id, 1, 100, null, null, null, [])).Rows.ToList();
        AssertSeedRows(rows);
    }

    [Fact]
    public async Task View_PublishShape_PortalKey_Decrypts()
    {
        // A published dataset's file is portal-key encrypted; the publish handler leaves EncryptionMode
        // at its default. With the key configured the viewer still decrypts by config.
        const string atRestKey = "cG9ydGFsLWF0LXJlc3Qta2V5LXB1Ymxpc2g=";
        var parquet = await WriteParquetAsync("ds_published.parquet",
            new Dictionary<string, string> { ["ENCRYPT"] = "PASSWORD", ["PASSWORD"] = atRestKey });

        await using var db = NewDb(out var config, atRestKey);
        var id = AddDataset(db, "#pub", parquet, DatasetEncryptionMode.MachineBound);   // metadata default

        var rows = (await NewViewer(db, config).QueryAsync(id, 1, 100, null, null, null, [])).Rows.ToList();
        AssertSeedRows(rows);
    }

    [Fact]
    public async Task Query_FilteredUnsortedPage_ReturnsCountsWithoutChangingRows()
    {
        var parquet = await WriteParquetAsync("ds_page.parquet", encryptOptions: null);

        await using var db = NewDb(out var config, atRestKey: null);
        var id = AddDataset(db, "#page", parquet, DatasetEncryptionMode.None);

        var result = await NewViewer(db, config).QueryAsync(
            id,
            page: 1,
            pageSize: 1,
            sort: null,
            dir: null,
            search: null,
            [new DatasetColumnFilterDto("v", "gt", "10", null)]);

        var rows = result.Rows.ToList();
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(1, result.FilteredCount);
        Assert.Single(rows);
        Assert.Equal(20L, rows[0]["v"]);
    }

    [Fact]
    public async Task Export_ReadsBeyondPreviewLimit()
    {
        var parquet = await WriteParquetAsync("ds_export.parquet", encryptOptions: null, 10, 20, 30);

        await using var db = NewDb(out var config, atRestKey: null);
        config.MaxPreviewRows = 1;
        var id = AddDataset(db, "#export", parquet, DatasetEncryptionMode.None, rowCount: 3);
        var viewer = NewViewer(db, config);

        var preview = await viewer.QueryAsync(id, 1, 100, null, null, null, []);
        Assert.Single(preview.Rows);

        var (rows, _) = await viewer.PrepareExportAsync(id, null, null, null, []);

        Assert.Equal([10L, 20L, 30L], rows.Select(row => Convert.ToInt64(row["v"])).ToList());
    }

    [Fact]
    public async Task Query_CacheKeyChangesWhenDatasetContentIdentityChanges()
    {
        var firstParquet = await WriteParquetAsync("ds_cache_v1.parquet", encryptOptions: null, 10);
        var secondParquet = await WriteParquetAsync("ds_cache_v2.parquet", encryptOptions: null, 99);

        await using var db = NewDb(out var config, atRestKey: null);
        var id = AddDataset(db, "#cache", firstParquet, DatasetEncryptionMode.None, rowCount: 1);
        var viewer = NewViewer(db, config);

        var first = await viewer.QueryAsync(id, 1, 100, null, null, null, []);
        Assert.Equal(10L, Convert.ToInt64(first.Rows.Single()["v"]));

        var dataset = await db.Datasets.SingleAsync(d => d.Id == id);
        dataset.ParquetFilePath = secondParquet;
        dataset.RowCount = 1;
        dataset.Version++;
        dataset.UpdatedAt = DateTime.UtcNow.AddSeconds(1);
        await db.SaveChangesAsync();

        var second = await viewer.QueryAsync(id, 1, 100, null, null, null, []);

        Assert.Equal(99L, Convert.ToInt64(second.Rows.Single()["v"]));
    }

    [Fact]
    public async Task Query_PreviewCacheEvictsEntriesWhenRowBudgetIsExceeded()
    {
        var firstParquet = await WriteParquetAsync("ds_budget_a.parquet", encryptOptions: null, 10);
        var secondParquet = await WriteParquetAsync("ds_budget_b.parquet", encryptOptions: null, 20);

        await using var db = NewDb(out var config, atRestKey: null);
        config.Dataset.PreviewCacheMaxRows = 1;
        var firstId = AddDataset(db, "#budget_a", firstParquet, DatasetEncryptionMode.None, rowCount: 1);
        var secondId = AddDataset(db, "#budget_b", secondParquet, DatasetEncryptionMode.None, rowCount: 1);
        var cache = new DatasetPreviewCache(config);
        var viewer = new DatasetViewerService(db, cache, config);

        var first = await viewer.QueryAsync(firstId, 1, 100, null, null, null, []);
        Assert.Equal(10L, Convert.ToInt64(first.Rows.Single()["v"]));

        await WriteParquetAsync("ds_budget_a.parquet", encryptOptions: null, 99);
        var second = await viewer.QueryAsync(secondId, 1, 100, null, null, null, []);
        Assert.Equal(20L, Convert.ToInt64(second.Rows.Single()["v"]));

        var reloaded = await viewer.QueryAsync(firstId, 1, 100, null, null, null, []);

        Assert.Equal(99L, Convert.ToInt64(reloaded.Rows.Single()["v"]));
    }

    [Fact]
    public async Task Stats_AndColumnValues_PreserveDatasetViewerSemantics()
    {
        var parquet = await WriteParquetAsync("ds_stats.parquet", encryptOptions: null);

        await using var db = NewDb(out var config, atRestKey: null);
        var id = AddDataset(db, "#stats", parquet, DatasetEncryptionMode.None);
        var viewer = NewViewer(db, config);

        var stats = (await viewer.GetStatsAsync(id, [])).Single(s => s.Name == "v");
        Assert.Equal(0, stats.NullCount);
        Assert.Equal(10d, stats.Min);
        Assert.Equal(20d, stats.Max);
        Assert.Equal(15d, stats.Avg);

        var values = await viewer.GetColumnValuesAsync(id, "v", search: "2", limit: 10);
        Assert.Equal(2, values.TotalDistinct);
        Assert.Equal([20L], values.Values.ToList());
    }

    [Fact]
    public async Task View_KeyProvider_ResolvesRecordedDatasetVersionOnly()
    {
        var bytes = Enumerable.Repeat((byte)42, 32).ToArray();
        var password = Convert.ToBase64String(bytes);
        var parquet = await WriteParquetAsync("ds_provider.parquet", new()
        {
            ["ENCRYPT"] = "PASSWORD",
            ["PASSWORD"] = password
        });
        await using var db = NewDb(out var config, atRestKey: null);
        config.TenantId = "tenant-alpha";
        config.KeyManagement.Enabled = true;
        var id = AddDataset(db, "#provider", parquet, DatasetEncryptionMode.MachineBound);
        var dataset = await db.Datasets.SingleAsync(d => d.Id == id);
        dataset.TenantId = "tenant-alpha";
        dataset.AtRestKeyVersion = "v5";
        await db.SaveChangesAsync();
        var provider = new ResolvedKeyMaterialProvider("test-vault",
        [
            (new KeyMaterialDescriptor("test-vault", "dataset-key", "tenant-alpha",
                KeyPurpose.Dataset, "v5"), bytes)
        ]);
        var viewer = new DatasetViewerService(db, new DatasetPreviewCache(config), config, provider);

        var result = await viewer.QueryAsync(id, 1, 100, null, null, null, []);

        AssertSeedRows(result.Rows.ToList());
    }

    [Fact]
    public async Task View_TextCacheValuesSerializeAsStringsAndPreserveEmptyUnicodeAndNull()
    {
        var path = Path.Combine(_root, "text.parquet");
        var batch = new ETL_SQL.Data.DataTable();
        batch.ColumnNames.Add("text");
        string?[] values = ["row20", "", null, "Café 🦀"];
        foreach (var value in values)
        {
            var row = new ETL_SQL.Data.Row();
            row["text"] = value;
            await batch.AddRowAsync(row);
        }
        await using var writer = new ETL_SQL.Connectors.Parquet.ParquetDataSource(SystemExecutionContext.Instance, path);
        await writer.WriteBatches(new[] { batch }.ToAsyncEnumerable(), false, default);
        await using var db = NewDb(out var config, atRestKey: null);
        var id = AddDataset(db, "#text", path, DatasetEncryptionMode.None, values.Length);
        var dataset = await db.Datasets.SingleAsync(item => item.Id == id);
        dataset.ColumnSchema = """[{"name":"text","type":"NVARCHAR"}]""";
        await db.SaveChangesAsync();
        var viewer = NewViewer(db, config);
        var result = await viewer.QueryAsync(id, 1, 50, null, null, null, []);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var rows = json.RootElement.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(values.Length, rows.Length);
        for (var i = 0; i < values.Length; i++)
        {
            var cell = rows[i].GetProperty("text");
            Assert.Equal(values[i] is null ? JsonValueKind.Null : JsonValueKind.String, cell.ValueKind);
            Assert.Equal(values[i], cell.GetString());
        }
        var choices = await viewer.GetColumnValuesAsync(id, "text", null, 50);
        Assert.Equal(values, choices.Values);
        var filtered = await viewer.QueryAsync(id, 1, 50, null, null, "Café", []);
        Assert.Equal("Café 🦀", Assert.Single(filtered.Rows)["text"]);
    }

    [Theory]
    [InlineData("gt", "15", null, 1)]
    [InlineData("lt", "15", null, 1)]
    [InlineData("gte", "15", null, 1)]
    [InlineData("lte", "15", null, 1)]
    [InlineData("between", "10", "20", 2)]
    public async Task View_NumericFiltersExcludeNullCellsFromRowsStatisticsAndExports(string op, string threshold, string? maximum, int expected)
    {
        var path = Path.Combine(_root, "nullable_numeric.parquet");
        var batch = new ETL_SQL.Data.DataTable();
        batch.ColumnNames.Add("v");
        foreach (var value in new decimal?[] { 10m, 20m, null })
        {
            var row = new ETL_SQL.Data.Row(); row["v"] = value;
            await batch.AddRowAsync(row);
        }
        await using var writer = new ETL_SQL.Connectors.Parquet.ParquetDataSource(SystemExecutionContext.Instance, path);
        await writer.WriteBatches(new[] { batch }.ToAsyncEnumerable(), false, default);
        await using var db = NewDb(out var config, atRestKey: null);
        var id = AddDataset(db, "#nullable", path, DatasetEncryptionMode.None, 3);
        var viewer = NewViewer(db, config);
        DatasetColumnFilterDto[] filters = [new("v", op, threshold, maximum)];
        var result = await viewer.QueryAsync(id, 1, 50, null, null, null, filters);
        Assert.Equal(expected, result.FilteredCount);
        Assert.All(result.Rows, row => Assert.NotNull(row["v"]));
        Assert.Equal(0, Assert.Single(await viewer.GetStatsAsync(id, filters)).NullCount);
        var export = await viewer.PrepareExportAsync(id, null, null, null, filters);
        Assert.Equal(expected, export.rows.Count());
        var nulls = await viewer.QueryAsync(id, 1, 50, null, null, null, [new("v", "is_null", null, null)]);
        Assert.Equal(1, nulls.FilteredCount);
        Assert.Null(Assert.Single(nulls.Rows)["v"]);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private static void AssertSeedRows(List<Dictionary<string, object?>> rows)
    {
        Assert.Equal(2, rows.Count);
        Assert.Equal(30m, rows.Sum(r => Convert.ToDecimal(r.GetValueOrDefault("v"))));
    }

    // Writes a 2-row parquet (v = 10, 20) to <_root>/<fileName>, encrypted with encryptOptions when given.
    private async Task<string> WriteParquetAsync(string fileName, Dictionary<string, string>? encryptOptions, params long[] values)
    {
        if (values.Length == 0)
            values = [10, 20];

        var dest = Path.Combine(_root, fileName);
        var plain = Path.Combine(_root, "_plain_" + fileName);

        var ds = new ETL_SQL.Connectors.Parquet.ParquetDataSource(SystemExecutionContext.Instance, plain);
        var batch = new ETL_SQL.Data.DataTable();
        batch.ColumnNames.AddRange(new[] { "v" });
        foreach (var value in values)
        {
            var row = new ETL_SQL.Data.Row(); row["v"] = value;
            batch.AddRowAsync(row).GetAwaiter().GetResult();
        }
        ds.WriteBatches(new[] { batch }.ToAsyncEnumerable()).GetAwaiter().GetResult();

        if (encryptOptions is null)
        {
            File.Copy(plain, dest, overwrite: true);
        }
        else
        {
            await EncryptionOptions.ForDatasetFile(encryptOptions).EncryptFileAsync(plain, dest);
        }
        File.Delete(plain);
        return dest;
    }

    private PortalDbContext NewDb(out PortalConfig config, string? atRestKey)
    {
        var options = new DbContextOptionsBuilder<PortalDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "portal.db")}")
            .Options;
        var db = new PortalDbContext(options);
        db.Database.EnsureCreated();

        config = new PortalConfig
        {
            DatasetRootPath = _root,
            Dataset = new DatasetConfig { AtRestKey = atRestKey }
        };
        return db;
    }

    private static int AddDataset(
        PortalDbContext db,
        string name,
        string parquetPath,
        DatasetEncryptionMode mode,
        long rowCount = 2)
    {
        var d = new Dataset
        {
            Name = name,
            FolderPath = "/f",
            ParquetFilePath = parquetPath,
            SourceQuery = "SELECT 1",
            AccessLevel = ETL_SQL.Core.Data.DatasetAccessLevel.Public,
            EncryptionMode = mode,
            ColumnSchema = """[{"name":"v","type":"INT"}]""",
            RowCount = rowCount,
            LastRefresh = DateTime.UtcNow
        };
        db.Datasets.Add(d);
        db.SaveChanges();
        return d.Id;
    }

    private static DatasetViewerService NewViewer(PortalDbContext db, PortalConfig config) =>
        new(db, new DatasetPreviewCache(config), config);
}
