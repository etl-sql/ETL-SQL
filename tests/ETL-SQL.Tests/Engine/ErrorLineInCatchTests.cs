using System.Collections.Generic;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine
{
    /// <summary>
    /// GitHub #180 (FND-013c): <c>ERROR_LINE()</c> inside <c>BEGIN CATCH</c> returns the script line
    /// of the statement that failed, for an explicit <c>THROW</c> and for a runtime error, at any
    /// nesting depth, and a bare <c>THROW;</c> carries that line on.
    /// </summary>
    public class ErrorLineInCatchTests
    {
        private static async Task<Evaluator> Run(string sql)
        {
            var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            await eval.Evaluate(new Lexer(sql).TokenizeToScript());
            return eval;
        }

        private static async Task<int> Line(Evaluator eval, string table = "#seen")
        {
            var rows = new List<Row>();
            await foreach (var batch in eval.Connections[table].ReadBatches(1000)) rows.AddRange(batch.Rows);
            return System.Convert.ToInt32(rows[0]["l"]);
        }

        // Line numbers below are 1-based within each script, counted from the first line of the
        // verbatim string, which starts right after the opening quote.

        [Fact]
        public async Task ExplicitThrow_ReportsItsLine()
        {
            var eval = await Run(@"PRINT 'line 1';
BEGIN TRY
    PRINT 'line 3';
    THROW 50001, 'err', 1;
END TRY
BEGIN CATCH
    SELECT ERROR_LINE() AS l INTO #seen;
END CATCH;");
            Assert.Equal(4, await Line(eval));
        }

        [Fact]
        public async Task RuntimeError_ReportsItsLine()
        {
            var eval = await Run(@"BEGIN TRY
    PRINT 'line 2';
    PRINT 'line 3';
    SELECT 1 / 0 AS boom INTO #never;
END TRY
BEGIN CATCH
    SELECT ERROR_LINE() AS l INTO #seen;
END CATCH;");
            Assert.Equal(4, await Line(eval));
        }

        [Fact]
        public async Task ErrorInsideNestedBlocks_ReportsTheInnermostStatementsLine()
        {
            var eval = await Run(@"BEGIN TRY
    IF 1 = 1
    BEGIN
        PRINT 'line 4';
        WHILE 1 = 1
        BEGIN
            THROW 50002, 'deep', 1;
        END
    END
END TRY
BEGIN CATCH
    SELECT ERROR_LINE() AS l INTO #seen;
END CATCH;");
            Assert.Equal(7, await Line(eval));
        }

        [Fact]
        public async Task BareRethrow_CarriesTheOriginalLineToTheOuterCatch()
        {
            var eval = await Run(@"BEGIN TRY
    BEGIN TRY
        THROW 50003, 'inner', 1;
    END TRY
    BEGIN CATCH
        PRINT 'logging';
        THROW;
    END CATCH;
END TRY
BEGIN CATCH
    SELECT ERROR_LINE() AS l INTO #seen;
END CATCH;");
            Assert.Equal(3, await Line(eval));
        }

        [Fact]
        [Trait("CompatBreak", "0.24")]
        public async Task ErrorLine_IsNullOutsideCatch()
        {
            var eval = await Run(@"SELECT CASE WHEN ERROR_LINE() IS NULL THEN -1 END AS l INTO #seen;");
            Assert.Equal(-1, await Line(eval));
        }
    }
}
