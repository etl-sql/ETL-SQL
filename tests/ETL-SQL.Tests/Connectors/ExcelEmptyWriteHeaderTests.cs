using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Connectors.Excel;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Data;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// #252: Zero-row EXCEL writes with headers enabled must write the header row so the workbook
/// round-trips with its columns intact.
/// </summary>
public sealed class ExcelEmptyWriteHeaderTests
{
    private static async IAsyncEnumerable<DataTable> EmptyWithColumns(params string[] columns)
    {
        var batch = new DataTable();
        batch.SetColumns(columns);
        yield return batch;
        await Task.CompletedTask;
    }

    [Fact]
    public async Task WriteZeroRows_WithHeader_WritesHeaderAndRoundTripsColumns()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql-252-{Guid.NewGuid():N}.xlsx");
        try
        {
            await using var writer = new ExcelDataSource(SystemExecutionContext.Instance, path, new Dictionary<string, string> { ["HEADER"] = "ON" });
            await writer.WriteBatches(EmptyWithColumns("id", "name"), append: false);

            Assert.True(File.Exists(path));
            await using var reader = new ExcelDataSource(SystemExecutionContext.Instance, path, new Dictionary<string, string> { ["HEADER"] = "ON" });
            var columns = await reader.GetColumnsAsync();
            Assert.Equal(["id", "name"], columns);

            var rowCount = 0;
            await foreach (var batch in reader.ReadBatches(100))
                rowCount += batch.Rows.Count;
            Assert.Equal(0, rowCount);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task WriteZeroRows_WithoutHeader_WritesNoColumns()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql-252-nohdr-{Guid.NewGuid():N}.xlsx");
        try
        {
            await using var writer = new ExcelDataSource(SystemExecutionContext.Instance, path, new Dictionary<string, string> { ["HEADER"] = "OFF" });
            await writer.WriteBatches(EmptyWithColumns("id", "name"), append: false);

            Assert.True(File.Exists(path));
            await using var reader = new ExcelDataSource(SystemExecutionContext.Instance, path, new Dictionary<string, string> { ["HEADER"] = "ON" });
            var columns = await reader.GetColumnsAsync();
            Assert.Empty(columns);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
