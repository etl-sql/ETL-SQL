using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ETL_SQL.Connectors.Postgres;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using Npgsql;
using Xunit;

namespace ETL_SQL.Tests.Integration;

/// <summary>
/// Live round trip for the POSTGRES text COPY write path. DB07 measured binary COPY against this
/// loader (104 ms vs 92 ms on 25,000 rows) and was not adopted, so these tests pin the text path.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Connector", "POSTGRES")]
[Collection("Database collection")]
[Trait("CompatBreak", "0.25")]
public sealed class PostgresCopyRoundTripTests
{
    private readonly DatabaseFixture _fixture;

    [Theory]
    [InlineData("date 'infinity'")]
    [InlineData("timestamp '-infinity'")]
    [InlineData("timestamptz 'infinity'")]
    [InlineData("ARRAY[1,NULL]")]
    [InlineData("interval '1 month'")]
    [InlineData("interval '-1 day'")]
    [InlineData("numeric 'NaN'")]
    public async Task UnsupportedValuesIdentifyTheColumn(string expression)
    {
        await using var connection = new NpgsqlConnection(_fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT {expression} AS end_value", connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var error = Assert.Throws<ExecutionException>(() => PostgresDataSource.MapPostgresValue(reader, 0));
        Assert.Contains("end_value", error.Message);
    }

    public PostgresCopyRoundTripTests(DatabaseFixture fixture) => _fixture = fixture;

    private static async IAsyncEnumerable<DataTable> Batches(params DataTable[] tables)
    {
        foreach (var t in tables) yield return t;
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<DataTable> FailAfter(DataTable first)
    {
        yield return first;
        await Task.CompletedTask;
        throw new InvalidOperationException("upstream source failed");
    }

    private static async Task<long> CountAsync(NpgsqlConnection admin, string table)
    {
        await using var cmd = new NpgsqlCommand($"SELECT COUNT(*) FROM public.{table};", admin);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    /// <summary>#592: a TIME column lost its seconds when it was read, also in rows that a MERGE did not change.</summary>
    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task ATimeColumn_KeepsItsSeconds_WhenItIsReadLoadedAndWrittenBack()
    {
        var suffix = Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(_fixture.PostgresConnectionString);
        await admin.OpenAsync();
        async Task<string> Times(string table)
        {
            await using var cmd = new NpgsqlCommand($"SELECT string_agg(x::text, ',' ORDER BY id) FROM {table}", admin);
            return $"{await cmd.ExecuteScalarAsync()}";
        }
        try
        {
            await using (var create = new NpgsqlCommand($@"
CREATE TABLE t1_{suffix} (id INT, x TIME); INSERT INTO t1_{suffix} VALUES (1, '10:11:12'), (2, '23:59:59.123456');
CREATE TABLE t2_{suffix} (id INT, x TIME);", admin))
                await create.ExecuteNonQueryAsync();

            await using var ev = ReplaceTestRun.Evaluator(null);
            ev.Connections["pg"] = new PostgresDataSource(ev, _fixture.PostgresConnectionString, "");
            var sql = $@"
SELECT id, x INTO #c FROM pg.t1_{suffix};
INSERT INTO pg.t2_{suffix} SELECT id, x FROM #c;
CREATE TABLE #s (id INT, x TIME); INSERT INTO #s VALUES (1, '01:02:03');
MERGE INTO pg.t1_{suffix} AS t USING #s AS s ON t.id = s.id WHEN MATCHED THEN UPDATE SET x = s.x;
SELECT CAST(x AS VARCHAR(20)) AS x FROM #c WHERE id = 2;";
            await ev.Evaluate(new ETL_SQL.Core.Parser.Parser(new ETL_SQL.Core.Parser.Lexer(sql).Tokenize(), sql).Parse());
            Assert.StartsWith("23:59:59.123456", $"{ev.LastResult!.Rows[0]["x"]}");
            Assert.Equal("10:11:12,23:59:59.123456", await Times($"t2_{suffix}"));
            Assert.Equal("01:02:03,23:59:59.123456", await Times($"t1_{suffix}"));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP TABLE IF EXISTS t1_{suffix}, t2_{suffix};", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    /// <summary>#593: a load error has the rule, the table, the line and, if known, the column.</summary>
    [Theory]
    [InlineData("1", "SYNTHETIC_MARKER_A", "500", "ck_amount", null)]
    [InlineData("1", "SYNTHETIC_MARKER_A", null, "amount", null)]
    [InlineData("1", "SYNTHETIC_MARKER_A", "SYNTHETIC_MARKER_B", "integer", "amount")]
    [InlineData("1", "SYNTHETIC_MARKER_A", "99999999999999", "integer", "amount")]
    [InlineData("7", "SYNTHETIC_MARKER_A", "5", "_pkey", null)]
    [Trait("CompatBreak", "0.24")]
    public async Task ARejectedRow_IsNotInTheError(string id, string text, string? amount, string rule, string? column)
    {
        var table = "copy_err_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(_fixture.PostgresConnectionString);
        await admin.OpenAsync();
        try
        {
            await using (var create = new NpgsqlCommand($@"
CREATE TABLE {table} (id INT PRIMARY KEY, txt TEXT, amount INT NOT NULL CONSTRAINT ck_amount CHECK (amount < 100));
INSERT INTO {table} VALUES (7, 'keep', 1);", admin))
                await create.ExecuteNonQueryAsync();
            var ds = new PostgresDataSource(SystemExecutionContext.Instance, _fixture.PostgresConnectionString + ";Include Error Detail=true", $"public.{table}");
            var batch = new DataTable();
            batch.SetColumns(["id", "txt", "amount"]);
            await batch.AddRowAsync(new Row { ["id"] = "2", ["txt"] = "SYNTHETIC_MARKER_C", ["amount"] = "3" });
            await batch.AddRowAsync(new Row { ["id"] = id, ["txt"] = text, ["amount"] = amount });
            var error = await Assert.ThrowsAsync<ExecutionException>(() => ds.WriteBatches(Batches(batch), append: true));
            Assert.DoesNotContain("SYNTHETIC_MARKER", $"{error}");
            Assert.DoesNotContain("99999999999999", $"{error}");
            Assert.Contains(rule, error.Message);
            Assert.Contains($"COPY {table}, line 2" + (column == null ? ")" : $", column {column})"), error.Message);
            Assert.Equal(1L, await CountAsync(admin, table));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP TABLE IF EXISTS {table};", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task TextCopy_RoundTripsTypes_LoadsEnums_AndCommitsNothingOnFailure()
    {
        var connStr = _fixture.PostgresConnectionString;
        var context = SystemExecutionContext.Instance;
        var suffix = Guid.NewGuid().ToString("N");
        var table = "copy_rt_" + suffix;
        var enumType = "copy_mood_" + suffix;
        var enumTable = "copy_enum_" + suffix;

        await using var admin = new NpgsqlConnection(connStr);
        await admin.OpenAsync();
        try
        {
            await using (var create = new NpgsqlCommand($@"
CREATE TABLE public.{table} (id INT, txt TEXT, num NUMERIC(18,4), ts TIMESTAMPTZ, dt DATE, uid UUID, flag BOOLEAN, raw BYTEA);
CREATE TYPE public.{enumType} AS ENUM ('happy', 'sad');
CREATE TABLE public.{enumTable} (id INT, mood public.{enumType});", admin))
            {
                await create.ExecuteNonQueryAsync();
            }

            var ds = new PostgresDataSource(context, connStr, $"public.{table}");
            var guid = Guid.Parse("11112222-3333-4444-5555-666677778888");
            var ts = new DateTimeOffset(2026, 11, 24, 10, 30, 45, TimeSpan.Zero);
            var date = new DateOnly(2026, 11, 24);
            var bytes = new byte[] { 0x00, 0x01, 0x7F, 0x80, 0xFF };
            const string tricky = "col1\tcol2\nline2\r\nC:\\new\\path";

            // 1. Tabs, newlines, backslashes, a literal \N string, typed values and NULLs.
            var batch = new DataTable();
            batch.SetColumns(["id", "txt", "num", "ts", "dt", "uid", "flag", "raw"]);
            await batch.AddRowAsync(new Row
            {
                ["id"] = 1m,
                ["txt"] = tricky,
                ["num"] = 12345.6789m,
                ["ts"] = ts,
                ["dt"] = date,
                ["uid"] = guid,
                ["flag"] = true,
                ["raw"] = bytes
            });
            await batch.AddRowAsync(new Row
            {
                ["id"] = 2m,
                ["txt"] = "\\N",
                ["num"] = null,
                ["ts"] = null,
                ["dt"] = null,
                ["uid"] = null,
                ["flag"] = null,
                ["raw"] = null
            });
            await ds.WriteBatches(Batches(batch), append: false);

            await using (var verify = new NpgsqlCommand($"SELECT id, txt, num, ts, dt, uid, flag, raw FROM public.{table} ORDER BY id;", admin))
            await using (var reader = await verify.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal(1, reader.GetInt32(0));
                Assert.Equal(tricky, reader.GetString(1));
                Assert.Equal(12345.6789m, reader.GetDecimal(2));
                Assert.Equal(ts.UtcDateTime, reader.GetDateTime(3).ToUniversalTime());
                Assert.Equal(date, reader.GetFieldValue<DateOnly>(4));
                Assert.Equal(guid, reader.GetGuid(5));
                Assert.True(reader.GetBoolean(6));
                Assert.Equal(bytes, (byte[])reader.GetValue(7));

                Assert.True(await reader.ReadAsync());
                Assert.Equal("\\N", reader.GetString(1));
                for (int i = 2; i <= 7; i++) Assert.True(reader.IsDBNull(i));
                Assert.False(await reader.ReadAsync());
            }

            // 2. A bad value on row 2 fails the whole COPY; the message names the line and column.
            var bad = new DataTable();
            bad.SetColumns(["id", "txt", "uid"]);
            await bad.AddRowAsync(new Row { ["id"] = 10m, ["txt"] = "ok", ["uid"] = guid });
            await bad.AddRowAsync(new Row { ["id"] = 11m, ["txt"] = "bad", ["uid"] = "not-a-valid-uuid" });
            var badEx = await Assert.ThrowsAsync<ExecutionException>(() => ds.WriteBatches(Batches(bad), append: true));
            Assert.Contains("line 2", badEx.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("uid", badEx.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("not-a-valid-uuid", $"{badEx}");
            Assert.Equal(2L, await CountAsync(admin, table));

            // 3. The source fails after rows were already sent: the COPY is cancelled, not completed.
            var partial = new DataTable();
            partial.SetColumns(["id", "txt"]);
            await partial.AddRowAsync(new Row { ["id"] = 20m, ["txt"] = "sent before the failure" });
            await Assert.ThrowsAnyAsync<Exception>(() => ds.WriteBatches(FailAfter(partial), append: true));
            Assert.Equal(2L, await CountAsync(admin, table));

            // 4. Enum columns load through the server's input function.
            var enumDs = new PostgresDataSource(context, connStr, $"public.{enumTable}");
            var enumBatch = new DataTable();
            enumBatch.SetColumns(["id", "mood"]);
            await enumBatch.AddRowAsync(new Row { ["id"] = 1m, ["mood"] = "happy" });
            await enumDs.WriteBatches(Batches(enumBatch), append: true);
            Assert.Equal(1L, await CountAsync(admin, enumTable));

            // 5. Rollback discards COPY writes made inside a transaction.
            await using (var txDs = new PostgresDataSource(context, connStr, $"public.{table}"))
            {
                await txDs.BeginTransactionAsync();
                var tx = new DataTable();
                tx.SetColumns(["id", "txt"]);
                await tx.AddRowAsync(new Row { ["id"] = 99m, ["txt"] = "rolled-back" });
                await txDs.WriteBatches(Batches(tx), append: true);
                await txDs.RollbackAsync();
            }
            Assert.Equal(2L, await CountAsync(admin, table));
        }
        finally
        {
            await using var drop = new NpgsqlCommand(
                $"DROP TABLE IF EXISTS public.{table}; DROP TABLE IF EXISTS public.{enumTable}; DROP TYPE IF EXISTS public.{enumType};",
                admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
