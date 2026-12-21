using System.Collections.Generic;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine
{
    /// <summary>
    /// GitHub #163 (FND-008a): a bare <c>THROW;</c> inside <c>BEGIN CATCH</c> re-raises the error the
    /// CATCH block is handling, with its message, number and state, however many statements run
    /// in the CATCH block before it.
    /// </summary>
    public class BareThrowRethrowTests
    {
        private static Evaluator NewEvaluator() =>
            DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

        private static Task Run(Evaluator eval, string sql) => eval.Evaluate(new Lexer(sql).TokenizeToScript());

        private static async Task<List<Row>> Rows(Evaluator eval, string table)
        {
            var rows = new List<Row>();
            await foreach (var batch in eval.Connections[table].ReadBatches(1000)) rows.AddRange(batch.Rows);
            return rows;
        }

        [Theory]
        [InlineData("")]
        [InlineData("PRINT 'CAUGHT: ' + ERROR_MESSAGE();")]
        [InlineData("PRINT 'one'; DECLARE @x INT = 1; SET @x = @x + 1; PRINT 'three';")]
        public async Task BareThrow_InCatch_ReRaisesTheCaughtError(string before)
        {
            var ex = await Assert.ThrowsAsync<ExecutionException>(() => Run(NewEvaluator(), $@"
                BEGIN TRY
                    THROW 50001, 'Custom business abort.', 7;
                END TRY
                BEGIN CATCH
                    {before}
                    THROW;
                END CATCH;"));

            Assert.Contains("Custom business abort.", ex.Message);
            Assert.DoesNotContain("An explicit error was thrown", ex.Message);
            Assert.Equal(50001, ex.ErrorNumber);
            Assert.Equal(7, ex.State);
        }

        [Fact]
        public async Task BareThrow_OfARuntimeError_KeepsItsMessage()
        {
            var eval = NewEvaluator();
            await Run(eval, @"
                BEGIN TRY
                    BEGIN TRY
                        SELECT 1 / 0 AS boom INTO #never;
                    END TRY
                    BEGIN CATCH
                        PRINT 'inner';
                        THROW;
                    END CATCH;
                END TRY
                BEGIN CATCH
                    SELECT ERROR_MESSAGE() AS m INTO #seen;
                END CATCH;");

            var message = (await Rows(eval, "#seen"))[0]["m"]?.ToString();
            Assert.Contains("zero", message, System.StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task NestedRethrow_ReachesTheOuterCatch_WithTheOriginalNumberAndMessage()
        {
            var eval = NewEvaluator();
            await Run(eval, @"
                BEGIN TRY
                    BEGIN TRY
                        THROW 50123, 'inner failure', 2;
                    END TRY
                    BEGIN CATCH
                        PRINT 'logging';
                        THROW;
                    END CATCH;
                END TRY
                BEGIN CATCH
                    SELECT ERROR_NUMBER() AS n, ERROR_MESSAGE() AS m, ERROR_STATE() AS s INTO #seen;
                END CATCH;");

            var row = (await Rows(eval, "#seen"))[0];
            Assert.Equal(50123, System.Convert.ToInt32(row["n"]));
            Assert.Equal("inner failure", row["m"]?.ToString());
            Assert.Equal(2, System.Convert.ToInt32(row["s"]));
        }

        [Fact]
        public async Task BareThrow_InANestedCatch_ReRaisesTheInnerError_AndTheOuterOneAfterwards()
        {
            var eval = NewEvaluator();
            await Run(eval, @"
                BEGIN TRY
                    THROW 50010, 'outer', 1;
                END TRY
                BEGIN CATCH
                    BEGIN TRY
                        BEGIN TRY
                            THROW 50020, 'inner', 1;
                        END TRY
                        BEGIN CATCH
                            THROW;
                        END CATCH;
                    END TRY
                    BEGIN CATCH
                        SELECT ERROR_NUMBER() AS n INTO #inner;
                    END CATCH;
                    BEGIN TRY
                        THROW;
                    END TRY
                    BEGIN CATCH
                        SELECT ERROR_NUMBER() AS n INTO #outer;
                    END CATCH;
                END CATCH;");

            Assert.Equal(50020, System.Convert.ToInt32((await Rows(eval, "#inner"))[0]["n"]));
            Assert.Equal(50010, System.Convert.ToInt32((await Rows(eval, "#outer"))[0]["n"]));
        }

        [Fact]
        public async Task BareThrow_OutsideCatch_IsUnchanged()
        {
            var eval = NewEvaluator();
            await Run(eval, @"
                BEGIN TRY
                    THROW 50001, 'handled', 1;
                END TRY
                BEGIN CATCH
                    PRINT 'done';
                END CATCH;");

            var ex = await Assert.ThrowsAsync<ExecutionException>(() => Run(eval, "THROW;"));
            Assert.Contains("An explicit error was thrown", ex.Message);
            Assert.Equal(50000, ex.ErrorNumber);
        }
    }
}
