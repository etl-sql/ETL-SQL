using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Oracle;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using Testcontainers.Oracle;
using Xunit;

namespace ETL_SQL.Tests.Integration
{
    [Trait("Category", "Integration")]
    [Trait("Connector", "ORACLE")]
    [Trait("CertificationClass", "DockerRealIntegration")]
    [Collection("Database collection")]
    public class OracleTests
    {
        private readonly DatabaseFixture _fixture;

        public OracleTests(DatabaseFixture fixture)
        {
            _fixture = fixture;
        }

        [Fact]
        public async Task RunAllTests()
        {
            var connStr = _fixture.OracleConnectionString;
            var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();

            await TestDataTypes(eval, connStr);
            await TestFunctions(eval, connStr);
            await TestMetadata(eval, connStr);
        }

        private async Task TestDataTypes(Evaluator eval, string connStr)
        {
            AnsiConsole.MarkupLine("  - Testing Oracle Data Types...");
            await eval.Evaluate(new Parser(new Lexer($"CREATE CONNECTION db AS ORACLE('{connStr}');").Tokenize()).Parse());

            string sql = @"
                CREATE TABLE db.TypeTest (
                    ID NUMBER,
                    FloatCol FLOAT,
                    CharCol CHAR(10),
                    Varchar2Col VARCHAR2(50),
                    DateCol DATE,
                    TimestampCol TIMESTAMP
                );";
            await eval.Evaluate(new Parser(new Lexer(sql).Tokenize()).Parse());

            await eval.Evaluate(new Parser(new Lexer("INSERT INTO db.TypeTest (ID, FloatCol, CharCol, Varchar2Col, DateCol, TimestampCol) VALUES (1, 123.45, 'A', 'Hello', TO_DATE('2023-01-01', 'YYYY-MM-DD'), TO_TIMESTAMP('2023-01-01 12:00:00', 'YYYY-MM-DD HH24:MI:SS'));").Tokenize()).Parse());

            await eval.Evaluate(new Parser(new Lexer("SELECT * FROM db.TypeTest;").Tokenize()).Parse());
            var rows = eval.LastResult?.Rows;
            Assert.NotNull(rows);
            Assert.Single(rows);
            var row = rows[0];
            Assert.Equal(123.45m, Convert.ToDecimal(row["FLOATCOL"]));
            Assert.Equal("Hello", row["VARCHAR2COL"]?.ToString()?.Trim());
        }

        private async Task TestFunctions(Evaluator eval, string connStr)
        {
            AnsiConsole.MarkupLine("  - Testing Oracle Specific Functions...");

            await eval.Evaluate(new Parser(new Lexer("SELECT SUBSTR('Hello World', 7, 5) AS Sub FROM db.TypeTest WHERE ROWNUM <= 1;").Tokenize()).Parse());
            Assert.Equal("World", eval.LastResult?.Rows[0]["SUB"]?.ToString());

            await eval.Evaluate(new Parser(new Lexer("SELECT SYSDATE AS Now;").Tokenize()).Parse());
            string sql = "SELECT * FROM db.TypeTest WHERE LENGTH(Varchar2Col) = 5;";
            await eval.Evaluate(new Parser(new Lexer(sql).Tokenize()).Parse());
            Assert.NotNull(eval.LastResult);
            Assert.Single(eval.LastResult!.Rows);
        }

        private async Task TestMetadata(Evaluator eval, string connStr)
        {
            AnsiConsole.MarkupLine("  - Testing Metadata Discovery...");
            if (eval.Connections.TryGetValue("db", out var ds) && ds is IDatabaseSource db)
            {
                var tables = (await db.GetTablesAsync()).ToList();
                Assert.Contains(tables, t => t.EndsWith(".TYPETEST", StringComparison.OrdinalIgnoreCase) || t.Equals("TYPETEST", StringComparison.OrdinalIgnoreCase));

                var columns = (await db.GetColumnsAsync("typetest")).ToList();
                Assert.Contains(columns, c => c.Equals("VARCHAR2COL", StringComparison.OrdinalIgnoreCase));
            }
        }

        // The driver gives a NUMBER with places as a double, and fails for one with more digits than a decimal has.
        [Fact]
        [Trait("CompatBreak", "0.25")]
        public async Task Numbers_are_read_as_their_columns_say()
        {
            var name = "NUMBERS_" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
            await using var connection = new global::Oracle.ManagedDataAccess.Client.OracleConnection(_fixture.OracleConnectionString);
            await connection.OpenAsync();
            async Task Run(string sql)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync();
            }
            await Run($"CREATE TABLE {name} (MONEY NUMBER(10,2), WHOLE NUMBER(9), LARGE NUMBER(38), ANYTHING NUMBER, F FLOAT, D BINARY_DOUBLE)");
            try
            {
                await Run($"INSERT INTO {name} VALUES (10.5, 3, 12345678901234567890123456789, 1/3, 3, 3)");
                await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
                await evaluator.Evaluate(new Lexer($"CREATE CONNECTION db AS ORACLE('{_fixture.OracleConnectionString}'); SELECT * FROM db.{name};").TokenizeToScript());
                var table = evaluator.LastResult!;
                var row = Assert.Single(table.Rows);
                Assert.Equal("10.50", Assert.IsType<decimal>(row["MONEY"]).ToString(System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal("DECIMAL(10,2)", table.Schema.TypeOf("MONEY")?.ToString());
                Assert.Equal(3, row["WHOLE"]);
                Assert.Equal(12345678901234567890123456789m, row["LARGE"]);
                Assert.Equal(0.3333333333333333333333333333m, row["ANYTHING"]);
                Assert.Equal(3m, row["F"]);
                Assert.Equal(3d, row["D"]);

                // More digits than a DECIMAL has: an error, not another number.
                await Run($"UPDATE {name} SET LARGE = 12345678901234567890123456789012345678");
                await Assert.ThrowsAnyAsync<Exception>(() => evaluator.Evaluate(new Lexer($"SELECT LARGE FROM db.{name};").TokenizeToScript()));
            }
            finally { await Run($"DROP TABLE {name}"); }
        }

        [Fact]
        public async Task MissingTable_ReadBatches_WrapsAsExecutionException()
        {
            var ds = new OracleDataSource(
                SystemExecutionContext.Instance,
                _fixture.OracleConnectionString,
                $"missing_table_{Guid.NewGuid():N}");

            var ex = await Assert.ThrowsAsync<ExecutionException>(async () =>
            {
                await foreach (var _ in ds.ReadBatches(batchSize: 10))
                {
                }
            });

            Assert.Contains("Oracle", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task InvalidSql_ExecuteRawSql_WrapsAsExecutionException()
        {
            var ds = new OracleDataSource(
                SystemExecutionContext.Instance,
                _fixture.OracleConnectionString);

            var ex = await Assert.ThrowsAsync<ExecutionException>(async () =>
            {
                await foreach (var _ in ds.ExecuteRawSql("SELECT * FROM"))
                {
                }
            });

            Assert.Contains("Oracle", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }
}
