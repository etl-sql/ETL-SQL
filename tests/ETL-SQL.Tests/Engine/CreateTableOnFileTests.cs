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

    // ── #499: the native read of a whole file ──

    public static TheoryData<string, string, string> Files => new()
    {
        { "CSV", "csv", "SELECT * FROM FILE" },
        { "JSON", "json", "SELECT * FROM FILE" },
        { "PARQUET", "parquet", "SELECT * FROM FILE" },
        { "AVRO", "avro", "SELECT * FROM FILE" },
        { "XML", "xml", "SELECT * FROM ROOT" },
    };

    private static async Task<string> WriteFileAsync(string type, string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"native_{Guid.NewGuid():N}.{extension}");
        await QueryResultText.RunAsync($"CREATE CONNECTION f AS {type}(PATH='{path}'); INSERT INTO f SELECT * FROM (VALUES (1), (2), (3)) v (id);");
        return path;
    }

    [Theory]
    [MemberData(nameof(Files))]
    public async Task The_native_read_returns_every_row(string type, string extension, string read)
    {
        var path = await WriteFileAsync(type, extension);
        try
        {
            foreach (var text in new[] { read, $"  {read.ToLowerInvariant()} ; " })
                Assert.Equal("n: 3", await QueryResultText.RunAsync(
                    $"CREATE CONNECTION f AS {type}(PATH='{path}'); EXECUTE f INTO #t BEGIN {text} END; SELECT COUNT(*) AS n FROM #t;"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [MemberData(nameof(Files))]
    [Trait("CompatBreak", "0.24")]
    public async Task Text_after_the_native_read_is_an_error(string type, string extension, string read)
    {
        var path = await WriteFileAsync(type, extension);
        try
        {
            foreach (var (with, text) in new[]
            {
                ("", $"{read} WHERE id = 1"),
                ("", $"{read}S"),
                ("", $"{read}; DROP TABLE x"),
                ("WITH (2)", $"{read} WHERE id = ?1"),
                ("WITH (2)", read),
            })
            {
                var error = await QueryResultText.ErrorAsync(
                    $"CREATE CONNECTION f AS {type}(PATH='{path}'); EXECUTE f INTO #t {with} BEGIN {text} END;");
                Assert.Contains("connection cannot run SQL statements of its own", error);
                Assert.Contains("SELECT * FROM f WHERE id = 1", error);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
