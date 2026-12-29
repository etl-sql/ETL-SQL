using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Snowflake;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Services;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Integration.Connectors
{
    [Collection("SNOWFLAKE_EMULATOR collection")]
    [Trait("Category", "Integration")]
    [Trait("Connector", "SNOWFLAKE")]
    [Trait("CertificationClass", "DockerRealIntegration")]
    public class SnowflakeEmulatorIntegrationTests
    {
        private readonly SnowflakeEmulatorFixture _snowflake;

        public SnowflakeEmulatorIntegrationTests(SnowflakeEmulatorFixture snowflake)
        {
            _snowflake = snowflake;
        }

        private static IExecutionContext MakeContext()
        {
            var security = new SecurityService(NullLogger.Instance);
            var ctx = new Mock<IExecutionContext>();
            ctx.Setup(c => c.SecurityService).Returns(security);
            ctx.Setup(c => c.Logger).Returns(NullLogger.Instance);
            return ctx.Object;
        }

        private string ConnectionString()
        {
            var connector = new SnowflakeConnector();
            return connector.BuildConnectionString(new Dictionary<string, string>
            {
                ["HOST"] = _snowflake.Host,
                ["ACCOUNT"] = "test",
                ["PORT"] = _snowflake.Port.ToString(),
                ["PROTOCOL"] = "http",
                ["USERNAME"] = "test",
                ["PASSWORD"] = "test"
            });
        }

        [Fact]
        public async Task ExecuteRawSql_SelectSnowflakeFunction_ReturnsRows()
        {
            var ds = new SnowflakeDataSource(MakeContext(), ConnectionString(), null, null);

            var batches = await ds.ExecuteRawSql("SELECT IFF(1 > 0, 'yes', 'no') AS verdict").ToListAsync();

            var row = Assert.Single(batches.SelectMany(b => b.Rows));
            Assert.Equal("yes", row["VERDICT"]?.ToString(), StringComparer.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task CreateTable_EmulatorDriverLimitation_WrapsProviderFailure()
        {
            var ds = new SnowflakeDataSource(MakeContext(), ConnectionString(), null, null);
            var tableName = $"ETLSQL_{Guid.NewGuid():N}".ToUpperInvariant();

            var ex = await Assert.ThrowsAsync<ExecutionException>(
                async () => await ds.ExecuteRawSql($"CREATE TABLE {tableName} (ID INT, NAME VARCHAR)").ToListAsync());

            Assert.Contains("Snowflake", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("password=test", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        private sealed class BindingFactAttribute : FactAttribute
        {
            public BindingFactAttribute()
            {
                if (!SnowflakeEmulatorFixture.UseBindingImage)
                    Skip = "Run scripts/Test-SnowflakeBindings.ps1 to build the 0.0.10 fixture.";
            }
        }

        [BindingFact]
        public async Task ExecuteRawSql_RoundTripsEachMarkerForm()
        {
            var ds = new SnowflakeDataSource(MakeContext(), ConnectionString(), null, null);
            foreach (var projection in new[] { "? AS A", "?1 AS A, ?1 AS B", "@p0 AS A" })
            {
                var batches = await ds.ExecuteRawSql($"SELECT {projection}", new object[] { "sentinel" }).ToListAsync();
                var batch = Assert.Single(batches);
                var row = Assert.Single(batch.Rows);
                Assert.Equal("sentinel", row["A"]?.ToString());
                if (projection.Contains(" AS B")) Assert.Equal("sentinel", row["B"]?.ToString());
            }
        }

        [BindingFact]
        public async Task WriteBatches_StoresBothValuesDespiteEmulatorResponseFailure()
        {
            var table = $"ETLSQL_{Guid.NewGuid():N}".ToUpperInvariant();
            var ds = new SnowflakeDataSource(MakeContext(), ConnectionString(), table, null);
            // The emulator applies DDL and DML before the driver rejects the result metadata.
            await Assert.ThrowsAsync<ExecutionException>(async () =>
                await ds.ExecuteRawSql($"CREATE TABLE {table} (ID VARCHAR, NAME VARCHAR)").ToListAsync());

            // A control row avoids the emulator's empty-result limitation.
            var query = $"SELECT ID, NAME FROM {table} UNION ALL SELECT 'control', 'control'";
            var before = await ds.ExecuteRawSql(query).ToListAsync();
            Assert.Equal("control", Assert.Single(before.SelectMany(b => b.Rows))["ID"]?.ToString());

            var batches = ds.ExecuteRawSql("SELECT 'first' AS ID, 'sentinel' AS NAME");
            var failure = await Assert.ThrowsAsync<ExecutionException>(() => ds.WriteBatches(batches, append: true));
            Assert.Contains("Snowflake", failure.Message);

            var result = await ds.ExecuteRawSql(query).ToListAsync();
            var inserted = Assert.Single(result.SelectMany(b => b.Rows), r => r["ID"]?.ToString() != "control");
            Assert.Equal("first", inserted["ID"]?.ToString());
            Assert.Equal("sentinel", inserted["NAME"]?.ToString());
        }

        /// <summary>#260: a replacement is refused and the rows stay; the TRUNCATE that the error recommends works.</summary>
        [BindingFact]
        public async Task ARefusedReplacementKeepsTheRows_AndTruncateRemovesThem()
        {
            var table = $"ETLSQL_{Guid.NewGuid():N}".ToUpperInvariant();
            var ds = new SnowflakeDataSource(MakeContext(), ConnectionString(), table, null);
            // The emulator applies DDL and DML before the driver rejects the result metadata.
            await Assert.ThrowsAsync<ExecutionException>(async () =>
                await ds.ExecuteRawSql($"CREATE TABLE {table} (ID VARCHAR)").ToListAsync());
            await Assert.ThrowsAsync<ExecutionException>(async () =>
                await ds.ExecuteRawSql($"INSERT INTO {table} (ID) VALUES ('1'), ('2')").ToListAsync());

            var refused = await Assert.ThrowsAsync<ExecutionException>(() =>
                ds.WriteBatches(ds.ExecuteRawSql("SELECT '3' AS ID"), append: false));

            Assert.Contains("[REPLACE_UNSAFE]", refused.Message);
            Assert.Equal("2", await CountAsync());
            var truncated = await Record.ExceptionAsync(() => ds.TruncateAsync());
            Assert.DoesNotContain("not supported", $"{truncated?.Message}");
            Assert.Equal("0", await CountAsync());

            async Task<string> CountAsync() => $"{Assert.Single((await ds.ExecuteRawSql(
                $"SELECT CAST(COUNT(*) AS VARCHAR) AS N FROM {table}").ToListAsync()).SelectMany(b => b.Rows))["N"]}";
        }

        [Fact]
        public async Task InvalidSql_WrapsAsExecutionException()
        {
            var ds = new SnowflakeDataSource(MakeContext(), ConnectionString(), null, null);

            var ex = await Assert.ThrowsAsync<ExecutionException>(
                async () => await ds.ExecuteRawSql("SELECT * FROM").ToListAsync());

            Assert.Contains("Snowflake", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("password=test", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }
}
