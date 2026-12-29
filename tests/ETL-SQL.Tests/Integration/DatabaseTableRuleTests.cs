using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Tests.Integration;

/// <summary>CREATE TABLE sent only names, types and DEFAULT to a database (#381). Runs against live databases.</summary>
[Trait("Category", "Integration")]
[Collection("Database collection")]
public class DatabaseTableRuleTests(DatabaseFixture fixture)
{
    [Fact]
    public Task Sql_server_keeps_the_rules() => CheckAsync("MSSQL", fixture.SqlConnectionString, "dbo");

    [Fact]
    public Task Postgres_keeps_the_rules() => CheckAsync("POSTGRES", fixture.PostgresConnectionString, "public");

    [Fact]
    public Task Oracle_keeps_the_rules() => CheckAsync("ORACLE", fixture.OracleConnectionString, null);

    internal static async Task CheckAsync(string type, string connectionString, string? schema)
    {
        var name = "rules_" + Guid.NewGuid().ToString("N")[..8];
        var (parent, child) = ($"{schema}{(schema == null ? "" : ".")}{name}p", $"{schema}{(schema == null ? "" : ".")}{name}c");
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await Run($"CREATE CONNECTION db AS {type}('{connectionString.Replace("'", "''")}');");
        try
        {
            await Run($"CREATE TABLE db.{parent} (k INT NOT NULL PRIMARY KEY);");
            var create = $"TABLE {(type == "ORACLE" ? "" : "IF NOT EXISTS ")}db.{child} (id INT IDENTITY PRIMARY KEY, v INT DEFAULT 3 NOT NULL CHECK (v > 0), "
                + $"u INT UNIQUE, k INT REFERENCES db.{parent} (k), w INT, CONSTRAINT {name}_w UNIQUE (v, w));";
            await Run("CREATE " + create);
            await Run($"INSERT INTO db.{parent} (k) VALUES (7);");
            await Run($"INSERT INTO db.{child} (v, u, k, w) VALUES (5, 1, 7, 1);");
            if (type != "ORACLE") await Run("CREATE " + create);

            foreach (var broken in new[] { "(NULL, 2, 7, 2)", "(-1, 2, 7, 2)", "(5, 1, 7, 2)", "(5, 2, 8, 2)", "(5, 2, 7, 1)" })
                await Assert.ThrowsAnyAsync<Exception>(() => Run($"INSERT INTO db.{child} (v, u, k, w) VALUES {broken};"));

            // The rows of a query go through the bulk write, with and without a number for the IDENTITY column.
            await Run($"SELECT 2 AS u, 8 AS w INTO #a; INSERT INTO db.{child} (u, w) SELECT u, w FROM #a;");
            await Run($"SELECT 50 AS id, 3 AS u, 9 AS w INTO #b; INSERT INTO db.{child} (id, u, w) SELECT id, u, w FROM #b;");

            await Run($"SELECT id, v, u INTO #r FROM db.{child}; SELECT id, v, u FROM #r ORDER BY u;");
            var rows = evaluator.LastResult!.Rows.Select(row => (Id: Convert.ToInt32(row["id"]), V: Convert.ToInt32(row["v"]), U: Convert.ToInt32(row["u"]))).ToList();
            Assert.Equal([(5, 1), (3, 2), (3, 3)], rows.Select(row => (row.V, row.U)));
            Assert.Equal(50, rows[2].Id);
            Assert.Equal(3, rows.Select(row => row.Id).Distinct().Count());
        }
        finally
        {
            await Run($"DROP TABLE IF EXISTS db.{child}; DROP TABLE IF EXISTS db.{parent};");
        }

        async Task Run(string sql) => await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
    }
}

[Trait("Category", "Integration")]
[Collection("MySQL collection")]
public class MySqlTableRuleTests(MySqlFixture fixture)
{
    [Fact]
    public Task MySql_keeps_the_rules() => DatabaseTableRuleTests.CheckAsync("MYSQL", fixture.MySqlConnectionString, null);
}
