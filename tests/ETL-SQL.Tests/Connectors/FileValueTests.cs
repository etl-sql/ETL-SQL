using Avro;
using Avro.File;
using Avro.Generic;
using ETL_SQL.Connectors.Avro;
using ETL_SQL.Connectors.Files;
using ETL_SQL.Connectors.Parquet;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Tests.Integration;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>#636: a value in a file is the value that was written, or the statement stops. ConnectorContractTests has every type at its limits.</summary>
[Trait("CompatBreak", "0.25")]
public sealed class FileValueTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.GetFullPath($"xfv_{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string PathOf(string file) => Path.Combine(_root, file);

    private async Task<Row?> Run(string connection, string sql)
    {
        await using var ev = ReplaceTestRun.Evaluator(null);
        var script = $"CREATE CONNECTION f AS {connection};\n{sql}";
        await ev.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse());
        return ev.LastResult?.Rows.FirstOrDefault();
    }

    private async Task Refused(string connection, string sql, string message)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => Run(connection, sql));
        Assert.Contains(message, error.ToString());
    }

    [Theory]
    [InlineData("PARQUET", "parquet")]
    [InlineData("AVRO", "avro")]
    public async Task ADecimal_KeepsAllItsDigits_OrIsRefused(string type, string extension)
    {
        var file = $"{type}('{PathOf("d." + extension)}')";
        const string third = "0.3333333333333333333333333333";
        Assert.Equal(1m / 3, (await Run(file, $"SELECT CAST({third} AS DECIMAL(38,28)) AS v INTO f; SELECT v FROM f;"))!["v"]);
        Assert.Equal(1m / 3, (await Run(file, $"SELECT {third} AS v INTO f; SELECT v FROM f;"))!["v"]);
        await Refused(file, "INSERT INTO f SELECT CAST(12345678901.5 AS DECIMAL(20,2)) AS v;", $"{type} [VALUE_NOT_STORABLE]: the column 'v' has a value in row 1");

        Assert.Equal(12.5m, (await Run(file, "SELECT CAST(12.5 AS DECIMAL(10,2)) AS v INTO f; SELECT v FROM f;"))!["v"]);
        await Refused(file, $"INSERT INTO f SELECT {third} AS v;", "Use CAST(v AS DECIMAL(38,18))");
        await Run(file, $"INSERT INTO f SELECT CAST({third} AS DECIMAL(38,18)) AS v;");
    }

    [Theory]
    [InlineData("PARQUET", "parquet")]
    [InlineData("AVRO", "avro")]
    public async Task AColumnWithoutValues_KeepsItsDeclaredType(string type, string extension)
    {
        var file = $"{type}('{PathOf("n." + extension)}')";
        await Run(file, "CREATE TABLE #n (d DATE, n DECIMAL(10,2), b VARBINARY(5)); INSERT INTO #n VALUES (NULL, NULL, NULL); SELECT d, n, b INTO f FROM #n;");
        var row = await Run(file, "INSERT INTO f SELECT CAST('2026-12-23' AS DATE) AS d, 1.25 AS n, CAST('0x01ff' AS VARBINARY(5)) AS b; SELECT d, n, b FROM f WHERE d IS NOT NULL;");
        Assert.Equal(new DateOnly(2026, 12, 23), row!["d"]);
        Assert.Equal(1.25m, row["n"]);
        Assert.Equal(new byte[] { 1, 255 }, row["b"]);
    }

    /// <summary>The author's own schema decides. The Avro library moved a time by the offset of this computer.</summary>
    [Fact]
    public async Task Avro_WritesTheTypesOfASchemaFile()
    {
        await File.WriteAllTextAsync(PathOf("s.avsc"), """
            {"type":"record","name":"R","fields":[
              {"name":"n","type":["null",{"type":"bytes","logicalType":"decimal","precision":9,"scale":2}]},
              {"name":"d","type":{"type":"int","logicalType":"date"}},
              {"name":"t","type":{"type":"long","logicalType":"timestamp-micros"}}]}
            """);
        var file = $"AVRO('{PathOf("s.avro")}', SCHEMA_FILE='{PathOf("s.avsc")}')";
        var row = await Run(file, "SELECT -1234.5 AS n, CAST('2026-07-01' AS DATE) AS d, CAST('2026-07-01 10:11:12.123456' AS DATETIME2(6)) AS t INTO f; SELECT * FROM f;");
        Assert.Equal(-1234.5m, row!["n"]);
        Assert.Equal(new DateOnly(2026, 7, 1), row["d"]);
        Assert.Equal(new DateTime(2026, 7, 1, 10, 11, 12).AddTicks(1234560), row["t"]);
        await Refused(file, "SELECT 1.005 AS n, CAST('2026-07-01' AS DATE) AS d, GETDATE() AS t INTO f;", "Use CAST(n AS DECIMAL(9,2))");
        await Refused(file, "SELECT 1 AS n, CAST('2026-07-01 10:00' AS DATETIME) AS d, GETDATE() AS t INTO f;", "Use CAST(d AS DATE)");
    }

    /// <summary>Earlier versions wrote decimals as doubles, and dates and bytes as text. Rows can still be added.</summary>
    [Fact]
    public async Task Avro_AddsRowsToAFileOfAnEarlierVersion()
    {
        var schema = (RecordSchema)Schema.Parse("""{"type":"record","name":"ETLRow","fields":[{"name":"n","type":["null","double"]},{"name":"d","type":["null","string"]}]}""");
        using (var writer = DataFileWriter<GenericRecord>.OpenWriter(new GenericWriter<GenericRecord>(schema), PathOf("old.avro")))
        {
            var record = new GenericRecord(schema);
            record.Add("n", 1.5);
            record.Add("d", "2026-01-01");
            writer.Append(record);
        }

        var row = await Run($"AVRO('{PathOf("old.avro")}')", "INSERT INTO f SELECT 2.25 AS n, CAST('2026-12-23' AS DATE) AS d; SELECT * FROM f WHERE n > 2;");
        Assert.Equal(2.25, row!["n"]);
        Assert.Equal("2026-12-23", row["d"]);
    }

    /// <summary>A power of ten that a file asks for could need all the memory.</summary>
    [Fact]
    public async Task AnAbsurdDecimalSize_IsRefusedAtOnce()
    {
        await File.WriteAllTextAsync(PathOf("h.avsc"), """{"type":"record","name":"R","fields":[{"name":"n","type":{"type":"bytes","logicalType":"decimal","precision":2000000000,"scale":1999999999}}]}""");
        await Refused($"AVRO('{PathOf("h.avro")}', SCHEMA_FILE='{PathOf("h.avsc")}')", "SELECT 0.5 AS n INTO f;", "The most is 76 digits");
        foreach (var scale in new[] { 2000000000, -2000000000 })
        {
            DecimalColumn.ToDecimal(5, scale, out var problem);
            Assert.Contains("96-bit", problem);
        }
        DecimalColumn.ToDecimal(System.Numerics.BigInteger.One << 100_000_000, 50, out var tooLarge);
        Assert.Contains("96-bit", tooLarge);
    }

    /// <summary>The text for an error was built for each value, also when there was no error (#636).</summary>
    [Fact]
    public void ReadingADecimal_BuildsNoErrorText()
    {
        Assert.Equal(PerValue("n"), PerValue(new string('n', 500)));

        static long PerValue(string column)
        {
            var parquet = new global::Parquet.Schema.DecimalDataField(column, 38, 18);
            var avro = new global::Avro.Field(global::Avro.Schema.Parse("""{"type":"bytes","logicalType":"decimal","precision":38,"scale":18}"""), column, 0);
            object inParquet = new global::Parquet.Data.BigDecimal(5_000_000_000_000_000_000, 38, 18), inAvro = new global::Avro.AvroDecimal(5.5m);
            Read();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++) Read();
            return (GC.GetAllocatedBytesForCurrentThread() - before) / 100;

            void Read()
            {
                Assert.NotNull(ParquetDataSource.NormalizeParquetValue(inParquet, parquet));
                Assert.NotNull(AvroDataSource.FromField(inAvro, avro));
            }
        }
    }

    [Fact]
    public async Task FlatFile_ReadsAMillionSpacesBeforeAQuoteInOnePass()
    {
        await File.WriteAllTextAsync(PathOf("m.csv"), $"x,y\n{new string(' ', 1_000_000)}\"a\",b\n");
        var row = await Run($"FLATFILE('{PathOf("m.csv")}', TRIM=OFF)", "SELECT * FROM f;").WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(("a", "b"), (row!["x"], row["y"]));
    }

    [Fact]
    public async Task Excel_KeepsBytesOffsetsAndIds_OrRefusesThem()
    {
        var file = $"EXCEL('{PathOf("e.xlsx")}')";
        var row = await Run(file, "SELECT CAST('0x01ff' AS VARBINARY(5)) AS b, CAST('2026-07-01 10:00 +05:30' AS DATETIMEOFFSET) AS o, CAST(1 AS BIT) AS yes, 10 / 4.0 AS n INTO f; SELECT * FROM f;");
        Assert.Equal("0x01ff", row!["b"]);
        Assert.Equal("2026-07-01 10:00:00 +05:30", row["o"]);
        Assert.Equal(true, row["yes"]);
        Assert.Equal(2.5, row["n"]);
        await Refused(file, "SELECT CAST(12345678901234567 AS BIGINT) AS id INTO f;", "EXCEL [VALUE_NOT_STORABLE]: the column 'id' has a value in row 1 that would change when it is stored (BIGINT). Use CAST(id AS VARCHAR)");
        await Refused(file, "SELECT CAST('1899-12-31' AS DATE) AS d INTO f;", "Use CAST(d AS VARCHAR)");
        await Refused(file, "SELECT REPLICATE('x', 32768) AS t INTO f;", "Use CAST(t AS VARCHAR(32767))");
        // A computed fraction has more digits than Excel shows. That must not stop a report.
        await Run(file, "SELECT 1 / 3.0 AS share, GETDATE() AS made_at INTO f;");
    }

    [Fact]
    public async Task Xml_WritesBytesAndCarriageReturnsSoThatTheyComeBack()
    {
        var file = $"XML('{PathOf("x.xml")}')";
        var row = await Run(file, "SELECT CAST('0x01ff' AS VARBINARY(5)) AS b, CAST('10:11:12' AS TIME) AS t, CHAR(13) + CHAR(10) + 'x' AS s INTO f; SELECT * FROM f;");
        Assert.Equal(("Af8=", "10:11:12"), (row!["b"], row["t"]));
        Assert.Equal("\r\nx", (await Run($"XML('{PathOf("x.xml")}', TRIM=OFF)", "SELECT s FROM f;"))!["s"]);
    }

    [Fact]
    public async Task Json_ReadsAVerySmallNumber()
    {
        await File.WriteAllTextAsync(PathOf("s.json"), """[{"a": 1.5E-30, "b": 1.2345678901234567E-20, "c": 0.000000000001, "d": 0, "e": 0.0}]""");
        var row = await Run($"JSON('{PathOf("s.json")}')", "SELECT * FROM f;");
        Assert.Equal(new object?[] { 1.5E-30, 1.2345678901234567E-20, 0.000000000001m, 0m, 0.0m }, [row!["a"], row["b"], row["c"], row["d"], row["e"]]);
    }

    [Theory]
    [InlineData("OFF", "  a ", "b")]
    [InlineData("ON", "a", "b")]
    public async Task FlatFile_TrimOff_KeepsSpacesAtTheStart(string trim, string first, string second)
    {
        await File.WriteAllTextAsync(PathOf("t.csv"), "x,y\n  a ,  \"b\"\n");
        var row = await Run($"FLATFILE('{PathOf("t.csv")}', TRIM={trim})", "SELECT * FROM f;");
        Assert.Equal((first, second), (row!["x"], row["y"]));
    }

    [Theory]
    [InlineData(9007199254740991d, 9007199254740991L)]
    [InlineData(-1234567890123456d, -1234567890123456L)]
    [InlineData(2.9999999999999996, 3L)]
    public void AFloat_BecomesTheSameWholeNumber(double value, long expected) => Assert.Equal(expected, TypeConverter.Cast(value, "BIGINT"));
}
