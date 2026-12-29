using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Connectors.SqlServer;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using Microsoft.Data.SqlClient;
using Xunit;

namespace ETL_SQL.Tests.Integration.Connectors
{
    /// <summary>
    /// Package 3B (#176): the bulk writer describes the destination's columns so typed values load exactly
    /// (Package 3A). It described only names in the connection's database and plain <c>#name</c> temp tables, so
    /// a same-instance three-part name (<c>OtherDb.dbo.T</c>), <c>tempdb..#t</c> and a double-quoted <c>"#t"</c>
    /// fell back to text staging and a scaled decimal such as <c>1.00</c> failed to load into an INT column.
    /// </summary>
    [Trait("Category", "Integration")]
    [Trait("Connector", "MSSQL")]
    public sealed class SqlServerDestinationResolutionTests : IClassFixture<SqlServerBulkWriteFixture>
    {
        private readonly SqlServerBulkWriteFixture _fixture;

        public SqlServerDestinationResolutionTests(SqlServerBulkWriteFixture fixture) => _fixture = fixture;

        [Theory]
        [InlineData("{0}.dbo.T")]
        [InlineData("[{0}].[dbo].[T]")]
        [InlineData("{0}..T")]
        public async Task SameInstanceThreePartNameResolvesTheOtherDatabasesColumns(string nameFormat)
        {
            await WithOtherDatabaseAsync(async (otherDb, otherCs) =>
            {
                await ExecAsync(otherCs, "CREATE TABLE dbo.T (v INT NULL, d DECIMAL(5,2) NULL);");
                await using (var source = Source(_fixture.ConnectionString, string.Format(CultureInfo.InvariantCulture, nameFormat, otherDb)))
                    await source.WriteBatches(Batch(("v", "d"), (1.000000000000000000m, 123.45m), (-5.00m, 1.005m)), append: true);

                Assert.Equal(new[] { "-5|1.01", "1|123.45" }, await ReadAsync(otherCs, "SELECT v, d FROM dbo.T ORDER BY v;"));
            });
        }

        [Fact]
        public async Task CrossDatabaseDestinationKeepsDecimalPrecisionLimits()
        {
            await WithOtherDatabaseAsync(async (otherDb, otherCs) =>
            {
                await ExecAsync(otherCs, "CREATE TABLE dbo.T (v INT NULL, d DECIMAL(5,2) NULL);");
                await using var source = Source(_fixture.ConnectionString, $"{otherDb}.dbo.T");
                var ex = await Assert.ThrowsAsync<ExecutionException>(() =>
                    source.WriteBatches(Batch(("v", "d"), (1m, 1234.5m)), append: true));
                Assert.Contains("SQL Server connector error", ex.Message);
                Assert.Empty(await ReadAsync(otherCs, "SELECT v FROM dbo.T;"));
            });
        }

        [Fact]
        public async Task ThreePartNameUsesTheNamedDatabaseNotATableOfTheSameNameHere()
        {
            var table = "Shadow_" + Guid.NewGuid().ToString("N");
            await ExecAsync(_fixture.ConnectionString, $"CREATE TABLE dbo.{table} (v VARCHAR(40) NULL, d VARCHAR(40) NULL);");
            try
            {
                await WithOtherDatabaseAsync(async (otherDb, otherCs) =>
                {
                    await ExecAsync(otherCs, $"CREATE TABLE dbo.{table} (v INT NULL, d DECIMAL(5,2) NULL);");
                    await using (var source = Source(_fixture.ConnectionString, $"{otherDb}.dbo.{table}"))
                        await source.WriteBatches(Batch(("v", "d"), (7.000m, 2.5m)), append: true);
                    Assert.Equal(new[] { "7|2.50" }, await ReadAsync(otherCs, $"SELECT v, d FROM dbo.{table};"));
                });
            }
            finally { await ExecAsync(_fixture.ConnectionString, $"DROP TABLE IF EXISTS dbo.{table};"); }
        }

        [Fact]
        public async Task CrossDatabaseOverwriteTruncatesTheNamedTable()
        {
            await WithOtherDatabaseAsync(async (otherDb, otherCs) =>
            {
                await ExecAsync(otherCs, "CREATE TABLE dbo.T (v INT NULL, d DECIMAL(5,2) NULL); INSERT INTO dbo.T VALUES (99, 9.99);");
                await using (var source = Source(_fixture.ConnectionString, $"{otherDb}.dbo.T"))
                    await source.WriteBatches(Batch(("v", "d"), (3.00m, 0.5m)), append: false);
                Assert.Equal(new[] { "3|0.50" }, await ReadAsync(otherCs, "SELECT v, d FROM dbo.T;"));
            });
        }

        /// <summary>
        /// A login holding only INSERT and SELECT on the destination (no VIEW DEFINITION, no server or database role)
        /// still gets typed staging: the column lookup needs no more than the write itself.
        /// </summary>
        [Fact]
        public async Task CrossDatabaseLookupNeedsNoGrantBeyondTheWrite()
        {
            await WithOtherDatabaseAsync(async (otherDb, otherCs) =>
            {
                var login = "pkg3b_" + Guid.NewGuid().ToString("N")[..12];
                var password = "Pkg3b!" + Guid.NewGuid().ToString("N");
                var home = new SqlConnectionStringBuilder(_fixture.ConnectionString).InitialCatalog;
                await ExecAsync(_fixture.ConnectionString, $"CREATE LOGIN [{login}] WITH PASSWORD = '{password}', CHECK_POLICY = OFF;");
                try
                {
                    await ExecAsync(_fixture.ConnectionString, $"CREATE USER [{login}] FOR LOGIN [{login}];");
                    await ExecAsync(otherCs, $"CREATE TABLE dbo.T (v INT NULL, d DECIMAL(5,2) NULL); CREATE USER [{login}] FOR LOGIN [{login}]; GRANT INSERT, SELECT ON dbo.T TO [{login}];");
                    var limited = new SqlConnectionStringBuilder(_fixture.ConnectionString)
                    {
                        UserID = login,
                        Password = password,
                        InitialCatalog = home,
                        Pooling = false,
                    }.ConnectionString;

                    await using (var source = Source(limited, $"{otherDb}.dbo.T"))
                        await source.WriteBatches(Batch(("v", "d"), (4.00m, 1.25m)), append: true);
                    Assert.Equal(new[] { "4|1.25" }, await ReadAsync(otherCs, "SELECT v, d FROM dbo.T;"));
                    Assert.Equal(new[] { "0|0" }, await ReadAsync(limited,
                        $"SELECT IS_SRVROLEMEMBER('sysadmin'), HAS_PERMS_BY_NAME('{otherDb}.dbo.T', 'OBJECT', 'VIEW DEFINITION');"));
                }
                finally
                {
                    SqlConnection.ClearAllPools();
                    await ExecAsync(_fixture.ConnectionString, $"IF USER_ID('{login}') IS NOT NULL DROP USER [{login}]; DROP LOGIN [{login}];");
                }
            });
        }

        [Theory]
        [InlineData("tempdb..#pkg3b_t")]
        [InlineData("tempdb.dbo.#pkg3b_t")]
        [InlineData("\"#pkg3b_t\"")]
        [InlineData("[#pkg3b_t]")]
        [InlineData("#pkg3b_t")]
        public async Task SessionTempTableNameFormsResolveThroughTempdb(string name)
        {
            await using var source = Source(_fixture.ConnectionString, name);
            await source.BeginTransactionAsync();
            await foreach (var _ in source.ExecuteRawSql("CREATE TABLE #pkg3b_t (v INT NOT NULL, d DECIMAL(5,2) NULL); INSERT INTO #pkg3b_t VALUES (99, 9.99);")) { }
            await source.WriteBatches(Batch(("v", "d"), (55.000000m, 1.5m), (0.0m, 2m)), append: false);
            var values = new List<string>();
            await foreach (var batch in source.ExecuteRawSql("SELECT v, d FROM #pkg3b_t ORDER BY v;"))
                values.AddRange(batch.Rows.Select(r => $"{Canonical(r["v"])}|{Canonical(r["d"])}"));
            await source.RollbackAsync();
            Assert.Equal(new[] { "0|2.00", "55|1.50" }, values);
        }

        [Fact]
        public async Task GlobalTempTableResolvesThroughTempdb()
        {
            var name = "##pkg3b_" + Guid.NewGuid().ToString("N");
            await using var source = Source(_fixture.ConnectionString, name);
            await source.BeginTransactionAsync();
            await foreach (var _ in source.ExecuteRawSql($"CREATE TABLE {name} (v INT NOT NULL);")) { }
            await source.WriteBatches(SingleColumn(8.00m), append: true);
            var values = new List<string>();
            await foreach (var batch in source.ExecuteRawSql($"SELECT v FROM {name};"))
                values.AddRange(batch.Rows.Select(r => Canonical(r["v"])));
            await source.RollbackAsync();
            Assert.Equal(new[] { "8" }, values);
        }

        private static async IAsyncEnumerable<DataTable> SingleColumn(object? value)
        {
            var batch = new DataTable();
            batch.SetColumns(new[] { "v" });
            var row = batch.NewRow();
            row["v"] = value;
            await batch.AddRowAsync(row);
            yield return batch;
        }

        [Theory]
        [InlineData("T", "[T]")]
        [InlineData("dbo.T", "[dbo].[T]")]
        [InlineData("Db.dbo.T", "[Db].[dbo].[T]")]
        [InlineData("tempdb..#t", "[tempdb]..[#t]")]
        [InlineData("[#t]", "[#t]")]
        [InlineData("\"#t\"", "[#t]")]
        [InlineData("[dbo].[odd]]name]", "[dbo].[odd]]name]")]
        [InlineData("\"say \"\"hi\"\"\".T", "[say \"hi\"].[T]")]
        [InlineData("[a.b].c", "[a.b].[c]")]
        [InlineData("x]y", "[x]]y]")]
        public void QuoteIdentifierKeepsDelimitedAndOmittedParts(string name, string expected) =>
            Assert.Equal(expected, SqlServerDataSource.QuoteIdentifier(name));

        private static SqlServerDataSource Source(string connectionString, string table) =>
            new(SystemExecutionContext.Instance, connectionString, table);

        private async Task WithOtherDatabaseAsync(Func<string, string, Task> body)
        {
            var otherDb = "Pkg3bOther_" + Guid.NewGuid().ToString("N");
            await ExecAsync(_fixture.ConnectionString, $"CREATE DATABASE {otherDb};");
            var otherCs = new SqlConnectionStringBuilder(_fixture.ConnectionString) { InitialCatalog = otherDb }.ConnectionString;
            try { await body(otherDb, otherCs); }
            finally
            {
                SqlConnection.ClearAllPools();
                await ExecAsync(_fixture.ConnectionString, $"ALTER DATABASE {otherDb} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {otherDb};");
            }
        }

        private static async IAsyncEnumerable<DataTable> Batch((string, string) names, params (object?, object?)[] rows)
        {
            var batch = new DataTable();
            batch.SetColumns(new[] { names.Item1, names.Item2 });
            foreach (var (first, second) in rows)
            {
                var row = batch.NewRow();
                row[names.Item1] = first;
                row[names.Item2] = second;
                await batch.AddRowAsync(row);
            }
            yield return batch;
        }

        private static async Task ExecAsync(string connectionString, string sql)
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        private static async Task<string[]> ReadAsync(string connectionString, string sql)
        {
            var rows = new List<string>();
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(sql, conn);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Canonical(reader.IsDBNull(i) ? null : reader.GetValue(i)))));
            return rows.ToArray();
        }

        private static string Canonical(object? value) => SqlServerBulkWriteTypeFidelityTests.Canonical(value);
    }
}
