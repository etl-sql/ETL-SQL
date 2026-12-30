using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors;
using ETL_SQL.Connectors.S3;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

[Trait("Category", "Connectors")]
public sealed class RemoteMetadataTests
{
    private static readonly string[] ExpectedColumns =
    [
        "file_name", "full_path", "size", "last_modified", "is_directory",
        "creation_time", "permissions", "owner", "is_symlink"
    ];

    [Fact]
    public async Task EmptyRemoteListingKeepsItsColumns()
    {
        var evaluator = ETL_SQL.Program.ServiceProvider.GetRequiredService<Evaluator>();
        var source = new Mock<IDataSource>();
        source.As<IRemoteFileSystem>().Setup(r => r.ListFilesAsync("/empty"))
            .Returns(Array.Empty<FileMetaData>().ToAsyncEnumerable());
        evaluator.Connections["empty_remote"] = source.Object;
        const string sql = "SELECT * INTO #empty_files FROM REMOTE_FILE_LIST(empty_remote, '/empty');";
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        Assert.Equal(ExpectedColumns, await evaluator.Connections["#empty_files"].GetColumnsAsync());
    }

    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task AllRemoteConnectors_PinStandardNineColumnList()
    {
        Assert.Equal(ExpectedColumns, FileMetaData.StandardColumns);

        var sftpCols = (await new SftpConnector().GetColumnsAsync()).ToArray();
        var ftpCols = (await new FtpConnector().GetColumnsAsync()).ToArray();
        var s3Cols = (await new S3Connector().GetColumnsAsync()).ToArray();
        var blobCols = (await new AzureBlobConnector().GetColumnsAsync()).ToArray();

        Assert.Equal(ExpectedColumns, sftpCols);
        Assert.Equal(ExpectedColumns, ftpCols);
        Assert.Equal(ExpectedColumns, s3Cols);
        Assert.Equal(ExpectedColumns, blobCols);
    }

    [Fact]
    public async Task RemoteFileList_ExposesAllNineColumnsAndNullsWhenAbsent()
    {
        var evaluator = ETL_SQL.Program.ServiceProvider.GetRequiredService<Evaluator>();
        var dsMock = new Mock<IDataSource>();
        var remoteMock = dsMock.As<IRemoteFileSystem>();

        static async IAsyncEnumerable<FileMetaData> FakeFiles()
        {
            yield return new FileMetaData
            {
                Name = "report.csv",
                FullPath = "/in/report.csv",
                Size = 42,
                LastModified = new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc),
                IsDirectory = false,
                CreationTime = new DateTime(2026, 11, 22, 10, 0, 0, DateTimeKind.Utc),
                Permissions = "rw-r-----",
                Owner = "1001",
                IsSymlink = false
            };
            yield return new FileMetaData
            {
                Name = "blob.parquet",
                FullPath = "in/blob.parquet",
                Size = 100,
                LastModified = new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc),
                IsDirectory = false
            };
            await Task.CompletedTask;
        }

        remoteMock.Setup(r => r.ListFilesAsync("/in")).Returns(FakeFiles());
        ((IExecutionContext)evaluator).Connections["rem_meta"] = dsMock.Object;

        const string sql = "SELECT * INTO #listed FROM REMOTE_FILE_LIST(rem_meta, '/in');";
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());

        var batches = await ((IExecutionContext)evaluator).Connections["#listed"].ReadBatches().ToListAsync();
        var table = Assert.Single(batches);
        Assert.Equal(ExpectedColumns, table.ColumnNames.ToArray());
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal("blob.parquet", table.Rows[1]["file_name"]);
        Assert.Equal("in/blob.parquet", table.Rows[1]["full_path"]);
        Assert.Equal(table.Rows[1]["file_name"], table.Rows[1]["Name"]);
        Assert.Equal(table.Rows[1]["full_path"], table.Rows[1]["FullPath"]);

        Assert.Equal("rw-r-----", table.Rows[0]["permissions"]);
        Assert.Equal("1001", table.Rows[0]["owner"]);
        Assert.Equal(false, table.Rows[0]["is_symlink"]);
        Assert.NotNull(table.Rows[0]["creation_time"]);

        Assert.Null(table.Rows[1]["creation_time"]);
        Assert.Null(table.Rows[1]["permissions"]);
        Assert.Null(table.Rows[1]["owner"]);
        Assert.Null(table.Rows[1]["is_symlink"]);
    }
}
