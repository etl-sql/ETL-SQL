using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace ETL_SQL.SqlLogicTests;

/// <summary>The result formats of the DuckDB and DataFusion files (#480). Each format must also refuse a wrong answer.</summary>
public sealed class SltImportedFormatTests
{
    private const string Setup = "statement ok\nCREATE TABLE t (id INT, name VARCHAR(20), price DECIMAL(10,2), ok BIT)\n\n"
        + "statement ok\nINSERT INTO t VALUES (1, 'a b', 1.50, 1), (2, '', NULL, 0), (3, NULL, 10, 1)\n\n";

    private static async Task Run(SltSource source, string records)
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, Setup + records);
            using var runner = new SltRunner { Source = source };
            foreach (var record in SltParser.ParseFile(path, source)) await runner.RunTestAsync(record);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(SltSource.DuckDb, "query IIII\nSELECT id, name, price, ok FROM t ORDER BY id\n----\n1\ta b\t1.5\ttrue\n2\t(empty)\tNULL\tfalse\n3\tNULL\t10.00\t1")]
    [InlineData(SltSource.DuckDb, "query II\nSELECT id, price FROM t WHERE id < 3 ORDER BY id\n----\n1\n1.50\n2\nNULL")]
    [InlineData(SltSource.DuckDb, "query I nosort some_label\nSELECT id FROM t\n----\n3\n1\n2")]
    [InlineData(SltSource.DuckDb, "query I\nSELECT id / 3.0 FROM t WHERE id = 1\n----\n0.3333333")]
    [InlineData(SltSource.DuckDb, "query I\nSELECT id * 56 / 3.0 FROM t WHERE id = 1\n----\n18.666666666666668")]
    [InlineData(SltSource.DuckDb, "query I\nSELECT SQRT(80000.0 / 9) FROM t WHERE id = 1\n----\n94.280904")]
    [InlineData(SltSource.DuckDb, "query II\nSELECT id, price FROM t ORDER BY price DESC\n----\n2\tNULL\n3\t10.00\n1\t1.50")]
    [InlineData(SltSource.DataFusion, "query ITRB\nSELECT id, name, price, ok FROM t ORDER BY id\n----\n1 a b 1.5 true\n2 (empty) NULL false\n3 NULL 10 true")]
    [InlineData(SltSource.DataFusion, "query I rowsort\nSELECT id FROM t\n----\n2\n3\n1")]
    [InlineData(SltSource.DataFusion, "query P\nSELECT CAST('2024-01-02 03:04:05' AS DATETIME)\n----\n2024-01-02T03:04:05")]
    [InlineData(SltSource.DataFusion, "query I\nSELECT id FROM t WHERE id > 9\n----")]
    public Task A_right_answer_passes(SltSource source, string record) => Run(source, record);

    [Theory]
    [InlineData(SltSource.DuckDb, "query II\nSELECT id, name FROM t WHERE id = 1\n----\n1\ta c")]
    [InlineData(SltSource.DuckDb, "query II\nSELECT id, name FROM t WHERE id = 2\n----\n2\tNULL")]
    [InlineData(SltSource.DuckDb, "query I\nSELECT id FROM t\n----\n1\n2")]
    [InlineData(SltSource.DuckDb, "query I\nSELECT id FROM t\n----\n1\n2\n2")]
    [InlineData(SltSource.DuckDb, "query I\nSELECT id / 3.0 FROM t WHERE id = 1\n----\n0.3334")]
    [InlineData(SltSource.DuckDb, "query I\nSELECT id * 56 / 3.0 FROM t WHERE id = 1\n----\n18.666666666666768")]
    [InlineData(SltSource.DuckDb, "query I\nSELECT SQRT(80000.0 / 9) FROM t WHERE id = 1\n----\n94.280906")]
    [InlineData(SltSource.DuckDb, "query I\nSELECT SQRT(80000.0 / 9) FROM t WHERE id = 1\n----\n94.28")]
    [InlineData(SltSource.DuckDb, "query II\nSELECT id, price FROM t ORDER BY price DESC\n----\n1\t1.50\n3\t10.00\n2\tNULL")]
    [InlineData(SltSource.DuckDb, "query I\nSELECT ok FROM t WHERE id = 1\n----\nfalse")]
    [InlineData(SltSource.DataFusion, "query IT\nSELECT id, name FROM t WHERE id = 1\n----\n1 a c")]
    [InlineData(SltSource.DataFusion, "query I\nSELECT name FROM t WHERE id = 1\n----\na b")]
    [InlineData(SltSource.DataFusion, "query I\nSELECT id FROM t WHERE id = 1\n----\n1 2")]
    [InlineData(SltSource.DataFusion, "query II\nSELECT id FROM t WHERE id = 1\n----\n1")]
    [InlineData(SltSource.DataFusion, "query R\nSELECT price FROM t WHERE id = 1\n----\n2")]
    public async Task A_wrong_answer_fails(SltSource source, string record) =>
        await Assert.ThrowsAnyAsync<Exception>(() => Run(source, record));

    [Fact]
    public void An_error_record_keeps_only_our_own_text()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "statement error\nSELECT x\n----\nBinder Error: no x\n\nstatement error Unknown column\nSELECT y\n\nquery error DataFusion error: no z\nSELECT z\n");
            var records = SltParser.ParseFile(path, SltSource.DuckDb).ToList();
            Assert.Equal(["SELECT x", "SELECT y", "SELECT z"], records.Select(r => r.Sql));
            Assert.All(records, r => Assert.False(r.ExpectSuccess));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void An_unknown_directive_is_an_error()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "foreach x 1 2\n\nstatement ok\nSELECT 1\n\nendloop\n");
            Assert.Throws<FormatException>(() => SltParser.ParseFile(path, SltSource.DuckDb).ToList());
        }
        finally { File.Delete(path); }
    }
}
