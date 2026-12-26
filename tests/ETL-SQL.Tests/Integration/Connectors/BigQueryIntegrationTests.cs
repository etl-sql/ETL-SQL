using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.BigQuery;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Services;
using Xunit;

namespace ETL_SQL.Tests.Integration.Connectors
{
    /// <summary>
    /// T1 smoke test against the goccy/bigquery-emulator Docker container.
    /// Requires Docker — run with: dotnet test --filter "Category=Integration"
    /// The fixture sets BIGQUERY_EMULATOR_HOST so BigQueryClientBuilder routes there.
    /// </summary>
    [Collection("BigQuery collection")]
    [Trait("Category", "Integration")]
    [Trait("Connector", "BIGQUERY")]
    [Trait("CertificationClass", "DockerRealIntegration")]
    public class BigQueryIntegrationTests
    {
        private static SystemExecutionContext Ctx => SystemExecutionContext.Instance;

        private BigQueryDataSource MakeDs(string? table = null) =>
            new BigQueryDataSource(Ctx,
                $"project={BigQueryFixture.TestProject};dataset={BigQueryFixture.TestDataset};",
                table,
                new Dictionary<string, string>
                {
                    ["PROJECT_ID"] = BigQueryFixture.TestProject,
                    ["DATASET"] = BigQueryFixture.TestDataset,
                });

        // ── T1 — Smoke test ───────────────────────────────────────────────────────

        [Fact]
        public async Task Smoke_GetVersion_ReturnsProjectInfo()
        {
            var ds = MakeDs();
            var version = await ds.GetVersionAsync();
            Assert.Contains(BigQueryFixture.TestProject, version, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task Smoke_ExecuteRawSql_SelectLiteral_ReturnsRow()
        {
            var ds = MakeDs();
            var batches = await ds.ExecuteRawSql("SELECT 1 AS value, 'hello' AS label").ToListAsync();
            Assert.NotEmpty(batches);
            var rows = batches.SelectMany(b => b.Rows).ToList();
            var row = Assert.Single(rows);
            Assert.Equal(1m, Convert.ToDecimal(row["value"]));
            Assert.Equal("hello", row["label"]?.ToString());
        }

        [Fact]
        public async Task ExecuteRawSql_BindsEachMarkerForm()
        {
            // EX11: ?, a reused ?1 and @p0 bind natively; a ? in a string is text.
            var ds = MakeDs();

            var batches = await ds.ExecuteRawSql(
                "SELECT ? AS a, ?1 AS a_again, @p1 AS b, '?' AS q",
                new object?[] { 7L, "x" }).ToListAsync();

            var row = Assert.Single(batches.SelectMany(b => b.Rows));
            Assert.Equal(7m, Convert.ToDecimal(row["a"]));
            Assert.Equal(7m, Convert.ToDecimal(row["a_again"]));
            Assert.Equal("x", row["b"]?.ToString());
            Assert.Equal("?", row["q"]?.ToString());
        }

        /// <summary>#260: a replacement is refused and the rows stay; the TRUNCATE that the error recommends works.</summary>
        [Fact]
        public async Task ARefusedReplacementKeepsTheRows_AndTruncateRemovesThem()
        {
            var name = $"etlsql_{Guid.NewGuid():N}";
            var ds = MakeDs(name);
            await ds.ExecuteRawSql($"CREATE TABLE `{BigQueryFixture.TestDataset}.{name}` (id INT64)").ToListAsync();
            await ds.ExecuteRawSql($"INSERT INTO `{BigQueryFixture.TestDataset}.{name}` (id) VALUES (1), (2)").ToListAsync();

            var error = await Assert.ThrowsAsync<ExecutionException>(() =>
                ds.WriteBatches(ds.ExecuteRawSql("SELECT 3 AS id"), append: false));

            Assert.Contains("[REPLACE_UNSAFE]", error.Message);
            Assert.Equal(2, await CountAsync());
            await ds.TruncateAsync();
            Assert.Equal(0, await CountAsync());

            async Task<int> CountAsync() => Convert.ToInt32(Assert.Single((await ds.ExecuteRawSql(
                $"SELECT COUNT(*) AS n FROM `{BigQueryFixture.TestDataset}.{name}`").ToListAsync()).SelectMany(b => b.Rows))["n"]);
        }

        [Fact]
        public async Task Smoke_GetTables_DoesNotThrow()
        {
            var ds = MakeDs();
            var tables = await ds.GetTablesAsync();
            Assert.NotNull(tables);
        }
    }
}
