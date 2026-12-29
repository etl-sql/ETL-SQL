using System.Globalization;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>A column with values of more than one type is the same in the file on each computer (#459, #460).</summary>
public sealed class TypedFileWriteCultureTests
{
    [Theory]
    [InlineData("PARQUET", "1.5")]
    [InlineData("PARQUET", "CAST(1.5 AS FLOAT)")]
    [InlineData("AVRO", "1.5")]
    [InlineData("AVRO", "CAST(1.5 AS FLOAT)")]
    [InlineData("AVRO", "CAST('2026-01-02 03:04:05' AS DATETIME)", "2026-01-02 03:04:05")]
    public async Task NumberAsText_KeepsItsValue(string type, string first, string expected = "1.5")
    {
        var directory = Directory.CreateTempSubdirectory("etlsql-typed-culture");
        var path = Path.Combine(directory.FullName, "out." + type.ToLowerInvariant()).Replace('\\', '/');
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            await evaluator.Evaluate(new Lexer($"""
                CREATE TABLE #t (id INT, v ANY);
                INSERT INTO #t VALUES (1, {first}), (2, '2.5');
                CREATE CONNECTION c AS {type}('{path}');
                SELECT id, v INTO c.FILE FROM #t ORDER BY id;
                SELECT v FROM c.FILE ORDER BY id;
                """).TokenizeToScript());
            Assert.Equal([expected, "2.5"], evaluator.LastResult!.Rows.Select(row => TypeConverter.ToInvariantText(row["v"])));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
            directory.Delete(true);
        }
    }
}
