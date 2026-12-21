using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Connectors.SqlServer;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.MsSql;
using Xunit;

namespace ETL_SQL.Tests.Integration.Connectors
{
    /// <summary>One SQL Server 2022 container for the bulk-write type-fidelity cases (Package 3A).</summary>
    public sealed class SqlServerBulkWriteFixture : IAsyncLifetime
    {
        private readonly MsSqlContainer _server = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
            .WithLabel("test-suite", "ETL-SQL.Integration")
            .Build();

        public string ConnectionString { get; private set; } = "";

        public async Task InitializeAsync()
        {
            await _server.StartAsync();
            ConnectionString = _server.GetConnectionString();
        }

        public Task DisposeAsync() => _server.DisposeAsync().AsTask();
    }

    /// <summary>
    /// Package 3A: what <see cref="SqlServerDataSource.WriteBatches(IAsyncEnumerable{DataTable}, bool, System.Threading.CancellationToken)"/>
    /// stores for each engine CLR value and destination column type, read back with SqlClient (stored SQL type and
    /// exact value). Each case states the expected outcome: <c>OK:&lt;sql type&gt;:&lt;value&gt;</c> or
    /// <c>ERR:&lt;message fragment&gt;</c>, and a failure reports the actual outcome.
    /// </summary>
    [Trait("Category", "Integration")]
    [Trait("Connector", "MSSQL")]
    public sealed class SqlServerBulkWriteTypeFidelityTests : IClassFixture<SqlServerBulkWriteFixture>
    {
        private readonly SqlServerBulkWriteFixture _fixture;

        public SqlServerBulkWriteTypeFidelityTests(SqlServerBulkWriteFixture fixture) => _fixture = fixture;

        private static readonly DateTime Instant = new(2023, 1, 2, 13, 45, 30, DateTimeKind.Unspecified);
        private static readonly DateTime InstantWithTicks = Instant.AddTicks(1234567);

        /// <summary>Case ID → (destination column type, engine value, expected outcome).</summary>
        public static readonly IReadOnlyDictionary<string, (string Sql, object? Value, string Expected)> Cases =
            new Dictionary<string, (string, object?, string)>(StringComparer.Ordinal)
            {
                // Integral decimals with nonzero scale (the Package 3 defect), signs, zero and boundaries.
                ["int-decimal-scale18-one"] = ("INT", 1.000000000000000000m, "OK:int:1"),
                ["int-decimal-scale2-negative"] = ("INT", -5.00m, "OK:int:-5"),
                ["int-decimal-scale3-zero"] = ("INT", 0.000m, "OK:int:0"),
                ["int-decimal-scale0"] = ("INT", 7m, "OK:int:7"),
                ["int-decimal-max"] = ("INT", 2147483647.00m, "OK:int:2147483647"),
                ["int-decimal-min"] = ("INT", -2147483648.0m, "OK:int:-2147483648"),
                ["int-decimal-overflow-high"] = ("INT", 2147483648.00m, "ERR:"),
                ["int-decimal-overflow-low"] = ("INT", -2147483649.0m, "ERR:"),
                ["int-decimal-fractional"] = ("INT", 1.5m, "ERR:"),
                ["int-decimal-fractional-small"] = ("INT", 2.001m, "ERR:"),
                ["bigint-decimal-max"] = ("BIGINT", 9223372036854775807.000m, "OK:bigint:9223372036854775807"),
                ["bigint-decimal-overflow"] = ("BIGINT", 9223372036854775808.0m, "ERR:"),
                ["smallint-decimal-scale"] = ("SMALLINT", -32768.00m, "OK:smallint:-32768"),
                ["smallint-decimal-overflow"] = ("SMALLINT", 32768.0m, "ERR:"),
                ["tinyint-decimal-max"] = ("TINYINT", 255.000m, "OK:tinyint:255"),
                ["tinyint-decimal-negative"] = ("TINYINT", -1.0m, "ERR:"),
                ["tinyint-decimal-overflow"] = ("TINYINT", 256.0m, "ERR:"),
                // Existing integer behaviour.
                ["int-long"] = ("INT", 42L, "OK:int:42"),
                ["int-int"] = ("INT", 7, "OK:int:7"),
                ["int-long-overflow"] = ("INT", 2147483648L, "ERR:"),
                ["bigint-long-max"] = ("BIGINT", long.MaxValue, "OK:bigint:9223372036854775807"),
                ["bigint-long-min"] = ("BIGINT", long.MinValue, "OK:bigint:-9223372036854775808"),
                ["int-string-integral"] = ("INT", "123", "OK:int:123"),
                ["int-string-invalid"] = ("INT", "abc", "ERR:"),
                ["int-double-integral"] = ("INT", 3.0d, "OK:int:3"),
                ["int-double-fractional"] = ("INT", 3.5d, "ERR:"),
                // Fractional and exact decimals.
                ["decimal18_2-exact"] = ("DECIMAL(18,2)", 123.45m, "OK:decimal:123.45"),
                ["decimal18_2-negative"] = ("DECIMAL(18,2)", -0.01m, "OK:decimal:-0.01"),
                ["decimal18_2-from-scale18"] = ("DECIMAL(18,2)", 1.000000000000000000m, "OK:decimal:1.00"),
                // Excess fractional scale into a narrower DECIMAL: existing provider behaviour (rounds half away from zero).
                ["decimal18_2-excess-scale"] = ("DECIMAL(18,2)", 123.456m, "OK:decimal:123.46"),
                ["decimal18_2-excess-scale-negative"] = ("DECIMAL(18,2)", -123.455m, "OK:decimal:-123.46"),
                ["decimal18_2-precision-overflow"] = ("DECIMAL(18,2)", 10000000000000000m, "ERR:"),
                ["decimal38_18-exact"] = ("DECIMAL(38,18)", 1234567890.123456789012345678m, "OK:decimal:1234567890.123456789012345678"),
                ["decimal38_18-integral"] = ("DECIMAL(38,18)", 42m, "OK:decimal:42.000000000000000000"),
                ["numeric10_0-integral-scale"] = ("NUMERIC(10,0)", 5.00m, "OK:decimal:5"),
                ["decimal18_2-long"] = ("DECIMAL(18,2)", 12L, "OK:decimal:12.00"),
                ["float-double"] = ("FLOAT", 1.5d, "OK:float:1.5"),
                ["float-decimal"] = ("FLOAT", 2.50m, "OK:float:2.5"),
                ["money-decimal"] = ("MONEY", 12.3400m, "OK:money:12.3400"),
                // Strings.
                ["varchar-string"] = ("VARCHAR(10)", "hello", "OK:varchar:hello"),
                ["nvarchar-unicode"] = ("NVARCHAR(20)", "héllo ✓", "OK:nvarchar:héllo ✓"),
                ["varchar-too-long"] = ("VARCHAR(10)", "abcdefghijk", "ERR:"),
                ["varchar-long"] = ("VARCHAR(10)", 5L, "OK:varchar:5"),
                ["varchar-decimal"] = ("VARCHAR(30)", 1.000m, "OK:varchar:" + 1.000m.ToString(CultureInfo.CurrentCulture)),
                ["varchar-decimal-fractional"] = ("VARCHAR(30)", 2.50m, "OK:varchar:" + 2.50m.ToString(CultureInfo.CurrentCulture)),
                ["nvarchar-double"] = ("NVARCHAR(30)", 1.25d, "OK:nvarchar:" + 1.25d.ToString(CultureInfo.CurrentCulture)),
                ["varchar-bool"] = ("VARCHAR(10)", true, "OK:varchar:True"),
                ["varchar-guid"] = ("VARCHAR(36)", Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff"), "OK:varchar:6f9619ff-8b86-d011-b42d-00c04fc964ff"),
                ["varchar-datetime"] = ("VARCHAR(40)", Instant, "OK:varchar:" + Instant.ToString(CultureInfo.CurrentCulture)),
                ["varchar-dateonly"] = ("VARCHAR(10)", new DateOnly(2023, 1, 2), "OK:varchar:2023-01-02"),
                // Binary.
                ["varbinary-bytes"] = ("VARBINARY(16)", new byte[] { 0x00, 0x01, 0x7F, 0xFF }, "OK:varbinary:00017FFF"),
                ["binary4-bytes"] = ("BINARY(4)", new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, "OK:binary:DEADBEEF"),
                ["varbinary-readonlymemory"] = ("VARBINARY(16)", new ReadOnlyMemory<byte>(new byte[] { 0x0A, 0x0B }), "OK:varbinary:0A0B"),
                ["varbinary-empty"] = ("VARBINARY(16)", Array.Empty<byte>(), "OK:varbinary:"),
                // Guid.
                ["uniqueidentifier-guid"] = ("UNIQUEIDENTIFIER", Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff"), "OK:uniqueidentifier:6f9619ff-8b86-d011-b42d-00c04fc964ff"),
                // A Guid in text form is not converted client-side by SqlBulkCopy: existing behaviour, out of scope.
                ["uniqueidentifier-string"] = ("UNIQUEIDENTIFIER", "6f9619ff-8b86-d011-b42d-00c04fc964ff", "ERR:"),
                // Date and time.
                ["datetime-datetime"] = ("DATETIME", Instant, "OK:datetime:2023-01-02T13:45:30.0000000"),
                ["datetime-string"] = ("DATETIME", "2023-01-02 13:45:30", "OK:datetime:2023-01-02T13:45:30.0000000"),
                ["datetime2-ticks"] = ("DATETIME2(7)", InstantWithTicks, "OK:datetime2:2023-01-02T13:45:30.1234567"),
                ["date-dateonly"] = ("DATE", new DateOnly(2023, 1, 2), "OK:date:2023-01-02T00:00:00.0000000"),
                ["date-datetime-midnight"] = ("DATE", new DateTime(2023, 1, 2), "OK:date:2023-01-02T00:00:00.0000000"),
                ["time-timeonly"] = ("TIME(7)", new TimeOnly(13, 45, 30, 500), "OK:time:13:45:30.5000000"),
                ["time-timespan"] = ("TIME(7)", new TimeSpan(0, 13, 45, 30, 500), "OK:time:13:45:30.5000000"),
                ["datetimeoffset-value"] = ("DATETIMEOFFSET(7)", new DateTimeOffset(InstantWithTicks, TimeSpan.FromHours(-6)), "OK:datetimeoffset:2023-01-02T13:45:30.1234567-06:00"),
                // Boolean.
                ["bit-true"] = ("BIT", true, "OK:bit:True"),
                ["bit-false"] = ("BIT", false, "OK:bit:False"),
                ["bit-long-one"] = ("BIT", 1L, "OK:bit:True"),
                // NULL and nullability.
                ["int-null"] = ("INT NULL", null, "OK:int:NULL"),
                ["int-notnull-null"] = ("INT NOT NULL", null, "ERR:"),
                ["varchar-null"] = ("VARCHAR(10) NULL", null, "OK:varchar:NULL"),
            };

        public static IEnumerable<object[]> CaseIds() => Cases.Keys.Select(k => new object[] { k });

        [Theory]
        [MemberData(nameof(CaseIds))]
        public async Task StoredValueAndTypeMatchTheContract(string caseId)
        {
            var (sql, value, expected) = Cases[caseId];
            var actual = await WriteAndReadBackAsync(_fixture.ConnectionString, sql, value);
            Assert.True(Matches(expected, actual), $"{caseId}: expected {expected}, actual {actual}");
        }

        /// <summary>
        /// Exact-content form of <c>MixedSourceIntegrationTests.TestJsonToParquetToMsSql</c> (which checks only the row
        /// count): JSON integer ids → Parquet (DECIMAL(38,18)) → SQL Server INT, read back with SqlClient.
        /// </summary>
        [Fact]
        public async Task JsonToParquetToMsSqlImportsExactRows()
        {
            var dir = Path.Combine(Path.GetTempPath(), "etlsql-pkg3a-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var jsonPath = Path.Combine(dir, "users.json");
            var parquetPath = Path.Combine(dir, "users.parquet");
            var table = "MixedUsers_" + Guid.NewGuid().ToString("N");
            var origin = new DateTime(2026, 1, 1, 8, 30, 15);
            var expected = Enumerable.Range(1, 1000)
                .Select(i => (Id: i, Name: $"User {i}", JoinDate: origin.AddDays(-i)))
                .ToList();
            await File.WriteAllTextAsync(jsonPath, "[" + string.Join(",", expected.Select(u =>
                $"{{\"Id\":{u.Id},\"Name\":\"{u.Name}\",\"JoinDate\":\"{u.JoinDate:yyyy-MM-dd HH:mm:ss}\"}}")) + "]");
            try
            {
                await RunScriptAsync($@"
                    CREATE CONNECTION json_src AS JSON('{jsonPath.Replace("\\", "/")}');
                    CREATE CONNECTION parq_dest AS PARQUET('{parquetPath.Replace("\\", "/")}');
                    INSERT INTO parq_dest SELECT * FROM json_src;
                    CREATE CONNECTION db AS MSSQL('{_fixture.ConnectionString}');
                    EXECUTE db BEGIN
                        CREATE TABLE {table} (Id INT, Name VARCHAR(100), JoinDate DATETIME);
                    END;
                    INSERT INTO db.{table} SELECT * FROM parq_dest;");

                Assert.Equal(new[] { "Id:int", "Name:varchar", "JoinDate:datetime" }, await ColumnTypesAsync(_fixture.ConnectionString, table));
                var actual = new List<(int, string, DateTime)>();
                await using (var conn = new SqlConnection(_fixture.ConnectionString))
                {
                    await conn.OpenAsync();
                    await using var cmd = new SqlCommand($"SELECT Id, Name, JoinDate FROM dbo.{table} ORDER BY Id;", conn);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync()) actual.Add((reader.GetInt32(0), reader.GetString(1), reader.GetDateTime(2)));
                }
                Assert.Equal(expected.Select(e => (e.Id, e.Name, e.JoinDate)).ToList(), actual);
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
                await ExecAsync(_fixture.ConnectionString, $"DROP TABLE IF EXISTS dbo.{table};");
            }
        }

        /// <summary>
        /// The same defect without Parquet: a SQL Server DECIMAL(38,18) source column (read as scale-18 decimals) copied
        /// across connections into SQL Server INT/BIGINT/DECIMAL destination columns.
        /// </summary>
        [Fact]
        public async Task ScaledDecimalsFromANonParquetSourceLoadIntoIntegerColumns()
        {
            var sourceDb = "Pkg3aSrc_" + Guid.NewGuid().ToString("N");
            var table = "ScaledDest_" + Guid.NewGuid().ToString("N");
            await ExecAsync(_fixture.ConnectionString, $"CREATE DATABASE {sourceDb};");
            var sourceCs = new SqlConnectionStringBuilder(_fixture.ConnectionString) { InitialCatalog = sourceDb }.ConnectionString;
            try
            {
                await ExecAsync(sourceCs, @"
                    CREATE TABLE dbo.Src (Id DECIMAL(38,18) NOT NULL, Big DECIMAL(38,18) NULL, Amount DECIMAL(38,18) NULL);
                    INSERT INTO dbo.Src VALUES
                        (1, 9223372036854775807, 123.45),
                        (-5, -9223372036854775808, -0.01),
                        (0, NULL, NULL),
                        (2147483647, 0, 1),
                        (-2147483648, 42, 99999999.99);");
                await ExecAsync(_fixture.ConnectionString, $"CREATE TABLE dbo.{table} (Id INT NOT NULL, Big BIGINT NULL, Amount DECIMAL(18,2) NULL);");

                await RunScriptAsync($@"
                    CREATE CONNECTION src AS MSSQL('{sourceCs}');
                    CREATE CONNECTION dst AS MSSQL('{_fixture.ConnectionString}');
                    INSERT INTO dst.{table} SELECT * FROM src.Src;");

                Assert.Equal(new[] { "Id:int", "Big:bigint", "Amount:decimal" }, await ColumnTypesAsync(_fixture.ConnectionString, table));
                var actual = new List<string>();
                await using (var conn = new SqlConnection(_fixture.ConnectionString))
                {
                    await conn.OpenAsync();
                    await using var cmd = new SqlCommand($"SELECT Id, Big, Amount FROM dbo.{table} ORDER BY Id;", conn);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                        actual.Add($"{reader.GetInt32(0)}|{Canonical(reader.IsDBNull(1) ? null : reader.GetInt64(1))}|{Canonical(reader.IsDBNull(2) ? null : reader.GetDecimal(2))}");
                }
                Assert.Equal(new[]
                {
                    "-2147483648|42|99999999.99",
                    "-5|-9223372036854775808|-0.01",
                    "0|NULL|NULL",
                    "1|9223372036854775807|123.45",
                    "2147483647|0|1.00",
                }, actual);
            }
            finally
            {
                await ExecAsync(_fixture.ConnectionString, $"DROP TABLE IF EXISTS dbo.{table};");
                SqlConnection.ClearAllPools();
                await ExecAsync(_fixture.ConnectionString, $"ALTER DATABASE {sourceDb} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {sourceDb};");
            }
        }

        /// <summary>Without a transaction, a batch that fails conversion leaves earlier batches committed.</summary>
        [Fact]
        public async Task FailedLaterBatchKeepsEarlierBatchesWithoutATransaction()
        {
            var table = await CreateIntTableAsync();
            try
            {
                await using var source = new SqlServerDataSource(SystemExecutionContext.Instance, _fixture.ConnectionString, $"dbo.{table}");
                var ex = await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(() =>
                    source.WriteBatches(Batches(new object?[] { 1L, 2L }, new object?[] { 3L, 4.5m }), append: true));
                Assert.Contains("SQL Server connector error", ex.Message);
                Assert.Equal(new[] { 1, 2 }, await ReadIdsAsync(table));
            }
            finally { await DropAsync(table); }
        }

        /// <summary>Inside a transaction, a failed write followed by ROLLBACK leaves no rows.</summary>
        [Fact]
        public async Task FailedWriteInsideATransactionRollsBackEveryBatch()
        {
            var table = await CreateIntTableAsync();
            try
            {
                await using (var source = new SqlServerDataSource(SystemExecutionContext.Instance, _fixture.ConnectionString, $"dbo.{table}"))
                {
                    await source.BeginTransactionAsync();
                    await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(() =>
                        source.WriteBatches(Batches(new object?[] { 1L, 2L }, new object?[] { 3L, 4.5m }), append: true));
                    await source.RollbackAsync();
                }
                Assert.Empty(await ReadIdsAsync(table));
            }
            finally { await DropAsync(table); }
        }

        /// <summary>Committed transactional writes persist; append:false truncates before loading.</summary>
        [Fact]
        public async Task CommittedWritesPersistAndOverwriteModeTruncatesFirst()
        {
            var table = await CreateIntTableAsync();
            try
            {
                await ExecAsync(_fixture.ConnectionString, $"INSERT INTO dbo.{table} VALUES (99);");
                await using (var source = new SqlServerDataSource(SystemExecutionContext.Instance, _fixture.ConnectionString, $"dbo.{table}"))
                {
                    await source.BeginTransactionAsync();
                    await source.WriteBatches(Batches(new object?[] { 5L, 6L }, new object?[] { 7L }), append: false);
                    await source.CommitAsync();
                }
                Assert.Equal(new[] { 5, 6, 7 }, await ReadIdsAsync(table));
            }
            finally { await DropAsync(table); }
        }

        /// <summary>A missing destination table is reported as a connector error and creates nothing.</summary>
        [Fact]
        public async Task MissingDestinationTableIsAConnectorError()
        {
            var table = "Missing_" + Guid.NewGuid().ToString("N");
            await using var source = new SqlServerDataSource(SystemExecutionContext.Instance, _fixture.ConnectionString, $"dbo.{table}");
            var ex = await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(() =>
                source.WriteBatches(Batches(new object?[] { 1L }), append: true));
            Assert.Contains("SQL Server connector error", ex.Message);
            Assert.Empty(await ColumnTypesAsync(_fixture.ConnectionString, table));
        }

        /// <summary>Plain, schema-qualified and bracketed destination names all resolve the destination column type.</summary>
        [Theory]
        [InlineData("{0}")]
        [InlineData("dbo.{0}")]
        [InlineData("[dbo].[{0}]")]
        public async Task DestinationNameFormsResolveTheColumnType(string nameFormat)
        {
            var table = await CreateIntTableAsync();
            try
            {
                await using var source = new SqlServerDataSource(
                    SystemExecutionContext.Instance, _fixture.ConnectionString, string.Format(CultureInfo.InvariantCulture, nameFormat, table));
                await source.WriteBatches(Batches(new object?[] { 1.000000000000000000m, -5.00m }), append: true);
                Assert.Equal(new[] { -5, 1 }, await ReadIdsAsync(table));
            }
            finally { await DropAsync(table); }
        }

        /// <summary>A session temp table created inside the transaction resolves through tempdb.</summary>
        [Fact]
        public async Task TempTableDestinationInsideATransactionResolvesTheColumnType()
        {
            await using var source = new SqlServerDataSource(SystemExecutionContext.Instance, _fixture.ConnectionString, "#pkg3a_temp");
            await source.BeginTransactionAsync();
            await foreach (var _ in source.ExecuteRawSql("CREATE TABLE #pkg3a_temp (v INT NOT NULL);")) { }
            await source.WriteBatches(Batches(new object?[] { 7.000m, 0.0m }), append: true);
            var values = new List<int>();
            await foreach (var batch in source.ExecuteRawSql("SELECT v FROM #pkg3a_temp ORDER BY v;"))
                values.AddRange(batch.Rows.Select(r => Convert.ToInt32(r["v"], CultureInfo.InvariantCulture)));
            await source.RollbackAsync();
            Assert.Equal(new[] { 0, 7 }, values);
        }

        /// <summary>
        /// A same-instance destination in another database is described from that database's catalog (Package 3B;
        /// Package 3A limited the lookup to the current catalog and this test then expected the text-staging failure),
        /// so a scaled decimal loads into its INT column from either connection.
        /// </summary>
        [Fact]
        public async Task CrossDatabaseDestinationResolvesTheColumnType()
        {
            var otherDb = "Pkg3aOther_" + Guid.NewGuid().ToString("N");
            await ExecAsync(_fixture.ConnectionString, $"CREATE DATABASE {otherDb};");
            var otherCs = new SqlConnectionStringBuilder(_fixture.ConnectionString) { InitialCatalog = otherDb }.ConnectionString;
            try
            {
                await ExecAsync(otherCs, "CREATE TABLE dbo.T (v INT NULL);");
                await using (var source = new SqlServerDataSource(SystemExecutionContext.Instance, _fixture.ConnectionString, $"{otherDb}.dbo.T"))
                {
                    await source.WriteBatches(Batches(new object?[] { 5L }), append: true);
                    await source.WriteBatches(Batches(new object?[] { 1.00m }), append: true);
                }
                await using (var local = new SqlServerDataSource(SystemExecutionContext.Instance, otherCs, $"{otherDb}.dbo.T"))
                {
                    await local.WriteBatches(Batches(new object?[] { 6.00m }), append: true);
                }
                var values = new List<int>();
                await using var conn = new SqlConnection(otherCs);
                await conn.OpenAsync();
                await using var cmd = new SqlCommand("SELECT v FROM dbo.T ORDER BY v;", conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync()) values.Add(reader.GetInt32(0));
                Assert.Equal(new[] { 1, 5, 6 }, values);
            }
            finally
            {
                SqlConnection.ClearAllPools();
                await ExecAsync(_fixture.ConnectionString, $"ALTER DATABASE {otherDb} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {otherDb};");
            }
        }

        private async Task<string> CreateIntTableAsync()
        {
            var table = "BulkModes_" + Guid.NewGuid().ToString("N");
            await ExecAsync(_fixture.ConnectionString, $"CREATE TABLE dbo.{table} (v INT NULL);");
            return table;
        }

        private Task DropAsync(string table) => ExecAsync(_fixture.ConnectionString, $"DROP TABLE IF EXISTS dbo.{table};");

        private async Task<int[]> ReadIdsAsync(string table)
        {
            var ids = new List<int>();
            await using var conn = new SqlConnection(_fixture.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand($"SELECT v FROM dbo.{table} ORDER BY v;", conn);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) ids.Add(reader.GetInt32(0));
            return ids.ToArray();
        }

        private static async IAsyncEnumerable<DataTable> Batches(params object?[][] batches)
        {
            foreach (var values in batches)
            {
                var batch = new DataTable();
                batch.SetColumns(new[] { "v" });
                foreach (var value in values)
                {
                    var row = batch.NewRow();
                    row["v"] = value;
                    await batch.AddRowAsync(row);
                }
                yield return batch;
            }
        }

        private static async Task RunScriptAsync(string script)
        {
            var eval = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            await eval.Evaluate(new Parser(new Lexer(script).Tokenize()).Parse());
        }

        private static async Task ExecAsync(string connectionString, string sql)
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        private static async Task<string[]> ColumnTypesAsync(string connectionString, string table)
        {
            var result = new List<string>();
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(
                "SELECT COLUMN_NAME, DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = @t ORDER BY ORDINAL_POSITION;", conn);
            cmd.Parameters.AddWithValue("@t", table);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) result.Add($"{reader.GetString(0)}:{reader.GetString(1)}");
            return result.ToArray();
        }

        internal static bool Matches(string expected, string actual) =>
            expected == "ERR:" ? actual.StartsWith("ERR:", StringComparison.Ordinal) : expected == actual;

        /// <summary>Creates a one-column table, bulk-writes one row through the connector, reads it back.</summary>
        internal static async Task<string> WriteAndReadBackAsync(string connectionString, string sqlType, object? value)
        {
            var table = "BulkFidelity_" + Guid.NewGuid().ToString("N");
            await using (var conn = new SqlConnection(connectionString))
            {
                await conn.OpenAsync();
                await using var create = new SqlCommand($"CREATE TABLE dbo.{table} (v {sqlType});", conn);
                await create.ExecuteNonQueryAsync();
            }

            try
            {
                var batch = new DataTable();
                batch.SetColumns(new[] { "v" });
                var row = batch.NewRow();
                row["v"] = value;
                await batch.AddRowAsync(row);
                try
                {
                    await using var source = new SqlServerDataSource(SystemExecutionContext.Instance, connectionString, $"dbo.{table}");
                    await source.WriteBatches(new[] { batch }.ToAsyncEnumerable(), append: true);
                }
                catch (Exception ex)
                {
                    return "ERR:" + ex.GetType().Name + ": " + ex.Message;
                }

                await using var read = new SqlConnection(connectionString);
                await read.OpenAsync();
                await using var select = new SqlCommand($"SELECT COUNT(*) FROM dbo.{table}; SELECT v FROM dbo.{table};", read);
                await using var reader = await select.ExecuteReaderAsync();
                await reader.ReadAsync();
                var count = reader.GetInt32(0);
                await reader.NextResultAsync();
                if (count != 1 || !await reader.ReadAsync()) return $"ROWS:{count}";
                var typeName = reader.GetDataTypeName(0);
                return $"OK:{typeName}:{Canonical(reader.IsDBNull(0) ? null : reader.GetValue(0))}";
            }
            finally
            {
                await using var conn = new SqlConnection(connectionString);
                await conn.OpenAsync();
                await using var drop = new SqlCommand($"DROP TABLE dbo.{table};", conn);
                await drop.ExecuteNonQueryAsync();
            }
        }

        internal static string Canonical(object? value) => value switch
        {
            null => "NULL",
            decimal d => d.ToString(CultureInfo.InvariantCulture),
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            byte[] b => Convert.ToHexString(b),
            DateTime dt => dt.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture),
            TimeSpan ts => ts.ToString("hh\\:mm\\:ss\\.fffffff", CultureInfo.InvariantCulture),
            Guid g => g.ToString("D"),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };
    }
}
