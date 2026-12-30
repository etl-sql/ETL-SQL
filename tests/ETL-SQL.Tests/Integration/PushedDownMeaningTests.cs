using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>A query that a database runs has the same answer as one that the engine runs over the same rows.</summary>
[Trait("Category", "Integration")]
[Collection("MySQL collection")]
public sealed class PushedDownMeaningTests(MySqlFixture mysql)
{
    /// <summary>GitHub #749: MySQL reads || as OR.</summary>
    [Fact]
    [Trait("Connector", "MYSQL")]
    [Trait("CompatBreak", "0.25")]
    public async Task MySqlJoinsText()
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var evaluator = services.GetRequiredService<Evaluator>();
        evaluator.Connections["db"] = services.GetRequiredService<IConnectorRegistry>().GetConnector("MYSQL")!
            .CreateDataSource(evaluator, mysql.MySqlConnectionString, null);
        const string rows = "(id INT, a VARCHAR(20), b VARCHAR(20)); INSERT INTO {0} VALUES (1, 'x', 'y'), (2, 'z', NULL), (7, '7', '2');";
        await Run("EXECUTE db BEGIN DROP TABLE IF EXISTS meaning; CREATE TABLE meaning " + string.Format(rows, "meaning") + " END");
        await Run("CREATE TABLE #m " + string.Format(rows, "#m"));

        foreach (var (query, expected) in new[]
        {
            ("SELECT a || b FROM {0} ORDER BY id;", "xy|<null>|72"),
            ("SELECT a || '-' || b || id FROM {0} ORDER BY id;", "x-y1|<null>|7-27"),
            ("SELECT id FROM {0} WHERE a || b = 'xy';", "1")
        })
        {
            Assert.Equal((query, expected), (query, await Run(string.Format(query, "#m"))));
            Assert.Equal((query, expected), (query, await Run(string.Format(query, "db.meaning"))));
        }

        async Task<string> Run(string sql)
        {
            await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
            return string.Join("|", evaluator.LastResult?.Rows.Select(row => row[0]?.ToString() ?? "<null>") ?? []);
        }
    }
}
