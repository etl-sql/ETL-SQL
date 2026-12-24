using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>The SQLite guard finds a read in every part of a query, not only in the parts that are syntax tree nodes.</summary>
public sealed class SqliteReadScanTests
{
    private const string Read = "(SELECT MAX(id) FROM db.t)";

    [Theory]
    [InlineData("SELECT 1 AS a UNION SELECT 2 ORDER BY " + Read, true)]
    [InlineData("SELECT 1 AS a UNION SELECT 2 ORDER BY 1 LIMIT 1 OFFSET " + Read, true)]
    [InlineData("SELECT 1 AS a UNION SELECT 2 ORDER BY 1 OFFSET " + Read + " ROWS FETCH NEXT 1 ROWS ONLY", true)]
    [InlineData("SELECT * FROM (SELECT 1 AS a UNION SELECT 2 ORDER BY " + Read + ") q", true)]
    [InlineData("SELECT 1 AS a UNION SELECT id FROM db.t", true)]
    [InlineData("SELECT 1 AS a UNION SELECT 2 ORDER BY 1 LIMIT 1 OFFSET 1", false)]
    [InlineData("SELECT 1 AS a UNION SELECT 2 ORDER BY (SELECT MAX(id) FROM #t)", false)]
    public async Task Finds_a_read_in_any_clause(string query, bool readsSqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql-scan-{Guid.NewGuid():N}.db");
        try
        {
            var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            await evaluator.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE='{path.Replace('\\', '/')}');"));

            Assert.Equal(readsSqlite, SqliteExecutionProfile.Scan(Parse(query + ";").Statements.Single(), null, evaluator).ReadsSqlite);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Finds_a_read_in_a_part_that_is_not_a_node()
    {
        var path = Path.Combine(Path.GetTempPath(), $"etlsql-scan-{Guid.NewGuid():N}.db");
        try
        {
            var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            await evaluator.Evaluate(Parse($"CREATE CONNECTION db AS SQLITE(DATABASE='{path.Replace('\\', '/')}');"));
            var read = new SubqueryExpression(Parse("SELECT MAX(id) FROM db.t;").Statements.Single());
            var columns = new JsonTableSpec([new JsonTableColumnSpec("a", "INT", null, DefaultOnEmpty: read)]);

            Assert.True(SqliteExecutionProfile.Scan(columns, null, evaluator).ReadsSqlite);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static Script Parse(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();
}
