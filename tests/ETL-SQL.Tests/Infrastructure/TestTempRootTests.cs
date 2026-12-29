using System;
using System.IO;
using ETL_SQL.TestSupport;
using Xunit;

namespace ETL_SQL.Tests.Infrastructure;

public sealed class TestTempRootTests : IDisposable
{
    private readonly string _parent = Directory.CreateTempSubdirectory("temp-root-").FullName;

    public void Dispose() => Directory.Delete(_parent, recursive: true);

    [Fact]
    public void TempPath_IsTheFolderOfThisRun()
    {
        var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetTempPath()));

        Assert.StartsWith("etlsql-t-", folder);
    }

    [Fact]
    public void RemoveEnded_RemovesFolderOfEndedRun_WithReadOnlyFile()
    {
        var (root, held) = TestTempRoot.Create(_parent);
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "sub")).FullName, "left.db");
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        held.Dispose();

        TestTempRoot.RemoveEnded(_parent);

        Assert.Empty(Directory.GetFileSystemEntries(_parent));
    }

    [Fact]
    public void RemoveEnded_KeepsFolderOfActiveRun_AndOtherFiles()
    {
        var (root, held) = TestTempRoot.Create(_parent);
        using (held)
        {
            var file = Path.Combine(root, "in-use.db");
            File.WriteAllText(file, "x");
            var other = Path.Combine(_parent, "someone-else.txt");
            File.WriteAllText(other, "x");

            TestTempRoot.RemoveEnded(_parent);

            Assert.True(File.Exists(file));
            Assert.True(File.Exists(other));
        }
    }
}
