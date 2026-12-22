using ETL_SQL.Core.Common.Exceptions;
using static ETL_SQL.Tests.Integration.ExecuteParameterContractTests;

namespace ETL_SQL.Tests.Integration;

internal static class VariableCaptureContract
{
    internal static async Task Verify(Evaluator ev, string from, string timestamp, long fraction, string echo = "?1")
    {
        await Run(ev, """
            DECLARE @wm DATETIME;
            DECLARE @cnt INT = 0;
            DECLARE @small DATETIME(3);
            DECLARE @other INT = 9;
            """);
        Task Capture(string targets, string body) =>
            Run(ev, $"EXECUTE db INTO {targets}\nBEGIN\n{body}\nEND;");

        await Capture("#orders, _ (@wm, @cnt)",
            $"SELECT 1 AS v{from}; SELECT {timestamp} AS watermark_value, 7 AS n{from};");
        var expected = new DateTime(2025, 1, 2, 3, 4, 5).AddTicks(fraction);
        Assert.Equal(expected, Assert.IsType<DateTime>(ev.GetVariable("@wm")));
        await Run(ev, $"DECLARE @echo DATETIME; EXECUTE db INTO _ (@echo) WITH (@wm)\nBEGIN\nSELECT {echo} AS echoed{from};\nEND;");
        Assert.Equal(expected.Ticks, Assert.IsType<DateTime>(ev.GetVariable("@echo")).Ticks);
        Assert.Equal(7, Convert.ToInt32(ev.GetVariable("@cnt")));
        Assert.False(ev.Connections.ContainsKey("_"));
        var original = ev.Connections["#orders"];

        await Capture("#summary (@cnt, @other)", $"SELECT 8 AS n, NULL AS optional_value{from};");
        Assert.Equal(8, Convert.ToInt32(ev.GetVariable("@cnt")));
        Assert.Null(ev.GetVariable("@other"));
        await Run(ev, "SELECT * FROM #summary;");
        Assert.Equal(8, Convert.ToInt32(Assert.Single(ev.LastResult!.Rows)["n"]));

        async Task Reject(string targets, string query, string reason)
        {
            var error = await Assert.ThrowsAsync<ExecutionException>(() => Capture(
                "#orders (@cnt), " + targets, $"SELECT 99 AS v{from}; {query};"));
            Assert.Contains(reason, error.Message);
            Assert.Same(original, ev.Connections["#orders"]);
            Assert.False(ev.Connections.ContainsKey("#missing"));
            Assert.Equal(8, Convert.ToInt32(ev.GetVariable("@cnt")));
            Assert.Null(ev.GetVariable("@other"));
        }

        await Reject("_ (@other)", $"SELECT 1 AS v{from} WHERE 1 = 0", "exactly one row");
        await Reject("#missing (@other)", $"SELECT 1 AS v{from} UNION ALL SELECT 2 AS v{from}", "exactly one row");
        await Reject("_ (@other)", $"SELECT 1 AS a, 2 AS b{from}", "2 columns");
        await Reject("_ (@small)", $"SELECT {timestamp} AS v{from}", "precision");
        await Run(ev, $"EXEC ('SELECT 11 AS v{from}') AT db INTO _ (@cnt);");
        Assert.Equal(11, Convert.ToInt32(ev.GetVariable("@cnt")));
    }
}
