using System.IO;

namespace ETL_SQL.Tests.Engine;

/// <summary>#398: CREATE TABLE on a connection that is not a database did nothing.</summary>
public class CreateTableOnFileTests
{
    [Theory]
    [InlineData("FLATFILE", "csv", "CREATE TABLE f (a INT);")]
    [InlineData("FLATFILE", "csv", "CREATE TABLE IF NOT EXISTS f (a INT);")]
    [InlineData("FLATFILE", "csv", "CREATE OR REPLACE TABLE f (a INT);")]
    [InlineData("FLATFILE", "csv", "CREATE TABLE f.t (a INT);")]
    [InlineData("EXCEL", "xlsx", "CREATE TABLE f (a INT);")]
    [InlineData("PARQUET", "parquet", "CREATE TABLE f (a INT);")]
    [InlineData("JSON", "json", "CREATE TABLE f (a INT);")]
    [InlineData("XML", "xml", "CREATE TABLE f (a INT);")]
    public async Task Is_refused(string type, string extension, string create)
    {
        var path = Path.Combine(Path.GetTempPath(), $"create_{Guid.NewGuid():N}.{extension}");
        var error = await QueryResultText.ErrorAsync($"CREATE CONNECTION f AS {type}(PATH='{path}'); {create}");
        Assert.Contains("because it is not a database", error);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("FLATFILE", "csv")]
    [InlineData("JSON", "json")]
    [InlineData("PARQUET", "parquet")]
    [InlineData("AVRO", "avro")]
    public async Task Another_statement_that_a_file_cannot_run_is_refused_too(string type, string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"create_{Guid.NewGuid():N}.{extension}");
        Assert.Contains($"This {type} connection cannot run SQL statements",
            await QueryResultText.ErrorAsync($"CREATE CONNECTION f AS {type}(PATH='{path}'); DROP TABLE f;"));
    }
}
