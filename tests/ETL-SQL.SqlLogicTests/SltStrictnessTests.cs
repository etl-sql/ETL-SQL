using Xunit;

namespace ETL_SQL.SqlLogicTests;

/// <summary>A record of ours must not pass with a wrong answer or for the wrong reason (#348).</summary>
public class SltStrictnessTests
{
    [Fact]
    public void Every_expected_error_has_its_text()
    {
        var root = SltTests.FindRoot()!;
        var imported = SqliteCorpus.ReadImportedFiles(root);
        var loose =
            from file in Directory.EnumerateFiles(root, "*.test", SearchOption.AllDirectories)
            let path = Path.GetRelativePath(root, file).Replace('\\', '/')
            let source = SltTests.SourceOf(path, imported)
            where source != SltSource.Sqlite && !path.StartsWith("upstream/", StringComparison.Ordinal)
            from record in SltParser.ParseFile(file, source)
            where record.AppliesTo(SltRunner.OurEngineName) && record.Type == SltRecordType.Statement && !record.ExpectSuccess && record.ExpectedError == null
            select $"{path}:{record.LineNumber}";
        Assert.Equal("", string.Join(", ", loose));
    }

    [Theory]
    [InlineData("query I\nSELECT 1.7\n----\n1\n", "has a fraction")]
    [InlineData("query I\nSELECT CAST(1.7 AS FLOAT)\n----\n1\n", "has a fraction")]
    [InlineData("query I\nSELECT 1, 2\n----\n1\n2\n", "result code")]
    [InlineData("query III\nSELECT 1, 2\n----\n1\n2\n", "result code")]
    public async Task A_loose_query_fails(string script, string message)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(script, imported: false));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("query I\nSELECT 2.0\n----\n2\n", false)]
    [InlineData("query IR\nSELECT 1, 1.7\n----\n1\n1.700\n", false)]
    [InlineData("query I\nSELECT 1.7\n----\n1\n", true)]
    public async Task An_exact_query_and_an_imported_one_pass(string script, bool imported) => await RunAsync(script, imported);

    private static async Task RunAsync(string script, bool imported)
    {
        var path = Path.Combine(Path.GetTempPath(), $"slt-strict-{Guid.NewGuid():N}.test");
        await File.WriteAllTextAsync(path, script);
        try
        {
            using var runner = new SltRunner { Source = imported ? SltSource.Sqlite : SltSource.Own };
            foreach (var record in SltParser.ParseFile(path)) await runner.RunTestAsync(record);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
