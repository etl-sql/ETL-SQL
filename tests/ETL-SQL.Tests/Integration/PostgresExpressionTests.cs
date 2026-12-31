using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Parser;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ETL_SQL.Tests.Integration;

[Trait("Category", "Integration")]
[Trait("CompatBreak", "0.25")]
[Trait("Connector", "POSTGRES")]
public sealed class PostgresExpressionTests
{
    [Fact]
    public async Task ExpressionsRunOnServerWithBoundValues()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var db = new NpgsqlConnection(postgres.GetConnectionString());
        await db.OpenAsync();
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        await using var setup = new NpgsqlCommand("CREATE TEMP TABLE samples AS SELECT 7 AS n, CURRENT_DATE AS today, DATE '2020-05-04' AS observed", db);
        await setup.ExecuteNonQueryAsync();
        evaluator.DeclareVariable("@v", 5m);
        evaluator.DeclareVariable("@pattern", "a%");
        var failures = new System.Collections.Generic.List<string>();
        foreach (var (expression, expected) in new (string, object)[]
        {
            ("n % 2", 1),
            ("3 BETWEEN 1 AND @v", true),
            ("'abc' LIKE @pattern", true),
            ("CASE WHEN 1 = 1 THEN @v ELSE 0 END", 5m),
            ("CURRENT_DATE() = today", true),
            ("EXTRACT(YEAR FROM observed)", 2020),
            ("POSITION('x' IN 'ax')", 2),
            ("TRIM(BOTH 'x' FROM 'xax')", "a")
        })
        {
            var source = $"SELECT {expression} AS result_value FROM samples;";
            var statement = new Parser(new Lexer(source).Tokenize(), source).Parse().Statements[0];
            var compiled = evaluator.CompileQuery(statement, TestDialects.Of("POSTGRES"));
            Assert.DoesNotContain("@v", compiled.Sql);
            Assert.DoesNotContain("@pattern", compiled.Sql);
            await using var command = new NpgsqlCommand(compiled.Sql, db);
            foreach (var parameter in compiled.Parameters)
                command.Parameters.AddWithValue(parameter.Key, parameter.Value!);
            try
            {
                var result = await command.ExecuteScalarAsync();
                if (!Equals(expected, result)) failures.Add($"{compiled.Sql} returned {result} ({result?.GetType()})");
            }
            catch (PostgresException ex)
            {
                failures.Add($"{compiled.Sql} failed with {ex.SqlState}");
            }
        }
        Assert.True(failures.Count == 0, string.Join(System.Environment.NewLine, failures));
    }
}
