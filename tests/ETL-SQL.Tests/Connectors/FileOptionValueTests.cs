using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>A file connector ignored an option value that it did not know, and used another setting (#448).</summary>
public sealed class FileOptionValueTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("etlsql-448-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("FLATFILE", "f.csv", "DELIMITER=';;'")]
    [InlineData("FLATFILE", "f.csv", "DELIMITER='SEMICOLN'")]
    [InlineData("FLATFILE", "f.csv", "DELIMITER=''")]
    [InlineData("FLATFILE", "f.csv", "ROW_DELIMITER=''")]
    [InlineData("FLATFILE", "f.csv", "TEXT_QUALIFIER='DUBLEQUOTE'")]
    [InlineData("FLATFILE", "f.csv", "ESCAPE_CHAR='//'")]
    [InlineData("FLATFILE", "f.csv", "HEADER='maybe'")]
    [InlineData("FLATFILE", "f.csv", "TRIM='maybe'")]
    [InlineData("FLATFILE", "f.csv", "STRICT_SCHEMA='maybe'")]
    [InlineData("FLATFILE", "f.csv", "IGNORE_EXTRA_COLUMNS='maybe'")]
    [InlineData("FLATFILE", "f.csv", "NULL_MISSING_COLUMNS='maybe'")]
    [InlineData("FLATFILE", "f.csv", "MAP_BY_HEADER_NAME='maybe'")]
    [InlineData("FLATFILE", "f.csv", "COMPRESS='maybe'")]
    [InlineData("FLATFILE", "f.csv", "BOM='maybe'")]
    [InlineData("FLATFILE", "f.csv", "START_AT='x'")]
    [InlineData("FLATFILE", "f.csv", "END_AT=-1")]
    [InlineData("FLATFILE", "f.csv", "CULTURE='not a culture'")]
    [InlineData("FLATFILE", "f.csv", "ENCODING='UTF9'")]
    [InlineData("FLATFILE", "f.csv", "FORMAT='FIXD'")]
    [InlineData("FLATFILE", "f.csv", "COUNT_AT_END=ON")]
    [InlineData("JSON", "f.json", "COMPRESS='maybe'")]
    [InlineData("JSON", "f.json", "TRIM='maybe'")]
    [InlineData("JSON", "f.json", "ENCODING='UTF9'")]
    [InlineData("XML", "f.xml", "COMPRESS='maybe'")]
    [InlineData("XML", "f.xml", "TRIM='maybe'")]
    [InlineData("EXCEL", "f.xlsx", "COMPRESS='maybe'")]
    [InlineData("EXCEL", "f.xlsx", "HEADER='maybe'")]
    [InlineData("EXCEL", "f.xlsx", "OVERWRITE_WORKBOOK='maybe'")]
    [InlineData("PARQUET", "f.parquet", "COMPRESSION='SNAPY'")]
    public async Task AnUnknownValue_IsAnError_ThatNamesTheOption(string type, string file, string option)
    {
        await using var evaluator = New();
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() =>
            RunAsync(evaluator, $"CREATE CONNECTION f AS {type}('{PathOf(file)}', {option}); SELECT 'a' AS x INTO f;"));
        Assert.Contains(option.Split('=')[0], error.Message);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData("JSON", "f.json")]
    [InlineData("XML", "f.xml")]
    [InlineData("EXCEL", "f.xlsx")]
    [InlineData("FLATFILE", "f.csv")]
    public async Task CompressTrue_CompressesLikeOn(string type, string file)
    {
        await using var evaluator = New();
        await RunAsync(evaluator, $"CREATE CONNECTION f AS {type}('{PathOf(file)}', COMPRESS=TRUE); SELECT 'a' AS x INTO f;");
        Assert.EndsWith(".zip", Assert.Single(Directory.GetFiles(_root)));
    }

    [Theory]
    [InlineData("HEADER=TRUE")]
    [InlineData("HEADER='yes'")]
    [InlineData("HEADER=1")]
    [InlineData("HEADER=ON")]
    public async Task AnExcelHeader_CanBeTurnedOnInEachWay(string option)
    {
        await using var evaluator = New();
        await RunAsync(evaluator, $"CREATE CONNECTION f AS EXCEL('{PathOf("f.xlsx")}', {option}); SELECT 'a' AS x INTO f; SELECT x FROM f;");
        Assert.Equal("a", Assert.Single(evaluator.LastResult!.Rows)[0]?.ToString());
    }

    [Theory]
    [InlineData("x\ty\n1\t2\n", @"DELIMITER='\t'")]
    [InlineData("x\ty\n1\t2\n", "DELIMITER='tab'")]
    [InlineData("x,y\n1,2\n", @"ROW_DELIMITER='\n'")]
    [InlineData("x,y\r\n1,2\r\n", @"ROW_DELIMITER='\r\n'")]
    [InlineData("x,y\n1,2\n", "TEXT_QUALIFIER='NONE'")]
    [InlineData("x,y\n1,2\n", "TEXT_QUALIFIER=''")]
    [InlineData("x,y\n1,2\n", "FORMAT='DELIMITED', TRIM='yes', CULTURE='de-DE', ENCODING='windows-1252'")]
    [InlineData("x,y\n1,2\nTotal: 1\n", "COUNT_AT_END='Total: COUNT'")]
    public async Task AKnownValue_Works(string content, string options)
    {
        await File.WriteAllTextAsync(PathOf("f.csv"), content);
        await using var evaluator = New();
        await RunAsync(evaluator, $"CREATE CONNECTION f AS FLATFILE('{PathOf("f.csv")}', {options}); SELECT CONCAT(x, '/', y) AS v FROM f;");
        Assert.Equal("1/2", Assert.Single(evaluator.LastResult!.Rows)[0]?.ToString());
    }

    [Theory]
    [InlineData("FLATFILE", "ENCODING='ANSI'", "\uFF0C")] // was written as a comma
    [InlineData("FLATFILE", "ENCODING='windows-1252'", "\uFF02")] // was written as a quote
    [InlineData("FLATFILE", "ENCODING='ANSI'", "\u20AC")] // was written as a question mark
    [InlineData("FLATFILE", "ENCODING='ASCII'", "\u00E9")]
    public async Task ACharacterThatTheEncodingDoesNotHave_IsAnError(string type, string option, string character)
    {
        await using var evaluator = New();
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() =>
            RunAsync(evaluator, $"CREATE CONNECTION f AS {type}('{PathOf("f.csv")}', {option}); SELECT 'a{character}b' AS x INTO f;"));
        Assert.Contains($"U+{(int)character[0]:X4}", error.Message);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData("JSON", "f.json")]
    [InlineData("XML", "f.xml")]
    public async Task JsonAndXml_WriteSuchACharacterAsACode(string type, string file)
    {
        await using var evaluator = New();
        await RunAsync(evaluator, $"CREATE CONNECTION f AS {type}('{PathOf(file)}', ENCODING='ANSI'); SELECT 'a\u20ACb' AS x INTO f; SELECT x FROM f;");
        Assert.Equal("a\u20ACb", Assert.Single(evaluator.LastResult!.Rows)[0]);
    }

    [Fact]
    public async Task LegacyFlatFileOrdinalsSurviveStarMaterialization()
    {
        var path = PathOf("old.csv");
        await File.WriteAllTextAsync(path, "a,b\n", CancellationToken.None);
        await using var ev = New();
        await RunAsync(ev, $"""
            CREATE CONNECTION src AS FLATFILE(PATH='{path}', HEADER=OFF);
            SELECT * INTO #legacy FROM src.FILE;
            SELECT Col2 AS n FROM #legacy;
            """);
        Assert.Equal("b", Assert.Single(ev.LastResult!.Rows)["n"]);
    }

    [Fact]
    public async Task AHeaderText_IsNotReadAsAFile_WhenAFileHasThatName()
    {
        await File.WriteAllTextAsync(PathOf("x,y"), "secret,other");
        await File.WriteAllTextAsync(PathOf("f.csv"), "1,2\n");
        await using var evaluator = New();
        var folder = Directory.GetCurrentDirectory();
        var name = Path.GetRelativePath(folder, PathOf("x,y"));
        await RunAsync(evaluator, $"CREATE CONNECTION f AS FLATFILE('{PathOf("f.csv")}', HEADER='{name}'); SELECT * FROM f;");
        Assert.DoesNotContain("secret", evaluator.LastResult!.ColumnNames);
    }

    [Theory]
    [InlineData("ANSI", "\u00E9")]
    [InlineData("windows-1252", "\u20AC")]
    [InlineData("UTF8", "\uFF0C")]
    [InlineData("UTF16", "\u20AC")]
    public async Task ACharacterThatTheEncodingHas_ReadsBack(string encoding, string character)
    {
        await using var evaluator = New();
        await RunAsync(evaluator, $"CREATE CONNECTION f AS FLATFILE('{PathOf("f.csv")}', ENCODING='{encoding}'); SELECT 'a{character}b' AS x INTO f; SELECT x FROM f;");
        Assert.Equal($"a{character}b", Assert.Single(evaluator.LastResult!.Rows)[0]);
    }

    [Theory]
    [InlineData("CONCAT('a', CHAR(10), 'b')")]
    [InlineData("CONCAT('a', CHAR(13), 'b')")]
    public async Task AFixedWidthFile_RefusesALineBreak(string value)
    {
        await using var evaluator = New();
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => RunAsync(evaluator, $@"CREATE TABLE #layout (x VARCHAR(5));
            CREATE CONNECTION f AS FLATFILE('{PathOf("f.dat")}', FORMAT='FIXED', TEMPLATE=#layout, HEADER=OFF); SELECT {value} AS x INTO f;"));
        Assert.Contains("line break", error.Message);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task ALastRowThatIsNoCount_IsNotDropped()
    {
        await File.WriteAllTextAsync(PathOf("f.csv"), "x,y\n1,2\n3,4\n");
        await using var evaluator = New();
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() =>
            RunAsync(evaluator, $"CREATE CONNECTION f AS FLATFILE('{PathOf("f.csv")}', COUNT_AT_END='Total: COUNT'); SELECT x FROM f;"));
        Assert.Contains("COUNT_AT_END", error.Message);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("column_1, column_3")]
    public async Task HeaderlessFlatFile_PreservesFirstRowAndGeneratedNames(string projection)
    {
        var path = PathOf("waits.psv");
        await File.WriteAllTextAsync(path, "APPT-6001|North|0\nAPPT-6002|North|12\n", CancellationToken.None);
        await using var evaluator = New();
        await RunAsync(evaluator, $"""
            CREATE CONNECTION received AS FLATFILE(PATH='{path}', HEADER=OFF, DELIMITER='PIPE');
            SELECT {projection} FROM received.FILE;
            """);

        Assert.Equal(new[] { "column_1", "column_2", "column_3" }, await evaluator.Connections["received"].GetColumnsAsync());
        var rows = evaluator.LastResult!.Rows;
        Assert.Equal(2, rows.Count);
        Assert.Equal("APPT-6001", rows[0]["column_1"]?.ToString());
        Assert.Equal("0", rows[0]["column_3"]?.ToString());
        Assert.Equal("APPT-6002", rows[1]["column_1"]?.ToString());
        Assert.Equal("12", rows[1]["column_3"]?.ToString());
    }

    [Fact]
    public async Task InsertValues_PersistsGeneratedHeaders()
    {
        var path = PathOf("insert.psv");
        await using var evaluator = New();
        await RunAsync(evaluator, $"CREATE CONNECTION sink AS FLATFILE(PATH='{path}', HEADER=ON, DELIMITER='PIPE'); INSERT INTO sink.FILE VALUES (1, 'Two');");
        Assert.Equal(new[] { "column_1", "column_2" }, await evaluator.Connections["sink"].GetColumnsAsync());
        Assert.Equal(new[] { "column_1|column_2", "1|Two" }, await File.ReadAllLinesAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task MixedHeaders_ExplicitProjectionMatchesGeneratedNames()
    {
        var path = PathOf("mixed.csv");
        await File.WriteAllTextAsync(path, ",Given,column_1\nOne,Two,Three\n", CancellationToken.None);
        await using var evaluator = New();
        await RunAsync(evaluator, $"""
            CREATE CONNECTION ff_nb AS FLATFILE(PATH='{path}', HEADER=ON);
            SELECT column_1_1, Given, column_1 FROM ff_nb.FILE;
            """);
        var result = evaluator.LastResult!;
        Assert.Equal(new[] { "column_1_1", "Given", "column_1" }, result.ColumnNames);
        var row = Assert.Single(result.Rows);
        Assert.Equal("One", row["column_1_1"]);
        Assert.Equal("Two", row["Given"]);
        Assert.Equal("Three", row["column_1"]);
    }

    [Fact]
    public async Task MixedHeaders_KeepSuppliedNames()
    {
        var path = PathOf("mixed.psv");
        await File.WriteAllTextAsync(path, "|Given|column_1\nOne|Two|Three\n", CancellationToken.None);
        await using var evaluator = New();
        await RunAsync(evaluator, $"CREATE CONNECTION received AS FLATFILE(PATH='{path}', HEADER=ON, DELIMITER='PIPE'); SELECT * FROM received.FILE;");
        string[] expected = ["column_1_1", "Given", "column_1"];
        Assert.Equal(expected, await evaluator.Connections["received"].GetColumnsAsync());
        Assert.Equal(expected, evaluator.LastResult!.ColumnNames);
        Assert.Equal("One", evaluator.LastResult.Rows[0]["column_1_1"]);
    }

    [Fact]
    public async Task HeaderlessFlatFile_RejectsColumn1AsAnUnknownName()
    {
        var path = PathOf("waits.psv");
        await File.WriteAllTextAsync(path, "APPT-6001|North|0\n", CancellationToken.None);
        await using var evaluator = New();
        var error = await Assert.ThrowsAsync<ExecutionException>(() => RunAsync(evaluator, $"""
            CREATE CONNECTION received AS FLATFILE(PATH='{path}', HEADER=OFF, DELIMITER='PIPE');
            SELECT Column1, Column3 FROM received.FILE;
            """));
        Assert.Contains("Unknown column 'Column1'", error.Message);
    }

    private string PathOf(string file) => Path.Combine(_root, file).Replace('\\', '/');

    private Evaluator New()
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.SecurityService.ApprovedSafeZones.Add(_root);
        return evaluator;
    }

    private static Task RunAsync(Evaluator evaluator, string sql) => evaluator.Evaluate(new Lexer(sql).TokenizeToScript());
}
