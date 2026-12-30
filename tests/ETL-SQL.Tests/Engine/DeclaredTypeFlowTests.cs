using System;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// The declared type of a column follows it through the engine (#634), and is the same whether its table is held by row,
/// by column or on disk.
/// </summary>
public sealed class DeclaredTypeFlowTests
{
    private const string Setup = """
        CREATE TABLE #sales (id INT, amount DECIMAL(10,2), name VARCHAR(20), day DATE, anything ANY);
        INSERT INTO #sales SELECT 1, 10.50, 'a', CAST('2026-01-01' AS DATE), 1;
        INSERT INTO #sales SELECT 2, 20.25, 'b', CAST('2026-01-02' AS DATE), 'x';
        INSERT INTO #sales SELECT 3, NULL, 'c', NULL, NULL;
        CREATE TABLE #names (id INT, label NVARCHAR(30), amount DECIMAL(12,4));
        INSERT INTO #names SELECT 1, 'one', 1.5;
        """;

    public static TheoryData<string, string> Queries() => new()
    {
        { "SELECT * FROM #sales", "INT|DECIMAL(10,2)|VARCHAR(20)|DATE|-" },
        { "SELECT amount AS total, s.name, id + 1 AS n FROM #sales s", "DECIMAL(10,2)|VARCHAR(20)|-" },
        { "SELECT * EXCLUDE (day, anything) RENAME (name AS who) FROM #sales", "INT|DECIMAL(10,2)|VARCHAR(20)" },
        { "SELECT id, amount FROM #sales WHERE id > 1 ORDER BY amount DESC LIMIT 1", "INT|DECIMAL(10,2)" },
        { "SELECT DISTINCT name, amount FROM #sales", "VARCHAR(20)|DECIMAL(10,2)" },
        { "SELECT name, MAX(amount) AS most, MIN(day) AS first, COUNT(*) AS n FROM #sales GROUP BY name", "VARCHAR(20)|DECIMAL(10,2)|DATE|-" },
        { "SELECT MAX(amount) AS most FROM #sales", "DECIMAL(10,2)" },
        { "SELECT s.id, n.label, n.amount, s.amount FROM #sales s LEFT JOIN #names n ON s.id = n.id", "INT|NVARCHAR(30)|DECIMAL(12,4)|DECIMAL(10,2)" },
        { "SELECT * FROM #sales s JOIN #names n ON s.id = n.id", "INT|DECIMAL(10,2)|VARCHAR(20)|DATE|-|INT|NVARCHAR(30)|DECIMAL(12,4)" },
        { "SELECT CAST(id AS BIGINT) AS big, TRY_CAST(name AS DECIMAL(5,1)) AS d, CAST(name AS CHAR(3)) AS c FROM #sales", "BIGINT|DECIMAL(5,1)|CHAR(3)" },
        { "SELECT COALESCE(amount, CAST(0 AS DECIMAL(10,2))) AS a, COALESCE(amount, 0) AS b, NULLIF(name, 'a') AS c FROM #sales", "DECIMAL(10,2)|-|VARCHAR(20)" },
        { "SELECT CASE WHEN id = 1 THEN amount ELSE NULL END AS a, CASE WHEN id = 1 THEN amount ELSE 1 END AS b FROM #sales", "DECIMAL(10,2)|-" },
        { "SELECT q.total FROM (SELECT amount AS total FROM #sales) q", "DECIMAL(10,2)" },
        { "WITH c (x, y) AS (SELECT id, amount FROM #sales) SELECT y, x FROM c", "DECIMAL(10,2)|INT" },
        { "SELECT id, amount FROM #sales UNION ALL SELECT id, amount FROM #names", "INT|-" },
        { "SELECT id, name FROM #sales UNION SELECT id, name FROM #sales ORDER BY id", "INT|VARCHAR(20)" },
        { "SELECT amount FROM #sales EXCEPT SELECT amount FROM #names", "DECIMAL(10,2)" },
        { "SELECT id FROM #sales UNION ALL BY NAME SELECT label FROM #names", "INT|NVARCHAR(30)" },
        { "SELECT amount FROM #sales WHERE 1 = 0", "DECIMAL(10,2)" },
        { "SELECT s.id FROM #sales s WHERE EXISTS (SELECT 1 FROM #names n WHERE n.id = s.id)", "INT" },
        { "SELECT 1 AS a, 'x' AS b, CAST(NULL AS DATE) AS c", "-|-|DATE" },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public async Task AQueryReturnsTheDeclaredTypes(string query, string types)
    {
        foreach (var storage in Enum.GetValues<Storage>())
            await WithEvaluatorAsync(storage, async run =>
            {
                await run(Setup);
                Assert.Equal($"{storage}: {types}", $"{storage}: {TypesOf(await run(query + ";"))}");

                await run($"SELECT * INTO #copy FROM ({query}) q;");
                Assert.Equal($"{storage} copy: {types}", $"{storage} copy: {TypesOf(await run("SELECT * FROM #copy;"))}");
            });
    }

    [Fact]
    public async Task AnUpdateThatBreaksACarriedTypeRemovesIt()
    {
        foreach (var storage in Enum.GetValues<Storage>())
            await WithEvaluatorAsync(storage, async run =>
            {
                await run(Setup);
                await run("SELECT id, amount, name INTO #copy FROM #sales;");
                await run("UPDATE #copy SET amount = 1.2345, name = 'z' WHERE id = 1;");
                var result = await run("SELECT * FROM #copy ORDER BY id;");
                Assert.Equal("INT|-|VARCHAR(20)", TypesOf(result));
                Assert.Equal(1.2345m, result.Rows[0]["amount"]);
            });
    }

    [Fact]
    public async Task AQueryInALoopTakesTheTypeOfTheTableItReadsNow()
    {
        await WithEvaluatorAsync(Storage.Rows, async run =>
        {
            var result = await run("""
                CREATE TABLE #t (v INT);
                DECLARE @i INT = 0;
                WHILE @i < 2
                BEGIN
                    IF @i = 1 BEGIN DROP TABLE #t; CREATE TABLE #t (v DATE); END
                    SELECT v FROM #t;
                    SET @i = @i + 1;
                END
                """);
            Assert.Equal("DATE", TypesOf(result));
        });
    }

    private enum Storage { Rows, Disk, Columns }

    private static async Task WithEvaluatorAsync(Storage storage, Func<Func<string, Task<DataTable>>, Task> test)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        await using var lifetime = provider as IAsyncDisposable;
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var evaluator = provider.GetRequiredService<Evaluator>();
        evaluator.IsPersistentSession = storage != Storage.Columns;
        if (storage == Storage.Disk) evaluator.TempTableSpillThresholdRows = 1;
        await test(async sql =>
        {
            await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
            var result = evaluator.LastResult ?? new DataTable();
            for (var i = 0; i < result.Schema.ColumnCount; i++)
                if (result.Schema.TypeAt(i) is { } type)
                    Assert.All(result.Rows, row => Assert.True(type.Holds(row[i]), $"{result.Schema.GetName(i)} {type} holds {row[i]} ({row[i]?.GetType().Name})"));
            return result;
        });
        if (storage == Storage.Disk) Assert.True(evaluator.Telemetry.TotalSpilledBytes > 0);
    }

    private static string TypesOf(DataTable table) =>
        string.Join('|', Enumerable.Range(0, table.Schema.ColumnCount).Select(i => table.Schema.TypeAt(i)?.Text ?? "-"));
}
