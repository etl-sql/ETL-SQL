using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Engines;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Operations;

public sealed class P0ReviewRegressionTests
{
    private static async Task<Evaluator> RunScriptAsync(string sql, Action<Evaluator>? configure = null)
    {
        var sp = DependencyInjectionSetup.BuildServiceProvider();
        var eval = sp.GetRequiredService<Evaluator>();
        configure?.Invoke(eval);
        var tokens = new Lexer(sql).Tokenize();
        var script = new Parser(tokens, sql).Parse();
        await eval.Evaluate(script);
        return eval;
    }

    [Fact]
    public async Task ExternalJoin_RecursiveColumnarRepartition_MatchesMixedCaseKeysWhenCaseInsensitive()
    {
        var sp = DependencyInjectionSetup.BuildServiceProvider();
        await using var eval = sp.GetRequiredService<Evaluator>();
        eval.CaseSensitiveComparison = false;
        eval.ExternalHashPartitions = 4;
        eval.JoinSpillThreshold = 10_000_000;
        eval.MemoryGovernorPolicy = MemoryGovernorPolicy.SpillOnly;
        eval.MemoryArbiter = new MemoryGrantArbiter(64 * 1024);

        var pad = new string('p', 512);
        var leftRows = new List<Row>();
        var rightRows = new List<Row>();
        for (int i = 0; i < 40; i++)
        {
            leftRows.Add(new Row { ["k"] = $"Key_{i:D2}", ["lval"] = i });
            for (int r = 0; r < 150; r++)
            {
                rightRows.Add(new Row
                {
                    ["k"] = r % 2 == 0 ? $"key_{i:D2}" : $"KEY_{i:D2}",
                    ["rval"] = r,
                    ["pad"] = pad
                });
            }
        }

        var join = new JoinClause(
            "INNER",
            new TableReference("right"),
            new BinaryExpression(new IdentifierExpression("k"), TokenType.EQUALS, new IdentifierExpression("k")));

        var engine = new ExternalJoinEngine(eval, sp.GetRequiredService<ETL_SQL.Common.ILogger>());
        var results = await engine.ApplyHashJoinExternal(
            leftRows.ToAsyncEnumerable(),
            rightRows.ToAsyncEnumerable(),
            join,
            new List<string> { "k" },
            new List<string> { "k" }).ToListAsync();

        Assert.True(engine.ColumnarRepartitionRows > 0, "Expected recursive columnar repartitioning to trigger.");
        Assert.Equal(40 * 150, results.Count);
    }

    [Fact]
    public async Task SelectDistinctWithWhereAndOrderBy_PreservesAliasedOutputColumn()
    {
        const string sql = """
            CREATE TABLE #t (a INT, flag INT);
            INSERT INTO #t VALUES (1, 1), (2, 1), (1, 1), (3, 0);
            SELECT DISTINCT a + 10 AS x FROM #t WHERE flag = 1 ORDER BY 1;
            """;

        await using var eval = await RunScriptAsync(sql);
        Assert.NotNull(eval.LastResult);
        Assert.Equal(2, eval.LastResult!.Rows.Count);
        Assert.Equal(11m, Convert.ToDecimal(eval.LastResult.Rows[0]["x"]));
        Assert.Equal(12m, Convert.ToDecimal(eval.LastResult.Rows[1]["x"]));
    }

    [Fact]
    public async Task SpilledGroupByWithWhereAndOrderBy_PreservesAggregatedAliasColumn()
    {
        const string sql = """
            CREATE TABLE #t (g VARCHAR(20), v INT, flag INT);
            INSERT INTO #t VALUES
                ('b', 10, 1), ('b', 5, 1),
                ('a', 30, 1), ('a', 10, 1),
                ('c', 99, 0);
            SELECT g, SUM(v) AS total FROM #t WHERE flag = 1 GROUP BY g ORDER BY 2;
            """;

        await using var eval = await RunScriptAsync(sql, e =>
        {
            e.JoinSpillThreshold = 1;
            e.ExternalSortChunkSize = 1;
        });

        Assert.NotNull(eval.LastResult);
        Assert.Equal(2, eval.LastResult!.Rows.Count);
        Assert.Equal("b", eval.LastResult.Rows[0]["g"]);
        Assert.Equal(15m, Convert.ToDecimal(eval.LastResult.Rows[0]["total"]));
        Assert.Equal("a", eval.LastResult.Rows[1]["g"]);
        Assert.Equal(40m, Convert.ToDecimal(eval.LastResult.Rows[1]["total"]));
    }

    [Fact]
    public async Task ArrowSpill_TimeSpanColumn_RoundTripsPositiveNegativeAndMultiDayInRowsAndBatches()
    {
        var sp = DependencyInjectionSetup.BuildServiceProvider();
        await using var eval = sp.GetRequiredService<Evaluator>();
        var expected = new TimeSpan?[]
        {
            new TimeSpan(1, 30, 15),
            -new TimeSpan(2, 15, 0),
            new TimeSpan(1, 6, 30, 0),
            null
        };

        const string spillName = "p0_3_time_roundtrip";
        await using (var writer = await eval.SpillStore.CreateWriterAsync(spillName))
        {
            for (int i = 0; i < expected.Length; i++)
            {
                await writer.WriteRowAsync(new Row { ["id"] = (decimal)i, ["dur"] = expected[i] });
            }
        }

        // Row path
        var rowValues = new List<object?>();
        await using (var reader = await eval.SpillStore.CreateReaderAsync(spillName))
        {
            await foreach (var row in reader.AsEnumerableAsync())
                rowValues.Add(row["dur"]);
        }

        Assert.Equal(expected.Length, rowValues.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i] is null) Assert.Null(rowValues[i]);
            else Assert.Equal(expected[i]!.Value, Assert.IsType<TimeSpan>(rowValues[i]));
        }

        // Columnar batch path
        var batchValues = new List<object?>();
        await using (var reader = await eval.SpillStore.CreateReaderAsync(spillName))
        {
            var columnar = Assert.IsAssignableFrom<ETL_SQL.Core.Spill.IColumnarSpillReader>(reader);
            await foreach (var batch in columnar.AsColumnBatchesAsync())
            {
                using (batch)
                {
                    var ord = batch.Schema.GetOrdinal("dur");
                    for (int r = 0; r < batch.RowCount; r++)
                        batchValues.Add(ETL_SQL.Core.Data.ColumnBatchValues.Read(batch, ord, r));
                }
            }
        }

        Assert.Equal(expected.Length, batchValues.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i] is null) Assert.Null(batchValues[i]);
            else Assert.Equal(expected[i]!.Value, Assert.IsType<TimeSpan>(batchValues[i]));
        }
    }

    [Fact]
    public async Task ExternalWindow_SpilledPartitionReplay_RespectsCaseInsensitivityBinaryKeysAndAvgPrecision()
    {
        const string sql = """
            SET CASE_SENSITIVE OFF;
            CREATE TABLE #t (k VARCHAR(20), v INT);
            INSERT INTO #t VALUES ('alpha', 1), ('ALPHA', 2), ('beta', 10);
            SELECT k, AVG(v) OVER (PARTITION BY k) AS avg_v, COUNT(*) OVER (PARTITION BY k) AS cnt
            FROM #t;
            """;

        await using var eval = await RunScriptAsync(sql, e =>
        {
            e.WindowSpillThreshold = 1;
            e.ExternalHashPartitions = 2;
        });

        Assert.NotNull(eval.LastResult);
        Assert.Equal(3, eval.LastResult!.Rows.Count);
        var alphaRows = eval.LastResult.Rows
            .Where(r => string.Equals(r["k"]?.ToString(), "alpha", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Equal(2, alphaRows.Count);
        foreach (var r in alphaRows)
        {
            Assert.Equal(2m, Convert.ToDecimal(r["cnt"]));
            Assert.Equal(1.5m, Convert.ToDecimal(r["avg_v"]));
        }

        const string binSql = """
            CREATE TABLE #b (b VARBINARY(16), v INT);
            INSERT INTO #b VALUES ('AQID', 10), ('AQIE', 20);
            SELECT b, COUNT(*) OVER (PARTITION BY b) AS cnt FROM #b;
            """;

        await using var binEval = await RunScriptAsync(binSql, e =>
        {
            e.WindowSpillThreshold = 1;
            e.ExternalHashPartitions = 2;
        });

        Assert.NotNull(binEval.LastResult);
        Assert.Equal(2, binEval.LastResult!.Rows.Count);
        Assert.All(binEval.LastResult.Rows, r => Assert.Equal(1m, Convert.ToDecimal(r["cnt"])));
    }

    [Fact]
    public async Task EvaluatorFork_PreservesSessionSettingsAndSecurityOptions()
    {
        var sp = DependencyInjectionSetup.BuildServiceProvider();
        await using var eval = sp.GetRequiredService<Evaluator>();
        eval.CaseSensitiveComparison = true;
        eval.DateOrder = ETL_SQL.Core.Data.DateOrder.DayFirst;
        eval.MasterPassword = "secret-master-password";
        eval.SpillEncryptionEnabled = false;
        eval.DataQualityDryRun = true;
        eval.MaxRowsProcessed = 1234;
        eval.AllowedFileTypeOverrides.Add(".custom");

        var fork = (Evaluator)eval.Fork();
        Assert.True(fork.CaseSensitiveComparison);
        Assert.Equal(ETL_SQL.Core.Data.DateOrder.DayFirst, fork.DateOrder);
        Assert.Equal("secret-master-password", fork.MasterPassword);
        Assert.False(fork.SpillEncryptionEnabled);
        Assert.True(fork.DataQualityDryRun);
        Assert.Equal(1234, fork.MaxRowsProcessed);
        Assert.Contains(".custom", fork.AllowedFileTypeOverrides);

        // Isolation check: mutating fork must not mutate parent
        fork.CaseSensitiveComparison = false;
        fork.AllowedFileTypeOverrides.Add(".forkonly");
        Assert.True(eval.CaseSensitiveComparison);
        Assert.DoesNotContain(".forkonly", eval.AllowedFileTypeOverrides);
        await fork.DisposeForkAsync();

        eval.ExecutionPolicy = ExecutionPolicySnapshot.Capture(
            EffectiveEnterprisePolicy.Standalone, "test", ScriptExecutionMode.Batch, "hash") with
        {
            IsEnrolled = true,
            GovernedValues = new Dictionary<string, string?> { ["Security:RequireSpillEncryption"] = "true" }
        };
        var governedFork = (Evaluator)eval.Fork();
        try
        {
            Assert.Same(eval.ExecutionPolicy, governedFork.ExecutionPolicy);
            Assert.True(governedFork.SpillEncryptionEnabled);
        }
        finally
        {
            await governedFork.DisposeForkAsync();
        }

        const string sql = """
            SET CASE_SENSITIVE ON;
            SET DATEFORMAT DMY;
            CREATE TABLE #p (cs_eq INT, dt_month INT);
            PARALLEL
            BEGIN
                INSERT INTO #p SELECT CASE WHEN 'a' = 'A' THEN 1 ELSE 0 END, MONTH(CAST('05/04/2026' AS DATE));
            END;
            SELECT cs_eq, dt_month FROM #p;
            """;

        await using var parallelEval = await RunScriptAsync(sql);
        Assert.NotNull(parallelEval.LastResult);
        Assert.Single(parallelEval.LastResult!.Rows);
        Assert.Equal(0m, Convert.ToDecimal(parallelEval.LastResult.Rows[0]["cs_eq"]));
        Assert.Equal(4m, Convert.ToDecimal(parallelEval.LastResult.Rows[0]["dt_month"]));
    }

    [Fact]
    public async Task Transform_RespectsCaseSensitiveComparisonForDeduplicateScd2AndImputeMode()
    {
        const string sql = """
            SET CASE_SENSITIVE OFF;
            CREATE TABLE #src (k VARCHAR(20), v VARCHAR(20));
            INSERT INTO #src VALUES ('abc', 'red'), ('ABC', 'RED'), ('def', 'blue'), ('ghi', NULL);

            TRANSFORM #dedup FROM #src USING DEDUPLICATE (KEY_COLS = 'k');
            TRANSFORM #imp FROM #src USING IMPUTE (COLS = 'v', METHOD = 'MODE');

            CREATE TABLE #dim_init (k VARCHAR(20), status VARCHAR(20));
            INSERT INTO #dim_init VALUES ('k1', 'active');
            TRANSFORM #dim FROM #dim_init USING SCD2 (KEY_COLS = 'k', TRACK_COLS = 'status', EFFECTIVE_DATE = '2026-01-01');

            CREATE TABLE #inc (k VARCHAR(20), status VARCHAR(20));
            INSERT INTO #inc VALUES ('K1', 'ACTIVE');
            TRANSFORM #dim FROM #inc USING SCD2 (KEY_COLS = 'k', TRACK_COLS = 'status', EFFECTIVE_DATE = '2026-01-02');

            SELECT
                (SELECT COUNT(*) FROM #dedup) AS dedup_cnt,
                (SELECT v FROM #imp WHERE k = 'ghi') AS imputed_v,
                (SELECT COUNT(*) FROM #dim) AS scd2_cnt;
            """;

        await using var eval = await RunScriptAsync(sql);
        Assert.NotNull(eval.LastResult);
        Assert.Single(eval.LastResult!.Rows);
        var row = eval.LastResult.Rows[0];
        Assert.Equal(3m, Convert.ToDecimal(row["dedup_cnt"]));
        Assert.Equal("red", row["imputed_v"]?.ToString(), ignoreCase: true);
        Assert.Equal(1m, Convert.ToDecimal(row["scd2_cnt"]));
    }

    [Fact]
    public async Task ExcelWrite_PreserveWorkbook_LeavesUntouchedSheetXmlByteForByteIntact()
    {
        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"etlsql_p0_7_{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        var xlsxPath = System.IO.Path.Combine(tempDir, "workbook.xlsx");
        try
        {
            // Seed duplicate headers and a leading dash in a sheet that will be preserved.
            await MiniExcelLibs.MiniExcel.SaveAsAsync(xlsxPath, new Dictionary<string, object>
            {
                ["KeepMe"] = new[]
                {
                    new Dictionary<string, object?> { ["A"] = "Header", ["B"] = "Header" },
                    new Dictionary<string, object?> { ["A"] = "- N/A", ["B"] = 10 }
                }
            }, printHeader: false);

            // Add a formula and make the destination workbook use different cell style indices.
            byte[] originalKeepMeBytes;
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            using (var zip = System.IO.Compression.ZipFile.Open(xlsxPath, System.IO.Compression.ZipArchiveMode.Update))
            {
                var entry = zip.GetEntry("xl/worksheets/sheet1.xml")!;
                XDocument sheet;
                using (var stream = entry.Open()) sheet = XDocument.Load(stream);
                sheet.Root!.Element(ns + "sheetData")!.Add(
                    new XElement(ns + "row", new XAttribute("r", 3),
                        new XElement(ns + "c", new XAttribute("r", "B3"),
                            new XElement(ns + "f", "SUM(B2:B2)"), new XElement(ns + "v", 10))));
                entry.Delete();
                using (var stream = zip.CreateEntry("xl/worksheets/sheet1.xml").Open()) sheet.Save(stream);

                var styleEntry = zip.GetEntry("xl/styles.xml")!;
                XDocument styles;
                using (var stream = styleEntry.Open()) styles = XDocument.Load(stream);
                styles.Root!.Element(ns + "cellXfs")!.Elements(ns + "xf").ElementAt(3).SetAttributeValue("numFmtId", 0);
                styleEntry.Delete();
                using (var stream = zip.CreateEntry("xl/styles.xml").Open()) styles.Save(stream);

                var workbookEntry = zip.GetEntry("xl/workbook.xml")!;
                XDocument workbook;
                using (var stream = workbookEntry.Open()) workbook = XDocument.Load(stream);
                workbook.Root!.AddFirst(new XElement(ns + "workbookPr", new XAttribute("date1904", 1)));
                workbookEntry.Delete();
                using (var stream = zip.CreateEntry("xl/workbook.xml").Open()) workbook.Save(stream);
            }

            using (var zip = System.IO.Compression.ZipFile.OpenRead(xlsxPath))
            {
                using var ms = new System.IO.MemoryStream();
                zip.GetEntry("xl/worksheets/sheet1.xml")!.Open().CopyTo(ms);
                originalKeepMeBytes = ms.ToArray();
            }

            var escapedPath = xlsxPath.Replace("'", "''");
            var sql = $"""
                CREATE CONNECTION xl AS EXCEL(PATH = '{escapedPath}', SHEET = 'Added', OVERWRITE_WORKBOOK = OFF);
                CREATE TABLE #t (id INT, label VARCHAR(20), stamp DATETIME);
                INSERT INTO #t VALUES (1, 'hello', CAST('2026-02-05T12:00:00' AS DATETIME));
                INSERT INTO xl SELECT id, label, stamp FROM #t;
                """;

            await using var eval = await RunScriptAsync(sql);

            // Verify KeepMe's worksheet XML is byte-for-byte identical and Added sheet was written.
            using (var zip = System.IO.Compression.ZipFile.OpenRead(xlsxPath))
            {
                using var ms = new System.IO.MemoryStream();
                zip.GetEntry("xl/worksheets/sheet1.xml")!.Open().CopyTo(ms);
                Assert.Equal(originalKeepMeBytes, ms.ToArray());
                using var added = zip.GetEntry("xl/worksheets/sheet2.xml")!.Open();
                Assert.Empty(XDocument.Load(added).Descendants(ns + "drawing"));
            }

            // Read back the newly added sheet through ETL-SQL to verify it is valid OpenXML.
            var readSql = $"""
                CREATE CONNECTION xl_read AS EXCEL(PATH = '{escapedPath}', SHEET = 'Added');
                SELECT id, label, stamp FROM xl_read;
                """;
            await using var readEval = await RunScriptAsync(readSql);
            Assert.NotNull(readEval.LastResult);
            Assert.Single(readEval.LastResult!.Rows);
            Assert.Equal(1m, Convert.ToDecimal(readEval.LastResult.Rows[0]["id"]));
            Assert.Equal("hello", readEval.LastResult.Rows[0]["label"]);
            Assert.Equal(new DateTime(2026, 2, 5, 12, 0, 0), Assert.IsType<DateTime>(readEval.LastResult.Rows[0]["stamp"]));
        }
        finally
        {
            try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MongoDb_ConvertToBsonValue_PreservesStringsByDefaultAndSupportsOptInJsonAndDecimal()
    {
        var sp = DependencyInjectionSetup.BuildServiceProvider();
        await using var eval = sp.GetRequiredService<Evaluator>();

        var defaultDs = new ETL_SQL.Connectors.Mongodb.MongodbDataSource(
            eval, "mongodb://localhost:27017", "test", "items");

        var arrStr = defaultDs.ConvertToBsonValue("[123]", "v", 1);
        Assert.IsType<MongoDB.Bson.BsonString>(arrStr);
        Assert.Equal("[123]", arrStr.AsString);

        var objStr = defaultDs.ConvertToBsonValue("{\"a\": 1}", "v", 1);
        Assert.IsType<MongoDB.Bson.BsonString>(objStr);
        Assert.Equal("{\"a\": 1}", objStr.AsString);

        var decVal = defaultDs.ConvertToBsonValue(12.34m, "v", 1);
        Assert.IsType<MongoDB.Bson.BsonDecimal128>(decVal);
        Assert.Equal(12.34m, decVal.AsDecimal);

        var optInDs = new ETL_SQL.Connectors.Mongodb.MongodbDataSource(
            eval,
            "mongodb://localhost:27017",
            "test",
            "items",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PARSE_JSON_STRINGS"] = "ON" });

        var parsedObj = optInDs.ConvertToBsonValue("{\"a\": 1}", "v", 1);
        Assert.IsType<MongoDB.Bson.BsonDocument>(parsedObj);
        Assert.Equal(1, parsedObj.AsBsonDocument["a"].AsInt32);

        var parsedArr = optInDs.ConvertToBsonValue("[123]", "v", 1);
        Assert.IsType<MongoDB.Bson.BsonArray>(parsedArr);
        Assert.Equal(123, parsedArr.AsBsonArray[0].AsInt32);

        // Text that only looks like JSON stays text.
        foreach (var text in new[] { "{not json}", "[1, 2", "[1,,2]", "{\"a\": }", "{}{}", "[a b]" })
            Assert.Equal(text, Assert.IsType<MongoDB.Bson.BsonString>(optInDs.ConvertToBsonValue(text, "v", 1)).AsString);
    }
}
