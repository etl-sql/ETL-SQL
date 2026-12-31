using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Tests.Connectors;

/// <summary>File options do what their pages say, or give an error: CULTURE (#735), ROOT_PATH (#736), sheets and folders (#737).</summary>
public sealed class FileOptionMeaningTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("etlsql-fileopt-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string At(string name) => Path.Combine(_folder, name).Replace('\\', '/');

    private static async Task<DataTable> RunAsync(string sql)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        await using var lifetime = provider as IAsyncDisposable;
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var evaluator = provider.GetRequiredService<Evaluator>();
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        return evaluator.LastResult!;
    }

    private static string Text(DataTable table) =>
        string.Join(";", table.Rows.Select(r => string.Join(",", table.ColumnNames.Select(c => TypeText(r[c])))));

    private static string TypeText(object? value) => value switch
    {
        null => "NULL",
        DateTime moment => moment.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
        IFormattable number => number.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => $"{value}"
    };

    // CULTURE

    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("de-DE", "12,50", "12.50")]
    [InlineData("de-DE", "-1.234,5", "-1234.5")]
    [InlineData("de-DE", "1.234", "1234")]
    [InlineData("de-DE", "1.234.567", "1234567")]
    [InlineData("de-DE", ",5", "0.5")]
    [InlineData("de-DE", "1,5E+20", "1.5E+20")]
    [InlineData("de-DE", "00123", "00123")]
    [InlineData("de-DE", "007,5", "007.5")]
    [InlineData("de-DE", "1.23", "1.23")]
    [InlineData("de-DE", "192.168.100.200", "192.168.100.200")]
    [InlineData("de-DE", "12,", "12,")]
    [InlineData("de-DE", "1,2,3", "1,2,3")]
    [InlineData("de-DE", "abc", "abc")]
    [InlineData("de-DE", "Euro 12,50", "Euro 12,50")]
    [InlineData("de-DE", "-", "-")]
    [InlineData("en-US", "1,234.50", "1234.50")]
    [InlineData("en-US", "555,1234", "555,1234")]
    [InlineData("en-IN", "12,34,567.5", "1234567.5")]
    [InlineData("fr-FR", "1 234,5", "1234.5")]
    [InlineData("fr-FR", "1\u00A0234,5", "1234.5")]
    [InlineData("fr-FR", "01 23 45 67 89", "01 23 45 67 89")]
    [InlineData("sv-SE", "\u22125,5", "-5.5")]
    [InlineData("de-DE", "15.06.2026", "2026-06-15 00:00:00")]
    [InlineData("en-GB", "01/02/2026", "2026-02-01 00:00:00")]
    public async Task A_field_is_read_in_the_form_of_the_culture(string culture, string field, string expected)
    {
        await File.WriteAllTextAsync(At("c.csv"), $"v|w\n{field}|x\n");
        Assert.Equal(expected, Text(await RunAsync(
            $"CREATE CONNECTION f AS FLATFILE(PATH='{At("c.csv")}', DELIMITER='PIPE', CULTURE='{culture}');\nSELECT v FROM f.FILE;")));
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("en-US")]
    [InlineData("fr-CH")]
    [InlineData("sv-SE")]
    [InlineData("ja-JP")]
    public async Task A_file_with_a_culture_is_read_as_it_was_written(string culture) => Assert.Equal("2026-06-15 00:00:00,-1234.50,2026-06-15 14:30:05,14:30:05", Text(await RunAsync($"""
        CREATE TABLE #s (dt DATE, amt DECIMAL(10,2), m DATETIME, t TIME);
        INSERT INTO #s VALUES ('2026-06-15', -1234.50, '2026-06-15 14:30:05', '14:30:05');
        CREATE CONNECTION f AS FLATFILE(PATH='{At("r.csv")}', DELIMITER='PIPE', CULTURE='{culture}');
        SELECT * INTO f.FILE FROM #s;
        SELECT CAST(dt AS DATETIME) AS dt, CAST(amt AS DECIMAL(10,2)) AS amt, CAST(m AS DATETIME) AS m, t FROM f.FILE;
        """)));

    // ROOT_PATH

    private async Task<string> BooksAsync(string rootPath, string? xml = null)
    {
        await File.WriteAllTextAsync(At("b.xml"), xml ?? """
            <Envelope><Catalog>
              <Book><Title>Alpha</Title><Price>10</Price></Book>
              <Book><Title>Beta</Title><Price>20</Price></Book>
            </Catalog></Envelope>
            """);
        return Text(await RunAsync($"CREATE CONNECTION x AS XML(PATH='{At("b.xml")}', ROOT_PATH='{rootPath}');\nSELECT * FROM x.FILE;"));
    }

    [Theory]
    [InlineData("/Envelope/Catalog")]
    [InlineData("Catalog")]
    [InlineData("Envelope.Catalog")]
    public async Task The_root_path_names_the_element_around_the_rows(string rootPath) =>
        Assert.Equal("10,Alpha;20,Beta", await BooksAsync(rootPath));

    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("/Envelope/Catalog/Book", null, "is in the file more than once", "use ROOT_PATH = '/Envelope/Catalog'")]
    [InlineData("/C/B", "<C><B><T>a</T></B></C>", "has no rows with columns", "use ROOT_PATH = '/C'")]
    [InlineData("/C/B", "<C><B/><B/></C>", "is in the file more than once", "use ROOT_PATH = '/C'")]
    [InlineData("/C/B", "<C><B><T lang='en'>a</T></B><B><T lang='en'>b</T></B></C>", "is in the file more than once", "use ROOT_PATH = '/C'")]
    [InlineData("/Envelope/Katalog", null, "is not in the file", "use ROOT_PATH = '/Envelope'")]
    [InlineData("Books", null, "is not in the file", "Use the path from the root of the file.")]
    public async Task A_root_path_that_gives_no_rows_is_an_error(string rootPath, string? xml, string problem, string advice)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => BooksAsync(rootPath, xml));
        Assert.Contains($"ROOT_PATH '{rootPath}' {problem}.", error.Message);
        Assert.Contains(advice, error.Message);
    }

    [Fact]
    public async Task An_empty_container_has_no_rows() => Assert.Equal("", await BooksAsync("/C/B", "<C><B/></C>"));

    // Names after a dot

    [Theory]
    [Trait("CompatBreak", "0.25")]
    [InlineData("Summary")]
    [InlineData("Page")]
    [InlineData("User")]
    [InlineData("Usage")]
    [InlineData("Alert")]
    public async Task A_sheet_can_have_the_name_of_a_report_word(string sheet) => Assert.Equal("2", Text(await RunAsync($"""
        CREATE CONNECTION xl AS EXCEL(PATH='{At("s.xlsx")}');
        SELECT 1 AS id INTO xl.First;
        SELECT 2 AS id INTO xl.{sheet};
        SELECT id FROM xl.{sheet};
        """)));

    [Theory]
    [InlineData("SELECT * FROM db.Summary s;", "s")]
    [InlineData("SELECT * FROM db.Summary;", "")]
    [InlineData("SELECT * FROM db.dbo.Report AS r;", "r")]
    public void A_report_word_after_a_dot_is_the_table(string sql, string alias)
    {
        var from = Assert.IsType<SelectStatement>(new Parser(new Lexer(sql).Tokenize(), sql).Parse().Statements.Single()).FromTable!;
        Assert.Equal("db", from.ConnectionName);
        Assert.Contains(from.TableName, new[] { "Summary", "Report" });
        Assert.Equal(alias, from.Alias ?? "");
    }

    [Fact]
    public async Task The_error_for_a_sheet_list_names_both_columns()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(
            $"CREATE CONNECTION xl AS EXCEL(PATH='{At("n.xlsx")}');\nSELECT 1 AS id INTO xl.Overview;\nSELECT Nme FROM xl._sheets;"));
        Assert.Contains("sheet_index, sheet_name", error.Message);
    }

    // DIRECTORY

    [Fact]
    [Trait("CompatBreak", "0.25")]
    public async Task A_missing_folder_is_an_error()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(
            $"CREATE CONNECTION d AS DIRECTORY(PATH='{At("missing")}', CREATE=OFF);\nSELECT * FROM d;"));
        Assert.Contains("does not exist", error.Message);
        Assert.False(Directory.Exists(At("missing")));
    }
}
