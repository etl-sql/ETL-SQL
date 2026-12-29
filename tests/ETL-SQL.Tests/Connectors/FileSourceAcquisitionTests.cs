using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// #181 (QA FND-014): the file source acquisition contract. A source file that is missing, is a
/// directory, or cannot be opened is an error, never a successful read of zero rows. A file with
/// no rows keeps the schema it legitimately has, and no column is invented for one it lacks.
/// Destination preparation is separate from source acquisition and keeps its existing behavior.
/// </summary>
[Trait("CompatBreak", "0.24")]
public sealed class FileSourceAcquisitionTests : IDisposable
{
    private readonly string _root;

    public FileSourceAcquisitionTests()
    {
        // CWD-relative, like the policy tests, so the local safe-zone rules treat every path alike.
        _root = Path.GetFullPath($"fsa_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.Combine(_root, "subdir"));
        File.WriteAllText(Path.Combine(_root, "full.csv"), "a,b\n1,x\n2,y\n");
        File.WriteAllText(Path.Combine(_root, "header_only.csv"), "a,b\n");
        File.WriteAllText(Path.Combine(_root, "zero.csv"), "");
        File.WriteAllText(Path.Combine(_root, "empty_array.json"), "[]");
    }

    public void Dispose()
    {
        EnterprisePolicyRuntime.SetCurrent(EffectiveEnterprisePolicy.Standalone);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string P(string name) => Path.Combine(_root, name);

    public static TheoryData<string, string> Connectors => new()
    {
        { "FLATFILE", "csv" },
        { "JSON", "json" },
        { "PARQUET", "parquet" },
        { "XML", "xml" },
        { "EXCEL", "xlsx" },
        { "AVRO", "avro" },
    };

    // ---- 1. Missing source files ----------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Connectors))]
    public async Task AMissingSourceFileIsAnError(string type, string ext)
    {
        var (evaluator, error) = await Run($"CREATE CONNECTION c AS {type}(PATH='{P($"nope.{ext}")}'); SELECT a INTO #t FROM c;");

        var failure = Assert.IsAssignableFrom<ExecutionException>(error);
        Assert.Contains($"nope.{ext}", failure.Message);
        Assert.Contains("not found", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(evaluator.Connections.ContainsKey("#t"));
    }

    [Theory]
    [InlineData("SELECT * INTO #t FROM c;")]
    [InlineData("SELECT a FROM c.FILE;")]
    [InlineData("SELECT COUNT(*) AS n INTO #t FROM c;")]
    [InlineData("SELECT a INTO #t FROM c ORDER BY a;")]
    public async Task EveryQueryShapeOverAMissingCsvIsAnError(string query)
    {
        var (evaluator, error) = await Run($"CREATE CONNECTION c AS FLATFILE(PATH='{P("nope.csv")}'); {query}");

        Assert.Contains("not found", Assert.IsAssignableFrom<ExecutionException>(error).Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(evaluator.Connections.ContainsKey("#t"));
    }

    // ---- 2. Directory paths as sources ----------------------------------------------------------

    [Theory]
    [MemberData(nameof(Connectors))]
    public async Task ADirectoryGivenAsASourceIsAnError(string type, string ext)
    {
        _ = ext;
        var (evaluator, error) = await Run($"CREATE CONNECTION c AS {type}(PATH='{P("subdir")}'); SELECT a INTO #t FROM c;");

        var failure = Assert.IsAssignableFrom<ExecutionException>(error);
        Assert.Contains("directory", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(evaluator.Connections.ContainsKey("#t"));
    }

    // ---- 3. Valid populated and valid empty sources --------------------------------------------

    [Theory]
    [MemberData(nameof(Connectors))]
    public async Task APopulatedSourceStillReadsItsRows(string type, string ext)
    {
        var (_, made) = await Run(Seed + $"CREATE CONNECTION d AS {type}(PATH='{P($"made.{ext}")}'); INSERT INTO d SELECT a, b FROM #seed;");
        Assert.Null(made);

        var (evaluator, error) = await Run($"CREATE CONNECTION c AS {type}(PATH='{P($"made.{ext}")}'); SELECT a, b INTO #t FROM c;");

        Assert.Null(error);
        Assert.Equal(2, await RowCount(evaluator, "#t"));
    }

    [Fact]
    public async Task AnEmptyJsonArrayIsAValidEmptySourceWithNoColumns()
    {
        var (evaluator, error) = await Run($"CREATE CONNECTION c AS JSON(PATH='{P("empty_array.json")}'); SELECT * INTO #t FROM c;");

        Assert.Null(error);
        Assert.Empty(await Columns(evaluator, "#t"));
        Assert.Equal(0, await RowCount(evaluator, "#t"));
    }

    [Fact]
    public async Task AZeroByteCsvIsAnEmptySourceWithNoColumns()
    {
        var (evaluator, error) = await Run($"CREATE CONNECTION c AS FLATFILE(PATH='{P("zero.csv")}'); SELECT * INTO #t FROM c;");

        Assert.Null(error);
        Assert.Empty(await Columns(evaluator, "#t"));
        Assert.Equal(0, await RowCount(evaluator, "#t"));
    }

    // ---- 4. Header-only CSV keeps its schema ----------------------------------------------------

    [Theory]
    [InlineData("SELECT * INTO #t FROM c;")]
    [InlineData("SELECT a, b INTO #t FROM c;")]
    [InlineData("SELECT * INTO #t FROM c.FILE;")]
    public async Task AHeaderOnlyCsvKeepsItsHeaderColumns(string query)
    {
        var (evaluator, error) = await Run($"CREATE CONNECTION c AS FLATFILE(PATH='{P("header_only.csv")}'); {query}");

        Assert.Null(error);
        Assert.Equal(["a", "b"], await Columns(evaluator, "#t"));
        Assert.Equal(0, await RowCount(evaluator, "#t"));
    }

    // ---- 5. Declared schemas with zero rows -----------------------------------------------------

    [Theory]
    [InlineData("zero.csv")]
    [InlineData("header_only.csv")]
    public async Task ATemplateSchemaNamesTheColumnsOfAnEmptyCsv(string file)
    {
        var (evaluator, error) = await Run(
            "CREATE TABLE #tmpl (a VARCHAR(10), b VARCHAR(10)); " +
            $"CREATE CONNECTION c AS FLATFILE(PATH='{P(file)}', TEMPLATE = '#tmpl'); SELECT * INTO #t FROM c;");

        Assert.Null(error);
        Assert.Equal(["a", "b"], await Columns(evaluator, "#t"));
        Assert.Equal(0, await RowCount(evaluator, "#t"));
    }

    [Fact]
    public async Task AZeroRowParquetFileKeepsTheSchemaInItsMetadata()
    {
        var (_, made) = await Run(
            "CREATE TABLE #none (a INT, b VARCHAR(10)); " +
            $"CREATE CONNECTION d AS PARQUET(PATH='{P("none.parquet")}'); SELECT a, b INTO d FROM #none;");
        Assert.Null(made);
        Assert.True(File.Exists(P("none.parquet")));

        var (evaluator, error) = await Run($"CREATE CONNECTION c AS PARQUET(PATH='{P("none.parquet")}'); SELECT * INTO #t FROM c;");

        Assert.Null(error);
        Assert.Equal(["a", "b"], await Columns(evaluator, "#t"));
        Assert.Equal(0, await RowCount(evaluator, "#t"));
    }

    // ---- 6. Unknown column references -----------------------------------------------------------

    [Theory]
    [InlineData("header_only.csv", "SELECT zz INTO #t FROM c;", "zz")]
    [InlineData("header_only.csv", "SELECT a INTO #t FROM c WHERE zz = '1';", "zz")]
    [InlineData("header_only.csv", "SELECT UPPER(zz) AS u INTO #t FROM c;", "zz")]
    [InlineData("full.csv", "SELECT zz INTO #t FROM c;", "zz")]
    [InlineData("zero.csv", "SELECT a INTO #t FROM c;", "a")]
    public async Task AnUnknownColumnIsAnErrorWhetherOrNotTheSourceHasRows(string file, string query, string name)
    {
        var (evaluator, error) = await Run($"CREATE CONNECTION c AS FLATFILE(PATH='{P(file)}'); {query}");

        var failure = Assert.IsAssignableFrom<ExecutionException>(error);
        Assert.Contains($"'{name}'", failure.Message);
        Assert.False(evaluator.Connections.ContainsKey("#t"));
    }

    [Fact]
    public async Task AColumnOfAnEmptyJsonArrayIsUnknown()
    {
        var (_, error) = await Run($"CREATE CONNECTION c AS JSON(PATH='{P("empty_array.json")}'); SELECT a INTO #t FROM c;");

        Assert.Contains("'a'", Assert.IsAssignableFrom<ExecutionException>(error).Message);
    }

    [Fact]
    public async Task AKnownColumnOfAHeaderOnlyCsvReadsZeroRows()
    {
        var (evaluator, error) = await Run($"CREATE CONNECTION c AS FLATFILE(PATH='{P("header_only.csv")}'); SELECT b INTO #t FROM c WHERE a = '1';");

        Assert.Null(error);
        Assert.Equal(["b"], await Columns(evaluator, "#t"));
    }

    // Re-review C1-F1 (a qualified read) and C1-F2 (an alias that repeats the unknown name): the same error whether
    // or not the file has rows, and no #t is left behind.
    [Theory]
    [InlineData("header_only.csv", "SELECT zz INTO #t FROM c.FILE;")]
    [InlineData("full.csv", "SELECT zz INTO #t FROM c.FILE;")]
    [InlineData("header_only.csv", "SELECT x.zz INTO #t FROM c.FILE x;")]
    [InlineData("full.csv", "SELECT x.zz INTO #t FROM c.FILE x;")]
    [InlineData("header_only.csv", "SELECT a INTO #t FROM c.FILE WHERE zz = '1';")]
    [InlineData("full.csv", "SELECT a INTO #t FROM c.FILE WHERE zz = '1';")]
    [InlineData("header_only.csv", "SELECT zz AS zz INTO #t FROM c;")]
    [InlineData("full.csv", "SELECT zz AS zz INTO #t FROM c;")]
    [InlineData("header_only.csv", "SELECT zz AS zz INTO #t FROM c.FILE;")]
    [InlineData("full.csv", "SELECT zz AS zz INTO #t FROM c.FILE;")]
    [InlineData("header_only.csv", "SELECT a AS y, zz AS zz INTO #t FROM c;")]
    [InlineData("full.csv", "SELECT a AS y, zz AS zz INTO #t FROM c;")]
    public async Task AQualifiedReadOrASelfAliasDoesNotHideAnUnknownColumn(string file, string query)
    {
        var (evaluator, error) = await Run($"CREATE CONNECTION c AS FLATFILE(PATH='{P(file)}'); {query}");

        var failure = Assert.IsAssignableFrom<ExecutionException>(error);
        Assert.Matches("'(x\\.)?zz'", failure.Message);
        Assert.False(evaluator.Connections.ContainsKey("#t"));
    }

    [Theory]
    [InlineData("SELECT b INTO #t FROM c.FILE;", "b")]
    [InlineData("SELECT x.b INTO #t FROM c.FILE x;", "b")]
    [InlineData("SELECT c.FILE.b INTO #t FROM c.FILE;", "b")]
    [InlineData("SELECT FILE.b INTO #t FROM c.FILE;", "b")]
    [InlineData("SELECT b AS b INTO #t FROM c;", "b")]
    [InlineData("SELECT b AS bb, bb AS b2 INTO #t FROM c;", "bb,b2")]
    [InlineData("SELECT b AS bb INTO #t FROM c.FILE ORDER BY bb;", "bb")]
    public async Task QualifiedReadsAndLateralAliasesStillBind(string query, string columns)
    {
        foreach (var file in new[] { "full.csv", "header_only.csv" }) // the populated file first: it shows the form is legal
        {
            var (evaluator, error) = await Run($"CREATE CONNECTION c AS FLATFILE(PATH='{P(file)}'); {query}");

            Assert.True(error == null, $"{file}: {error?.Message}");
            Assert.Equal(columns.Split(','), await Columns(evaluator, "#t"));
        }
    }

    // Review item 3: wherever a zero-row source has a known schema, names are checked exactly as on the same source
    // with rows. Each case builds a populated file and an empty one of the same shape, then runs the same queries on both.
    public static TheoryData<string> SchemaShapes => new()
    {
        "PARQUET", "AVRO", "EXCEL_HEADER_ROW", "CSV_TEMPLATE", "CSV_HEADER_FILE",
    };

    [Theory]
    [MemberData(nameof(SchemaShapes))]
    public async Task AZeroRowSourceWithAKnownSchemaChecksNamesLikeAPopulatedOne(string shape)
    {
        foreach (var populated in new[] { true, false })
        {
            var connection = await MakeSchemaShape(shape, populated);
            var label = $"{shape} {(populated ? "populated" : "empty")}";

            var (known, knownError) = await Run(Template + connection + "SELECT b INTO #t FROM c WHERE a = '1' OR a IS NULL;");
            Assert.True(knownError == null, $"{label}: {knownError?.Message}");
            Assert.Equal(["b"], await Columns(known, "#t"));

            foreach (var query in new[] { "SELECT zz INTO #t FROM c;", "SELECT a INTO #t FROM c WHERE zz = '1';" })
            {
                var (evaluator, error) = await Run(Template + connection + query);
                Assert.True(error is ExecutionException && error.Message.Contains("'zz'"), $"{label} {query}: {error?.Message ?? "no error"}");
                Assert.False(evaluator.Connections.ContainsKey("#t"), label);
            }

            var (all, allError) = await Run(Template + connection + "SELECT * INTO #t FROM c;");
            Assert.True(allError == null, $"{label}: {allError?.Message}");
            Assert.Equal(["a", "b"], await Columns(all, "#t"));
        }
    }

    [Theory]
    [InlineData("XML", "xml", "<root/>")]
    [InlineData("FLATFILE", "csv", "")]
    public async Task AZeroRowSourceWithoutASchemaHasNoColumns(string type, string ext, string content)
    {
        // Decision D-3: no fabricated schema. A header-less CSV and an XML file without rows have no columns.
        File.WriteAllText(P("noschema." + ext), content);
        var options = type == "FLATFILE" ? ", HEADER='OFF'" : "";

        var (_, error) = await Run($"CREATE CONNECTION c AS {type}(PATH='{P("noschema." + ext)}'{options}); SELECT a INTO #t FROM c;");

        Assert.Contains("'a'", Assert.IsAssignableFrom<ExecutionException>(error).Message);
    }

    private const string Template = "CREATE TABLE #tpl (a VARCHAR(10), b VARCHAR(10)); ";

    private async Task<string> MakeSchemaShape(string shape, bool populated)
    {
        var name = $"shape_{shape.ToLowerInvariant()}_{(populated ? "full" : "empty")}";
        switch (shape)
        {
            case "PARQUET":
            case "AVRO":
                {
                    var path = P($"{name}.{shape.ToLowerInvariant()}");
                    var (_, made) = await Run(
                        "CREATE TABLE #src (a VARCHAR(10), b VARCHAR(10)); " + (populated ? "INSERT INTO #src VALUES ('1', 'x'); " : "") +
                        $"CREATE CONNECTION d AS {shape}(PATH='{path}'); INSERT INTO d SELECT a, b FROM #src;");
                    Assert.Null(made);
                    return $"CREATE CONNECTION c AS {shape}(PATH='{path}'); ";
                }
            case "EXCEL_HEADER_ROW":
                {
                    var path = P($"{name}.xlsx");
                    var rows = new List<Dictionary<string, object?>> { new() { ["C1"] = "a", ["C2"] = "b" } };
                    if (populated) rows.Add(new() { ["C1"] = "1", ["C2"] = "x" });
                    MiniExcelLibs.MiniExcel.SaveAs(path, rows, printHeader: false);
                    return $"CREATE CONNECTION c AS EXCEL(PATH='{path}'); ";
                }
            case "CSV_TEMPLATE":
                File.WriteAllText(P($"{name}.csv"), populated ? "a,b\n1,x\n" : "a,b\n");
                return $"CREATE CONNECTION c AS FLATFILE(PATH='{P($"{name}.csv")}', TEMPLATE='#tpl'); ";
            case "CSV_HEADER_FILE":
                File.WriteAllText(P($"{name}.csv"), populated ? "1,x\n" : "");
                return $"CREATE CONNECTION c AS FLATFILE(PATH='{P($"{name}.csv")}', HEADER='a,b'); ";
            default:
                throw new ArgumentOutOfRangeException(nameof(shape));
        }
    }

    // ---- TRUNCATE keeps a valid empty file (review item 2) -----------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData(", COMPRESSION='GZIP'")]
    public async Task TruncatingAParquetFileLeavesAValidEmptyFileWithItsSchema(string options)
    {
        var path = P("trunc.parquet");
        var (_, made) = await Run(
            "CREATE TABLE #src (a INT, b VARCHAR(10)); INSERT INTO #src VALUES (1, 'x'), (2, 'y'); " +
            $"CREATE CONNECTION d AS PARQUET(PATH='{path}'{options}); INSERT INTO d SELECT a, b FROM #src;");
        Assert.Null(made);

        var (evaluator, error) = await Run($"CREATE CONNECTION c AS PARQUET(PATH='{path}'{options}); TRUNCATE TABLE c; SELECT * INTO #t FROM c;");

        Assert.Null(error);
        Assert.True(File.Exists(path));
        Assert.Equal(["a", "b"], await Columns(evaluator, "#t"));
        Assert.Equal(0, await RowCount(evaluator, "#t"));

        // The schema is the file's own, so INSERT appends to it and an unknown name still fails.
        var (appended, appendError) = await Run(
            "CREATE TABLE #more (a INT, b VARCHAR(10)); INSERT INTO #more VALUES (3, 'z'); " +
            $"CREATE CONNECTION c AS PARQUET(PATH='{path}'{options}); INSERT INTO c SELECT a, b FROM #more; SELECT * INTO #t FROM c;");
        Assert.Null(appendError);
        Assert.Equal(1, await RowCount(appended, "#t"));
        var (_, unknown) = await Run($"CREATE CONNECTION c AS PARQUET(PATH='{path}'); TRUNCATE TABLE c; SELECT zz INTO #t FROM c;");
        Assert.Contains("'zz'", Assert.IsAssignableFrom<ExecutionException>(unknown).Message);
    }

    [Fact]
    public async Task TruncatingAParquetFileWithAnUnreadableSchemaFailsAndKeepsIt()
    {
        // Re-review C1-F3: the compatibility change. TRUNCATE used to delete any file; it now reads the schema to
        // keep it, so a file whose footer cannot be read is an error and the file is left as it was.
        var path = P("broken.parquet");
        File.WriteAllText(path, "unreadable footer");
        var before = File.ReadAllBytes(path);

        var (_, error) = await Run($"CREATE CONNECTION c AS PARQUET(PATH='{path}'); TRUNCATE TABLE c;");

        var failure = Assert.IsAssignableFrom<ExecutionException>(error);
        Assert.Contains("Parquet", failure.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(Directory.EnumerateFiles(_root, "broken.parquet.etl-stage-*"));
    }

    [Fact]
    public async Task DeleteFileStillRemovesAParquetFile()
    {
        var path = P("gone.parquet");
        var (_, made) = await Run(
            "CREATE TABLE #src (a INT); INSERT INTO #src VALUES (1); " +
            $"CREATE CONNECTION d AS PARQUET(PATH='{path}'); INSERT INTO d SELECT a FROM #src;");
        Assert.Null(made);

        var (_, error) = await Run($"DELETE FILE '{path}'; CREATE CONNECTION c AS PARQUET(PATH='{path}'); SELECT * INTO #t FROM c;");

        Assert.False(File.Exists(path));
        Assert.Contains("gone.parquet", Assert.IsAssignableFrom<ExecutionException>(error).Message);
    }

    // ---- 7. TRY/CATCH, 8. EXPECT SCHEMA, 9. optional sources -------------------------------------

    [Fact]
    public async Task TryCatchCatchesAMissingSource()
    {
        var (evaluator, error) = await Run(
            $"CREATE CONNECTION c AS FLATFILE(PATH='{P("nope.csv")}'); " +
            "BEGIN TRY SELECT a INTO #t FROM c; PRINT 'NO_ERROR'; END TRY " +
            "BEGIN CATCH PRINT 'CAUGHT ' + ERROR_MESSAGE(); END CATCH;");

        Assert.Null(error);
        var messages = Messages(evaluator);
        Assert.DoesNotContain(messages, m => m.Contains("NO_ERROR"));
        Assert.Contains(messages, m => m.StartsWith("CAUGHT ") && m.Contains("nope.csv"));
    }

    [Fact]
    public async Task ExpectSchemaNeverPassesAfterAFailedAcquisition()
    {
        var (evaluator, error) = await Run(
            $"CREATE CONNECTION c AS FLATFILE(PATH='{P("nope.csv")}', STRICT_SCHEMA = ON); " +
            "SELECT a, b INTO #t FROM c; EXPECT SCHEMA #t (a VARCHAR, b VARCHAR); PRINT 'SILENT_ZERO_PASS';");

        Assert.IsAssignableFrom<ExecutionException>(error);
        Assert.DoesNotContain(Messages(evaluator), m => m.Contains("SILENT_ZERO_PASS"));
    }

    [Fact]
    public async Task ExpectSchemaAfterACaughtFailureFindsNoTable()
    {
        var (evaluator, error) = await Run(
            $"CREATE CONNECTION c AS FLATFILE(PATH='{P("nope.csv")}'); " +
            "BEGIN TRY SELECT a, b INTO #t FROM c; END TRY BEGIN CATCH PRINT 'CAUGHT'; END CATCH; " +
            "EXPECT SCHEMA #t (a VARCHAR, b VARCHAR); PRINT 'SILENT_ZERO_PASS';");

        Assert.NotNull(error);
        Assert.Contains(Messages(evaluator), m => m == "CAUGHT");
        Assert.DoesNotContain(Messages(evaluator), m => m.Contains("SILENT_ZERO_PASS"));
    }

    [Theory]
    [InlineData("nope.csv", "SKIPPED", 0)]
    [InlineData("full.csv", "READ", 2)]
    public async Task FileExistsGuardsAnOptionalSource(string file, string expected, int rows)
    {
        var (evaluator, error) = await Run(
            $"CREATE CONNECTION c AS FLATFILE(PATH='{P(file)}'); " +
            $"IF FILE_EXISTS('{P(file)}') BEGIN SELECT a INTO #t FROM c; PRINT 'READ'; END ELSE PRINT 'SKIPPED';");

        Assert.Null(error);
        Assert.Contains(Messages(evaluator), m => m == expected);
        if (rows > 0) Assert.Equal(rows, await RowCount(evaluator, "#t"));
    }

    // ---- 10. Missing destinations (D-4 inventory) ------------------------------------------------

    public static TheoryData<string, string, string> CreatingWrites => new()
    {
        { "FLATFILE", "csv", "SELECT a, b INTO d FROM s;" },
        { "FLATFILE", "csv", "INSERT INTO d SELECT a, b FROM s;" },
        { "FLATFILE", "csv", "INSERT INTO d (a, b) SELECT a, b FROM s;" },
        { "JSON", "json", "SELECT a, b INTO d FROM s;" },
        { "JSON", "json", "INSERT INTO d SELECT a, b FROM s;" },
        { "PARQUET", "parquet", "SELECT a, b INTO d FROM s;" },
        { "PARQUET", "parquet", "INSERT INTO d SELECT a, b FROM s;" },
        { "XML", "xml", "SELECT a, b INTO d FROM s;" },
        { "EXCEL", "xlsx", "INSERT INTO d SELECT a, b FROM s;" },
        { "AVRO", "avro", "INSERT INTO d SELECT a, b FROM s;" },
    };

    [Theory]
    [MemberData(nameof(CreatingWrites))]
    public async Task AWriteThatCreatesItsDestinationStillDoes(string type, string ext, string statement)
    {
        var (_, error) = await Run(Sources + $"CREATE CONNECTION d AS {type}(PATH='{P($"new.{ext}")}'); {statement}");
        Assert.Null(error);

        var (evaluator, readBack) = await Run($"CREATE CONNECTION d AS {type}(PATH='{P($"new.{ext}")}'); SELECT a, b INTO #t FROM d;");
        Assert.Null(readBack);
        Assert.Equal(2, await RowCount(evaluator, "#t"));
    }

    [Theory]
    [InlineData("FLATFILE", "csv", "DELETE FROM d WHERE a = '1';")]
    [InlineData("FLATFILE", "csv", "UPDATE d SET b = 'z' WHERE a = '1';")]
    [InlineData("JSON", "json", "DELETE FROM d WHERE a = '1';")]
    [InlineData("JSON", "json", "UPDATE d SET b = 'z' WHERE a = '1';")]
    public async Task DeleteAndUpdateOnAMissingFileFailWithoutCreatingIt(string type, string ext, string statement)
    {
        // PO direction 2026-12-13: a missing UPDATE, DELETE or MERGE destination is an error and no
        // empty file is created. Before #181 the statement succeeded and left an empty file.
        var (_, error) = await Run($"CREATE CONNECTION d AS {type}(PATH='{P($"absent.{ext}")}'); {statement}");

        Assert.Contains($"absent.{ext}", Assert.IsAssignableFrom<ExecutionException>(error).Message);
        Assert.False(File.Exists(P($"absent.{ext}")));
    }

    [Theory]
    [InlineData("SELECT a, b INTO d FROM bad;")]
    [InlineData("INSERT INTO d SELECT a, b FROM bad;")]
    public async Task ASourceThatFailsAfterItOpensLeavesAnExistingDestinationUntouched(string statement)
    {
        // An existence check is not enough: the zero-byte JSON file exists and opens, and fails only
        // once the reader parses it. The CSV destination replaces itself through a staging file.
        File.WriteAllText(P("dest.csv"), "a,b\n7,keep\n8,keep\n");
        File.WriteAllText(P("bad.json"), "");

        var (_, error) = await Run(
            $"CREATE CONNECTION bad AS JSON(PATH='{P("bad.json")}'); " +
            $"CREATE CONNECTION d AS FLATFILE(PATH='{P("dest.csv")}'); {statement}");

        Assert.NotNull(error);
        Assert.Equal("a,b\n7,keep\n8,keep\n", File.ReadAllText(P("dest.csv")).Replace("\r", ""));
    }

    [Fact]
    public async Task AMissingSourceLeavesAnExistingTempTableUntouched()
    {
        // A temp table is emptied before it is loaded, so only acquiring the source first keeps its rows.
        var (evaluator, error) = await Run(Sources +
            "CREATE TABLE #t (a VARCHAR(10), b VARCHAR(10)); INSERT INTO #t VALUES ('7', 'keep'); SELECT a, b INTO #t FROM m;");

        Assert.Contains("missing.csv", Assert.IsAssignableFrom<ExecutionException>(error).Message);
        Assert.Equal(1, await RowCount(evaluator, "#t"));
    }

    [Fact]
    public async Task ASelectIntoATempTableFromASourceThatFailsLaterLeavesNoTable()
    {
        File.WriteAllText(P("bad.json"), "");

        var (evaluator, error) = await Run($"CREATE CONNECTION bad AS JSON(PATH='{P("bad.json")}'); SELECT a INTO #t FROM bad;");

        Assert.NotNull(error);
        Assert.False(evaluator.Connections.ContainsKey("#t"));
    }

    [Fact]
    public async Task ReplacingAFileWithAnEmptyResultStillEmptiesIt()
    {
        // The staged replacement must keep the old outcome for an empty result: a file with the
        // header only, not the previous rows.
        File.WriteAllText(P("dest.csv"), "a,b\n7,keep\n");

        var (_, error) = await Run(Sources + $"CREATE CONNECTION d AS FLATFILE(PATH='{P("dest.csv")}'); SELECT a, b INTO d FROM s WHERE a = 'none';");

        Assert.Null(error);
        Assert.DoesNotContain("keep", File.ReadAllText(P("dest.csv")));
    }

    // Review F-1: a staged replacement takes the query's columns. The existing file's columns must not relabel,
    // reorder, drop or pad the new rows. full.csv is a,b = (1,x), (2,y).
    public static TheoryData<string, string> ExistingShapes => new()
    {
        { "different", "x,y\n7,keep\n" },
        { "fewer", "a\n7\n" },
        { "more", "a,b,c\n7,keep,old\n" },
        { "reordered", "b,a\nkeep,7\n" },
        { "overlapping", "a,z\n7,old\n" },
    };

    [Theory]
    [MemberData(nameof(ExistingShapes))]
    public async Task SelectIntoAnExistingCsvWritesTheQueryColumnsWhateverTheOldFileHad(string shape, string existing)
    {
        File.WriteAllText(P("dest.csv"), existing);

        var (_, error) = await Run(Sources + $"CREATE CONNECTION d AS FLATFILE(PATH='{P("dest.csv")}'); SELECT a, b INTO d FROM s;");

        Assert.True(error == null, $"{shape}: {error?.Message}");
        Assert.Equal("a,b\n1,x\n2,y\n", File.ReadAllText(P("dest.csv")).Replace("\r", ""));
    }

    [Theory]
    [MemberData(nameof(ExistingShapes))]
    public async Task SelectIntoAnExistingJsonWritesTheQueryColumnsWhateverTheOldFileHad(string shape, string existing)
    {
        // The same shapes as JSON objects.
        var lines = existing.TrimEnd('\n').Split('\n');
        var keys = lines[0].Split(',');
        var values = lines[1].Split(',');
        var old = "[{" + string.Join(",", keys.Select((k, i) => $"\"{k}\":\"{values[i]}\"")) + "}]";
        File.WriteAllText(P("dest.json"), old);

        var (_, error) = await Run(Sources + $"CREATE CONNECTION d AS JSON(PATH='{P("dest.json")}'); SELECT a, b INTO d FROM s;");

        Assert.True(error == null, $"{shape}: {error?.Message}");
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(P("dest.json")));
        var rows = doc.RootElement.EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        foreach (var row in rows)
            Assert.Equal(["a", "b"], row.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(["1", "2"], rows.Select(r => r.GetProperty("a").ToString()).ToArray());
        Assert.Equal(["x", "y"], rows.Select(r => r.GetProperty("b").ToString()).ToArray());
    }

    [Theory]
    [InlineData("INSERT INTO d (a, b) SELECT a, b FROM s", "x,1\ny,2\n")]
    [InlineData("INSERT INTO d SELECT b, a FROM s", "x,1\ny,2\n")]
    [InlineData("INSERT INTO d SELECT a, b FROM s", "1,x\n2,y\n")] // By position (#352), with a warning.
    [InlineData("INSERT INTO d (a) SELECT a FROM s", ",1\n,2\n")]
    public async Task InsertIntoAnExistingCsvStillFollowsTheFileColumns(string insert, string added)
    {
        // Appending is not replacing: the rows still take the existing file's column order.
        File.WriteAllText(P("dest.csv"), "b,a\nkeep,7\n");

        var (_, error) = await Run(Sources + $"CREATE CONNECTION d AS FLATFILE(PATH='{P("dest.csv")}'); {insert};");

        Assert.Null(error);
        Assert.Equal("b,a\nkeep,7\n" + added, File.ReadAllText(P("dest.csv")).Replace("\r", ""));
    }

    [Fact]
    public async Task InsertIntoAnExistingCsvRefusesAColumnThatItsHeaderDoesNotHave()
    {
        File.WriteAllText(P("dest.csv"), "b,a\nkeep,7\n");

        var (_, error) = await Run(Sources + $"CREATE CONNECTION d AS FLATFILE(PATH='{P("dest.csv")}'); INSERT INTO d (a, other) SELECT a, b FROM s;");

        Assert.Contains("Unknown column 'other'", error!.Message);
        Assert.Equal("b,a\nkeep,7\n", File.ReadAllText(P("dest.csv")).Replace("\r", ""));
    }

    [Fact]
    public async Task MergeIntoAMissingCsvIsRefusedInsteadOfWritingBlankRows()
    {
        // Before #181 this wrote two blank lines and lost both rows (D-4 contract question Q-1).
        var (_, error) = await Run(Sources +
            $"CREATE CONNECTION d AS FLATFILE(PATH='{P("absent.csv")}'); " +
            "MERGE INTO d AS t USING s AS src ON t.a = src.a WHEN NOT MATCHED THEN INSERT (a, b) VALUES (src.a, src.b);");

        var failure = Assert.IsAssignableFrom<ExecutionException>(error);
        Assert.Contains("absent.csv", failure.Message);
        Assert.False(File.Exists(P("absent.csv")));
    }

    // ---- 11. Directory and inaccessible destinations --------------------------------------------

    [Theory]
    [InlineData("SELECT a, b INTO d FROM s;")]
    [InlineData("INSERT INTO d SELECT a, b FROM s;")]
    [InlineData("DELETE FROM d WHERE a = '1';")]
    [InlineData("UPDATE d SET b = 'z';")]
    public async Task ADirectoryDestinationIsAnError(string statement)
    {
        var (_, error) = await Run(Sources + $"CREATE CONNECTION d AS FLATFILE(PATH='{P("subdir")}'); {statement}");

        Assert.NotNull(error);
        Assert.True(Directory.Exists(P("subdir")));
        Assert.Empty(Directory.GetFileSystemEntries(P("subdir")));
    }

    [Theory]
    [InlineData("INSERT INTO d SELECT a, b FROM s;")]
    [InlineData("DELETE FROM d WHERE a = '7';")]
    [InlineData("SELECT a, b INTO #t FROM d;")]
    public async Task ALockedFileIsAnErrorNotAnEmptyTable(string statement)
    {
        File.WriteAllText(P("locked.csv"), "a,b\n7,keep\n");
        Exception? error;
        using (new FileStream(P("locked.csv"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            (_, error) = await Run(Sources + $"CREATE CONNECTION d AS FLATFILE(PATH='{P("locked.csv")}'); {statement}");

        Assert.NotNull(error);
        Assert.Equal("a,b\n7,keep\n", File.ReadAllText(P("locked.csv")).Replace("\r", ""));
    }

    [Fact]
    public async Task ALockedSourceIsCatchable()
    {
        File.WriteAllText(P("locked.csv"), "a,b\n7,keep\n");
        Exception? error;
        ETL_SQL.Engine.Evaluator evaluator;
        using (new FileStream(P("locked.csv"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            (evaluator, error) = await Run(
                $"CREATE CONNECTION c AS FLATFILE(PATH='{P("locked.csv")}'); " +
                "BEGIN TRY SELECT a INTO #t FROM c; PRINT 'NO_ERROR'; END TRY BEGIN CATCH PRINT 'CAUGHT'; END CATCH;");

        Assert.Null(error);
        Assert.Contains(Messages(evaluator), m => m == "CAUGHT");
        Assert.False(evaluator.Connections.ContainsKey("#t"));
    }

    // ---- 12. A failed source never authorizes replacing the destination -------------------------

    [Theory]
    [InlineData("SELECT a, b INTO d FROM m;")]
    [InlineData("INSERT INTO d SELECT a, b FROM m;")]
    [InlineData("MERGE INTO d AS t USING m AS src ON t.a = src.a WHEN NOT MATCHED THEN INSERT (a, b) VALUES (src.a, src.b) WHEN NOT MATCHED BY SOURCE THEN DELETE;")]
    [InlineData("DELETE FROM d WHERE a NOT IN (SELECT a FROM m);")]
    [InlineData("UPDATE d SET b = 'gone' WHERE a NOT IN (SELECT a FROM m);")]
    [InlineData("SELECT x.a, x.b INTO d FROM s AS x JOIN m AS y ON x.a = y.a;")]
    public async Task AMissingSourceLeavesAnExistingDestinationUntouched(string statement)
    {
        File.WriteAllText(P("dest.csv"), "a,b\n7,keep\n8,keep\n");

        var (_, error) = await Run(Sources + $"CREATE CONNECTION d AS FLATFILE(PATH='{P("dest.csv")}'); {statement}");

        Assert.Contains("missing.csv", Assert.IsAssignableFrom<ExecutionException>(error).Message);
        Assert.Equal("a,b\n7,keep\n8,keep\n", File.ReadAllText(P("dest.csv")).Replace("\r", ""));
    }

    // ---- 13. WHAT IF: out of scope. Under WHAT_IF, CREATE CONNECTION registers nothing, so any
    // later statement naming that connection fails with "Unknown source" (separate finding).

    // ---- 14. Connector options ---------------------------------------------------------------------

    [Theory]
    [InlineData("FLATFILE", "csv", "ALLOW_MISSING = ON")]
    [InlineData("FLATFILE", "csv", "HEADDER = 'ON'")]
    [InlineData("CSV", "csv", "SHEET = 'x'")]
    [InlineData("JSON", "json", "HEADER = 'ON'")]
    [InlineData("PARQUET", "parquet", "DELIMITER = 'COMMA'")]
    [InlineData("XML", "xml", "SHEET = 'x'")]
    [InlineData("EXCEL", "xlsx", "ROOT_PATH = 'x'")]
    [InlineData("AVRO", "avro", "HEADER = 'ON'")]
    public async Task AnUnsupportedOptionIsRejectedBeforeTheConnectionExists(string type, string ext, string option)
    {
        var (evaluator, error) = await Run($"CREATE CONNECTION c AS {type}(PATH='{P($"full.{ext}")}', {option});");

        var failure = Assert.IsAssignableFrom<ExecutionException>(error);
        Assert.Contains(option.Split(' ')[0], failure.Message);
        Assert.False(evaluator.Connections.ContainsKey("c"));
    }

    [Fact]
    public async Task AnUnsupportedOptionIsRejectedUnderWhatIfToo()
    {
        var (_, error) = await Run($"CREATE CONNECTION c AS FLATFILE(PATH='{P("full.csv")}', ALLOW_MISSING = ON);", whatIf: true);

        Assert.Contains("ALLOW_MISSING", Assert.IsAssignableFrom<ExecutionException>(error).Message);
    }

    [Theory]
    [InlineData("FLATFILE", "csv", "header = 'ON', Delimiter = 'COMMA'")]
    [InlineData("CSV", "csv", "HEADER = 'ON'")]
    [InlineData("FLATFILE", "csv", "SKIP_ERROR = 'ON', TRUNCATE_STRING = 'OFF', BOM = 'OFF'")]
    [InlineData("FLATFILE", "csv", "ENCRYPT = 'PASSWORD', PASSWORD = 'pw', ALGORITHM = 'SHA256'")]
    [InlineData("FLATFILE", "csv", "EXPECTED_HASH = 'abc', WAIT_FOR_LOCK = 'OFF', LOCK_TIMEOUT_SEC = '5'")]
    [InlineData("JSON", "json", "ROOT_PATH = 'rows', TRIM = 'ON', COMPRESS = 'OFF'")]
    [InlineData("PARQUET", "parquet", "COMPRESSION = 'SNAPPY', TRANSACTIONAL = 'OFF'")]
    [InlineData("XML", "xml", "ROOT_PATH = 'root/row', ENCODING = 'UTF8'")]
    [InlineData("EXCEL", "xlsx", "SHEET = 'Sheet1', STRICT_SCHEMA = 'OFF', START_ROW = '1'")]
    [InlineData("AVRO", "avro", "SCHEMA_FILE = 'x.avsc'")]
    public async Task SupportedOptionsAreAccepted(string type, string ext, string options)
    {
        var (evaluator, error) = await Run($"CREATE CONNECTION c AS {type}(PATH='{P($"any.{ext}")}', {options});");

        Assert.Null(error);
        Assert.True(evaluator.Connections.ContainsKey("c"));
    }

    // Review item 4: every option the connection ends up with is checked, not only the ones written in this statement.
    [Theory]
    [InlineData("CREATE OR ALTER CONNECTION c AS FLATFILE(PATH='{csv}');", "ROOT_PATH")]
    [InlineData("ALTER CONNECTION c WITH (HEADDER = 'ON');", "HEADDER")]
    [InlineData("CREATE OR ALTER CONNECTION c AS JSON(PATH='{json}', ALLOW_MISSING = ON);", "ALLOW_MISSING")]
    public async Task AnOptionCarriedIntoAFileConnectionIsCheckedToo(string change, string option)
    {
        var sql = $"CREATE CONNECTION c AS JSON(PATH='{P("full.json")}', ROOT_PATH = 'rows'); " +
                  change.Replace("{csv}", P("full.csv")).Replace("{json}", P("full.json"));

        var (evaluator, error) = await Run(sql);

        Assert.Contains($"'{option}'", Assert.IsAssignableFrom<ExecutionException>(error).Message);
        Assert.Equal("JSON", evaluator.Connections["c"].ConnectorType);
    }

    [Theory]
    [InlineData("CREATE OR ALTER CONNECTION c AS JSON(PATH='{json}', TRIM = 'ON');")]
    [InlineData("ALTER CONNECTION c WITH (TRIM = 'ON');")]
    public async Task ChangingAFileConnectionWithSupportedOptionsStillWorks(string change)
    {
        var (evaluator, error) = await Run(
            $"CREATE CONNECTION c AS JSON(PATH='{P("full.json")}', ROOT_PATH = 'rows'); " + change.Replace("{json}", P("full.json")));

        Assert.Null(error);
        Assert.Equal("rows", evaluator.Connections["c"].Options!["ROOT_PATH"]);
        Assert.Equal("ON", evaluator.Connections["c"].Options!["TRIM"]);
    }

    // ---- 15. Path security comes before acquisition ---------------------------------------------

    [Fact]
    public async Task APathOutsideTheApprovedRootsIsDeniedNotReportedMissing()
    {
        var inside = Path.Combine(_root, "inside");
        Directory.CreateDirectory(inside);
        EnterprisePolicyRuntime.SetCurrent(EnrolledPolicy(inside));

        var (_, error) = await Run($"CREATE CONNECTION c AS FLATFILE(PATH='{P("nope.csv")}'); SELECT a INTO #t FROM c;");

        Assert.NotNull(error);
        Assert.Contains("approved filesystem roots", error!.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not found", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- helpers ------------------------------------------------------------------------------------

    private const string Seed = "CREATE TABLE #seed (a VARCHAR(10), b VARCHAR(10)); INSERT INTO #seed VALUES ('1', 'x'), ('2', 'y'); ";

    private string Sources =>
        $"CREATE CONNECTION s AS FLATFILE(PATH='{P("full.csv")}'); CREATE CONNECTION m AS FLATFILE(PATH='{P("missing.csv")}'); ";

    private static async Task<(ETL_SQL.Engine.Evaluator Evaluator, Exception? Error)> Run(string sql, bool whatIf = false)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<ETL_SQL.Engine.Evaluator>();
        try
        {
            var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
            evaluator.IsWhatIf = whatIf;
            await evaluator.Evaluate(script);
            return (evaluator, null);
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            return (evaluator, ex);
        }
    }

    private static List<string> Messages(ETL_SQL.Engine.Evaluator evaluator) =>
        evaluator.Messages.Select(m => m.Message.Trim()).ToList();

    private static async Task<List<string>> Columns(ETL_SQL.Engine.Evaluator evaluator, string table) =>
        (await evaluator.Connections[table].GetColumnsAsync(default)).ToList();

    private static async Task<int> RowCount(ETL_SQL.Engine.Evaluator evaluator, string table)
    {
        var rows = 0;
        await foreach (var batch in evaluator.Connections[table].ReadBatches(1000)) rows += batch.Rows.Count;
        return rows;
    }

    private static EffectiveEnterprisePolicy EnrolledPolicy(string root)
    {
        var document = new OrganizationPolicyDocument
        {
            Filesystem = new FilesystemPolicySection { ApprovedRoots = [root], AllowedWriteExtensions = [] },
            Execution = new ExecutionPolicySection(),
        };
        return new EffectiveEnterprisePolicy(true, true, "Live", "v1", "test",
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1),
            DateTimeOffset.UtcNow, document,
            EnterprisePolicyConfiguration.Flatten(document.ToPolicyValues()));
    }
}
