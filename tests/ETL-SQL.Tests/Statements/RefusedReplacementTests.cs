using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Connectors.BigQuery;
using ETL_SQL.Connectors.Snowflake;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using ETL_SQL.Tests.Integration;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>
/// #260: Snowflake and BigQuery can only empty a table and then fill it, so a failure could lose the old rows. A statement
/// that needs this is refused before it sends anything. No server listens here, so any request would fail with another error.
/// </summary>
[Trait("CompatBreak", "0.24")]
public class RefusedReplacementTests
{
    private const string Seed = "CREATE TABLE #s (id INT, a INT);\nINSERT INTO #s VALUES (1, 2);\n";

    public static TheoryData<string, string> Statements()
    {
        var data = new TheoryData<string, string>();
        foreach (var type in new[] { "SNOWFLAKE", "BIGQUERY" })
            foreach (var statement in new[]
            {
                "SELECT id, a INTO dw.t FROM #s;",
                "SET WHAT_IF ON;\nSELECT id, a INTO dw.t FROM #s;",
                "SELECT id INTO dw.t FROM #s UNION ALL SELECT id FROM #s;",
                "GENERATE CALENDAR FROM '2026-01-01' TO '2026-01-02' INTO dw.t;",
                "MERGE INTO dw.t AS T USING #s AS S ON T.id = S.id WHEN MATCHED THEN UPDATE SET T.a = S.a;",
            })
                data.Add(type, statement);
        return data;
    }

    [Theory]
    [MemberData(nameof(Statements))]
    public async Task AStatementThatWouldEmptyTheTable_IsRefusedBeforeAnythingIsSent(string type, string statement)
    {
        var error = await Run(type, statement);
        Assert.Contains("[REPLACE_UNSAFE]", $"{error?.Message}");
        Assert.Contains("Nothing was changed", error!.Message);
    }

    /// <summary>The rows would be changed first, and the refusal would come too late.</summary>
    [Theory]
    [InlineData("SNOWFLAKE")]
    [InlineData("BIGQUERY")]
    public async Task OutputInto_IsRefusedBeforeTheRowsAreDeleted(string type)
    {
        var ev = Evaluator(type);
        Assert.Contains("[REPLACE_UNSAFE]", $"{(await Record(ev, Seed + "DELETE FROM #s OUTPUT DELETED.id INTO dw.t;"))?.Message}");
        Assert.Equal(1, (await ev.Connections["#s"].ReadBatches(10).ToListAsync()).Sum(b => b.Rows.Count));
        await ev.DisposeAsync();
    }

    /// <summary>Other callers reach the connector without the engine's check.</summary>
    [Theory]
    [InlineData("SNOWFLAKE")]
    [InlineData("BIGQUERY")]
    public async Task TheConnectorItselfRefusesToo(string type)
    {
        await using var ev = Evaluator(type);
        var error = await Assert.ThrowsAsync<ExecutionException>(() =>
            ev.Connections["dw"].WithTable("t").WriteBatches(AsyncEnumerable.Empty<DataTable>(), append: false));
        Assert.Contains("[REPLACE_UNSAFE]", error.Message);
    }

    [Theory]
    [InlineData("SNOWFLAKE", "TRUNCATE TABLE dw.t;")]
    [InlineData("SNOWFLAKE", "INSERT INTO dw.t SELECT id, a FROM #s;")]
    [InlineData("BIGQUERY", "TRUNCATE TABLE dw.t;")]
    [InlineData("BIGQUERY", "INSERT INTO dw.t SELECT id, a FROM #s;")]
    public async Task TheTwoStepsOfTheAdviceReachTheServer(string type, string statement)
    {
        // Nothing listens, so the statement fails, but only when it is sent.
        var error = $"{await Run(type, statement)}";
        Assert.NotEqual("", error);
        Assert.DoesNotContain("REPLACE_UNSAFE", error);
        Assert.DoesNotContain("not supported", error);
    }

    private static async Task<Exception?> Run(string type, string statement)
    {
        await using var ev = Evaluator(type);
        return await Record(ev, Seed + statement);
    }

    private static Task<Exception?> Record(Evaluator ev, string sql)
    {
        var script = TestHelpers.Parse(sql);
        Assert.Empty(script.Diagnostics);
        return Xunit.Record.ExceptionAsync(() => ev.Evaluate(script).WaitAsync(TimeSpan.FromSeconds(60)));
    }

    private static Evaluator Evaluator(string type)
    {
        var ev = ReplaceTestRun.Evaluator(null);
        ev.Connections["dw"] = type == "SNOWFLAKE"
            ? new SnowflakeDataSource(ev, new SnowflakeConnector().BuildConnectionString(new Dictionary<string, string>
            {
                ["HOST"] = "127.0.0.1",
                ["ACCOUNT"] = "test",
                ["PORT"] = "1",
                ["PROTOCOL"] = "http",
                ["USERNAME"] = "u",
                ["PASSWORD"] = "p"
            }) + ";connection_timeout=1;retry_timeout=1", null, null)
            : new BigQueryDataSource(ev, new BigQueryConnector().BuildConnectionString(new Dictionary<string, string>
            {
                ["PROJECT_ID"] = "p",
                ["DATASET"] = "d"
            }), null, null);
        return ev;
    }
}
