using ETL_SQL.App;
using ETL_SQL.Common;
using MySqlDataSource = ETL_SQL.Connectors.MySql.MySqlDataSource;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Testcontainers.MySql;
using Xunit;

namespace ETL_SQL.Tests.Integration;

[Trait("Category", "Integration")]
[Trait("Connector", "MYSQL")]
public class MySqlWriteRouteTests
{
    private static DataTable Sample(int id)
    {
        var table = new DataTable();
        table.SetColumns(["id", "order", "d", "b", "optional"]);
        table.Rows.Add(new Row(table.Schema, [id, "dummy ' value", new DateOnly(2026, 12, 22), new byte[] { 0, 9, 255 }, null]));
        return table;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WritesRespectBothOptInsAndNeverReplay(bool server)
    {
        await using var container = new MySqlBuilder("mysql:8.0").WithUsername("root")
            .WithCommand($"--local-infile={(server ? 1 : 0)}").Build();
        await container.StartAsync();
        await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        await using var conn = new MySqlConnection(container.GetConnectionString());
        await conn.OpenAsync();
        async Task<long> Count(string sql)
        {
            await using var cmd = new MySqlCommand(sql, conn);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        await Count("CREATE TABLE dest (id INT PRIMARY KEY, `order` VARCHAR(64), d DATE, b VARBINARY(8), optional INT NULL)");
        // MySQL normally exposes this variable to all users. Exercise denied lookup on
        // the same live connection with a synthetic server error and confirm it is still usable.
        await using (var denied = new MySqlCommand("SIGNAL SQLSTATE '42000' SET MYSQL_ERRNO=1227, MESSAGE_TEXT='denied'", conn))
            Assert.False(await MySqlDataSource.ProbeLocalAsync(denied, CancellationToken.None));
        Assert.Equal(1, await Count("SELECT 1"));
        const string loads = "SELECT COUNT_STAR FROM performance_schema.events_statements_summary_global_by_event_name WHERE EVENT_NAME='statement/sql/load'";
        Assert.Equal(server ? 1 : 0, await Count("SELECT @@global.local_infile"));
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM performance_schema.events_statements_summary_global_by_event_name WHERE EVENT_NAME='statement/sql/load'"));
        foreach (var client in new[] { false, true })
        {
            var cs = new MySqlConnectionStringBuilder(container.GetConnectionString()) { Server = "127.0.0.1", AllowLoadLocalInfile = client };
            await using var db = new MySqlDataSource(ev, cs.ConnectionString, "dest");
            long before = await Count(loads);
            await db.WriteBatches(new[] { Sample(1), Sample(2) }.ToAsyncEnumerable(), append: false);
            Assert.Equal(client && server ? 2 : 0, await Count(loads) - before);
            Assert.Equal(2, await Count("SELECT COUNT(*) FROM dest WHERE HEX(b)='0009FF' AND d='2026-12-22' AND optional IS NULL AND `order`='dummy '' value'"));

            ev.IsWhatIf = true;
            await db.WriteBatches(new[] { Sample(3) }.ToAsyncEnumerable(), append: false);
            ev.IsWhatIf = false;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                db.WriteBatches(new[] { Sample(3) }.ToAsyncEnumerable(), false, new CancellationToken(true)));
            Assert.Equal(2, await Count("SELECT COUNT(*) FROM dest"));

            await db.BeginTransactionAsync();
            await db.WriteBatches(new[] { Sample(3) }.ToAsyncEnumerable(), append: true);
            await Assert.ThrowsAsync<ExecutionException>(() => db.WriteBatches(new[] { Sample(4) }.ToAsyncEnumerable(), append: false));
            await db.RollbackAsync();
            Assert.Equal(2, await Count("SELECT COUNT(*) FROM dest"));

            before = await Count(loads);
            var error = await Assert.ThrowsAsync<ExecutionException>(() =>
                db.WriteBatches(new[] { Sample(3), Sample(3) }.ToAsyncEnumerable(), append: true));
            Assert.Contains("partial", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("dummy", error.ToString());
            Assert.Null(error.InnerException);
            Assert.Equal(3, await Count("SELECT COUNT(*) FROM dest"));
            Assert.Equal(client && server ? 2 : 0, await Count(loads) - before);
            using var canceled = new CancellationTokenSource();
            async IAsyncEnumerable<DataTable> Interrupted()
            {
                yield return Sample(4);
                await canceled.CancelAsync();
                yield return Sample(5);
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                db.WriteBatches(Interrupted(), true, canceled.Token));
            Assert.Equal(1, await Count("SELECT COUNT(*) FROM dest WHERE id=4"));
            Assert.Equal(0, await Count("SELECT COUNT(*) FROM dest WHERE id=5"));

            var oversized = Sample(6);
            oversized.Rows[0]["order"] = new string('x', 100);
            var warning = await Assert.ThrowsAsync<ExecutionException>(() =>
                db.WriteBatches(new[] { oversized }.ToAsyncEnumerable(), append: true));
            Assert.Contains("MYSQL_WRITE_PARTIAL", warning.Message);
            Assert.DoesNotContain("xxx", warning.ToString());
            Assert.Null(warning.InnerException);

            var many = Sample(10);
            for (int id = 11; id <= 270; id++)
                many.Rows.Add(new Row(many.Schema, [id, "more", null, null, null]));
            before = await Count(loads);
            await db.WriteBatches(new[] { many }.ToAsyncEnumerable(), append: true);
            Assert.Equal(261, await Count("SELECT COUNT(*) FROM dest WHERE id>=10"));
            Assert.Equal(client && server ? 3 : 0, await Count(loads) - before);

            var invalid = Sample(7);
            invalid.SetColumns(["bad\0name"]);
            await Assert.ThrowsAsync<ExecutionException>(() =>
                db.WriteBatches(new[] { invalid }.ToAsyncEnumerable(), append: false));
            Assert.Equal(1, await Count("SELECT COUNT(*) FROM dest WHERE id=4"));
        }

        await Count("CREATE TABLE preserve_rows (id INT PRIMARY KEY)");
        await Count("INSERT INTO preserve_rows VALUES (11)");
        await using var session = new MySqlDataSource(ev, container.GetConnectionString());
        ev.Connections["db"] = session;
        await session.BeginTransactionAsync();
        try
        {
            const string sql = "SELECT 22 AS id INTO db.preserve_rows;";
            var script = new Parser(new Lexer(sql).Tokenize()).Parse();
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => ev.Evaluate(script));
            Assert.Contains("MYSQL_REPLACE_TRANSACTION", refused.ToString());
        }
        finally
        {
            await session.RollbackAsync();
        }
        Assert.Equal(11, await Count("SELECT id FROM preserve_rows"));
    }
}
