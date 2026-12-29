using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>BULK INSERT ignored options that it could not read, and lost the header above FIRSTROW = 3 (#447).</summary>
public sealed class BulkInsertOptionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("etlsql-447-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private const string Reordered = "name,code\nann,1\nbob,2\neve,3\n";

    [Theory]
    [Trait("CompatBreak", "0.24")]
    [InlineData("LASTROW = 3", "LASTROW")]
    [InlineData("MAXERROR = 1", "MAXERROR")]
    [InlineData("START_AT = 1", "FIRSTROW")]
    [InlineData("FIELDTERMINATOR = ',', DELIMITER = ';'", "DELIMITER")]
    [InlineData("MAPPING = 'POSITON'", "MAPPING")]
    [InlineData("HEADER = 'maybe'", "HEADER")]
    [InlineData("FIRSTROW = 'two'", "FIRSTROW")]
    [InlineData("FIRSTROW = 0", "FIRSTROW")]
    [InlineData("BATCHSIZE = @bad", "BATCHSIZE")]
    [InlineData("MAXERRORS = @bad", "MAXERRORS")]
    public async Task AnOptionThatCannotBeUsed_IsAnError(string options, string name)
    {
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => LoadAsync(Reordered, options));
        Assert.Contains(name, error.Message);
    }

    [Theory]
    [InlineData(Reordered, "FIRSTROW = 2", "1ann|2bob|3eve")]
    [InlineData(Reordered, "HEADER = TRUE", "1ann|2bob|3eve")]
    [InlineData(Reordered, "FIRSTROW = 2, HEADER = 'on'", "1ann|2bob|3eve")]
    // The names stand in the first row, also when more rows are skipped.
    [InlineData(Reordered, "FIRSTROW = 3", "2bob|3eve")]
    [InlineData(Reordered, "FIRSTROW = 4", "3eve")]
    [InlineData(Reordered, "FIRSTROW = 9", "")]
    // Title lines: the names stand in the row above the data.
    [InlineData("Report,,\nname,code\nann,1\nbob,2\n", "FIRSTROW = 3", "1ann|2bob")]
    [InlineData("Report\n\nname,code\nann,1\nbob,2\n", "FIRSTROW = 4", "1ann|2bob")]
    // No row has the names, so the columns are paired by position. The skipped row used to give the column names, so
    // two equal values in it loaded one column twice.
    [InlineData("a,b\n5,5\n1,ann\n2,bob\n", "FIRSTROW = 3", "1ann|2bob")]
    [InlineData("5,5\n1,ann\n2,bob\n", "FIRSTROW = 2", "1ann|2bob")]
    [InlineData("Report\n5,\n1,ann\n", "FIRSTROW = 3", "1ann")]
    [InlineData(Reordered, "FIRSTROW = 2, MAPPING = 'position'", "ann1|bob2|eve3")]
    [InlineData(Reordered, "FIRSTROW = 3, MAPPING = 'POSITION'", "bob2|eve3")]
    [InlineData(Reordered, "FIRSTROW = 2, HEADER = FALSE", "ann1|bob2|eve3")]
    [InlineData("1,ann\n2,bob\n", "BATCHSIZE = 1", "1ann|2bob")]
    [InlineData("code;name\n1;ann\n", "FIRSTROW = 2, DELIMITER = ';'", "1ann")]
    [InlineData("code,name\n1,ann\n", "FIRSTROW = 2, FORMAT = 'CSV'", "1ann")]
    public async Task TheRightRowsAndColumns_AreLoaded(string content, string options, string expected) =>
        Assert.Equal(expected, await LoadAsync(content, options));

    private async Task<string> LoadAsync(string content, string options)
    {
        var path = Path.Combine(_root, "in.csv").Replace('\\', '/');
        await File.WriteAllTextAsync(path, content);
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.SecurityService.ApprovedSafeZones.Add(_root);
        await evaluator.Evaluate(new Lexer($@"DECLARE @bad VARCHAR(5) = 'x'; CREATE TABLE #t (code VARCHAR(20), name VARCHAR(20));
            BULK INSERT #t FROM '{path}' WITH ({options}); SELECT code, name FROM #t;").TokenizeToScript());
        return string.Join('|', evaluator.LastResult!.Rows.Select(row => $"{row[0]}{row[1]}"));
    }
}
