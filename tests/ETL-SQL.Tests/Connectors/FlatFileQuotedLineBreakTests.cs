using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>A line break inside a quoted field belongs to the field. It used to start a new row (#446).</summary>
public sealed class FlatFileQuotedLineBreakTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("etlsql-446-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("id,name\n1,\"x\ny\"\n2,b\n", "", "1=x\ny|2=b")]
    [InlineData("id,name\r\n1,\"x\r\ny\"\r\n2,b\r\n", "", "1=x\r\ny|2=b")]
    [InlineData("id,name\r\n1,\"x\n\n\ny\"\r\n2,b", "", "1=x\n\n\ny|2=b")]
    [InlineData("id,name\n1,\"a \"\"q\"\"\n\"\"\"\n2,b\n", "", "1=a \"q\"\n\"|2=b")]
    [InlineData("id,name\n\"1\",  \"x\ny\"  \n2,b\n", "", "1=x\ny|2=b")]
    [InlineData("id,name\n1,'x\ny'\n2,b\n", ", TEXT_QUALIFIER='SINGLEQUOTE'", "1=x\ny|2=b")]
    [InlineData("id,name\n1,\"x\\\"\ny\"\n2,b\n", ", ESCAPE_CHAR='\\'", "1=x\"\ny|2=b")]
    [InlineData("id,name~1,\"x~y\"~2,b~", ", ROW_DELIMITER='TILDE'", "1=x~y|2=b")]
    [InlineData("id,name##1,\"x##y\"##2,b##", ", ROW_DELIMITER='##'", "1=x##y|2=b")]
    // A quote inside a field is an ordinary character, so it does not take the next rows with it.
    [InlineData("id,name\n1,5\" pipe\n2,b\n", "", "1=5\" pipe|2=b")]
    [InlineData("name,id\n5\" pipe,1\nb,2\n", "", "1=5\" pipe|2=b")]
    // START_AT counts the lines of the file, also when a title above the header has a quote.
    [InlineData("\"Report\nid,name\n1,\"x\ny\"\n2,b\n", ", START_AT=1", "1=x\ny|2=b")]
    [InlineData("id,name\n1,\"x\ny\"\n2,b\ntotal,2\n", ", END_AT=1", "1=x\ny|2=b")]
    // Line ends as before.
    [InlineData("id,name\r1,a\r2,b", "", "1=a|2=b")]
    [InlineData("id,name\n1,a\r\n2,\"\"\n", "", "1=a|2=")]
    public async Task AQuotedField_KeepsItsLineBreaks(string content, string options, string expected) =>
        Assert.Equal(expected, await ReadAsync(content, options));

    [Fact]
    public async Task AHeader_MayHaveALineBreak()
    {
        await File.WriteAllTextAsync(PathOf("in.csv"), "id,\"full\nname\"\n1,a\n");
        await using var evaluator = New();
        await RunAsync(evaluator, $"CREATE CONNECTION f AS FLATFILE('{PathOf("in.csv")}', HEADER=TRUE); SELECT * FROM f;");
        Assert.Equal(["id", "full\nname"], evaluator.LastResult!.ColumnNames);
        Assert.Single(evaluator.LastResult.Rows);
    }

    [Theory]
    [InlineData("")]
    [InlineData(", ROW_DELIMITER='TILDE'")]
    public async Task WhatIsWritten_IsReadBack(string options)
    {
        await using var evaluator = New();
        await RunAsync(evaluator, $@"CREATE CONNECTION f AS FLATFILE('{PathOf("out.csv")}', HEADER=TRUE{options});
            SELECT 1 AS id, CONCAT('x', CHAR(13), CHAR(10), 'y~', CHAR(10), '""z') AS name INTO f;
            INSERT INTO f VALUES (2, 'b'); SELECT id, name FROM f;");
        Assert.Equal(["x\r\ny~\n\"z", "b"], evaluator.LastResult!.Rows.Select(row => row[1]?.ToString()));
    }

    [Theory]
    [InlineData("\\", ", ESCAPE_CHAR='\\'")]
    [InlineData("C:\\a, b\\", ", ESCAPE_CHAR='\\'")]
    [InlineData("a\\\"", ", ESCAPE_CHAR='\\'")]
    [InlineData("\"\\,", ", ESCAPE_CHAR='\\'")]
    [InlineData("\"\\\n,\\\\", ", ESCAPE_CHAR='\\'")]
    [InlineData("a, \"b\"", ", ESCAPE_CHAR='\"'")]
    [InlineData("a,b\\", ", ESCAPE_CHAR='\\', TEXT_QUALIFIER='NONE'")]
    public async Task AnEscapeCharacterInAValue_DoesNotChangeTheRow(string value, string options)
    {
        await using var evaluator = New();
        await RunAsync(evaluator, $@"CREATE CONNECTION f AS FLATFILE('{PathOf("out.csv")}', HEADER=TRUE{options});
            SELECT 1 AS id, '{value}' AS name, 'next' AS other INTO f; INSERT INTO f VALUES (2, 'b', 'c'); SELECT id, name, other FROM f;");
        Assert.Equal([$"1|{value}|next", "2|b|c"], evaluator.LastResult!.Rows.Select(row => $"{row[0]}|{row[1]}|{row[2]}"));
    }

    [Theory]
    [InlineData("a\nb", "")]
    [InlineData("a\rb", ", ESCAPE_CHAR='\\'")]
    [InlineData("a~b", ", ROW_DELIMITER='TILDE', ESCAPE_CHAR='\\'")]
    [InlineData("a,b", "")]
    public async Task AValueThatNeedsQuotes_IsAnError_WithoutATextQualifier(string value, string options)
    {
        await using var evaluator = New();
        await Assert.ThrowsAnyAsync<ExecutionException>(() => RunAsync(evaluator, $@"CREATE CONNECTION f AS FLATFILE('{PathOf("out.csv")}',
            TEXT_QUALIFIER='NONE'{options}); SELECT 1 AS id, '{value}' AS name INTO f;"));
        Assert.False(File.Exists(PathOf("out.csv")));
    }

    [Theory]
    [InlineData("id,name\n1,a", "")]
    [InlineData("id,name\n1,a\n", "")]
    [InlineData("id,name\r1,a\r", "")]
    [InlineData("id,name~1,a", ", ROW_DELIMITER='TILDE'")]
    [InlineData("id,name~1,a~", ", ROW_DELIMITER='TILDE'")]
    [InlineData("id,name\n1,a", ", ENCODING='UTF16'")]
    [InlineData("id,name\n1,a\n", ", ENCODING='UTF16'")]
    public async Task AnAppend_StartsANewRow(string content, string options)
    {
        await File.WriteAllTextAsync(PathOf("in.csv"), content, options.Contains("UTF16") ? System.Text.Encoding.Unicode : new System.Text.UTF8Encoding(false));
        await using var evaluator = New();
        await RunAsync(evaluator, $"CREATE CONNECTION f AS FLATFILE('{PathOf("in.csv")}', HEADER=TRUE{options}); INSERT INTO f VALUES (2, 'b'); SELECT name FROM f;");
        Assert.Equal(["a", "b"], evaluator.LastResult!.Rows.Select(row => row[0]?.ToString()));
    }

    [Fact]
    public async Task BulkInsert_KeepsTheRowTogether()
    {
        await File.WriteAllTextAsync(PathOf("in.csv"), "id,name\n1,\"x\ny\"\n2,b\n");
        await using var evaluator = New();
        await RunAsync(evaluator, $"CREATE TABLE #t (id INT, name VARCHAR(20)); BULK INSERT #t FROM '{PathOf("in.csv")}' WITH (FIRSTROW = 2); SELECT name FROM #t ORDER BY id;");
        Assert.Equal(["x\ny", "b"], evaluator.LastResult!.Rows.Select(row => row[0]?.ToString()));
    }

    [Fact]
    public async Task ALongField_CrossesTheReadBuffer()
    {
        var text = string.Concat(Enumerable.Range(0, 9000).Select(i => $"line {i}\r\n"));
        Assert.Equal($"1={text}|2=b", await ReadAsync($"id,name\r\n1,\"{text}\"\r\n2,b\r\n", ", TRIM=OFF"));
    }

    [Fact]
    public async Task AQuoteThatNeverCloses_IsAnError_WithItsLine()
    {
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => ReadAsync("id,name\n1,a\n2,\"b\n3,c\n", ""));
        Assert.Contains("line 3", error.Message);
    }

    [Fact]
    public async Task AQuoteThatNeverCloses_StopsBeforeTheEndOfALargeFile()
    {
        var path = PathOf("big.csv");
        await using (var writer = new StreamWriter(path))
        {
            await writer.WriteAsync("id,name\n1,\"b\n");
            var block = string.Concat(Enumerable.Repeat("2,cccccccccccccccccccccccccccccc\n", 4096));
            for (int i = 0; i < 400; i++) await writer.WriteAsync(block);
        }
        await using var evaluator = New();
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() =>
            RunAsync(evaluator, $"CREATE CONNECTION f AS FLATFILE('{path}', HEADER=TRUE); SELECT COUNT(*) AS n FROM f;"));
        Assert.Contains("line 2", error.Message);
        Assert.Contains("characters", error.Message);
    }

    private async Task<string> ReadAsync(string content, string options)
    {
        await File.WriteAllTextAsync(PathOf("in.csv"), content);
        await using var evaluator = New();
        await RunAsync(evaluator, $"CREATE CONNECTION f AS FLATFILE('{PathOf("in.csv")}', HEADER=TRUE{options}); SELECT id, name FROM f;");
        return string.Join('|', evaluator.LastResult!.Rows.Select(row => $"{row[0]}={row[1]}"));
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
