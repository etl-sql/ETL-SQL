using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Quality;
using ETL_SQL.Orchestrator.Storage;
using Xunit;

namespace ETL_SQL.Tests.Orchestration
{
    /// <summary>
    /// Per-run data-quality outcomes (rows quarantined/warned + the compact per-rule failure
    /// payload) round-trip through the job-history store. The columns are additive migrations, so
    /// they must also read back correctly on a store created before they existed.
    /// </summary>
    public class DataQualityMetricsPersistenceTests : IDisposable
    {
        private readonly string _dbPath = Path.Combine(
            Path.GetTempPath(), $"test_dq_metrics_{Guid.NewGuid():N}.db");

        public void Dispose()
        {
            try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
        }

        [Fact]
        public async Task DataQualityOutcomes_RoundTripThroughJobHistory()
        {
            var store = new SQLiteJobHistoryStore(_dbPath);
            await store.InitializeAsync();

            var historyId = await store.LogJobStartAsync("import_users");
            await store.LogJobEndAsync(
                historyId, "SUCCESS",
                rowsProcessed: 1000,
                rowsQuarantined: 12,
                rowsWarned: 5,
                dataQualityFailures: "Email:MATCHES ^x$=12;Age:>= 0=5",
                rowsValidated: 250);

            var entry = Assert.Single(await store.GetHistoryAsync("import_users"));
            Assert.Equal(1000, entry.RowsProcessed);
            Assert.Equal(12, entry.RowsQuarantined);
            Assert.Equal(5, entry.RowsWarned);
            Assert.Equal("Email:MATCHES ^x$=12;Age:>= 0=5", entry.DataQualityFailures);
            Assert.Equal(250, entry.RowsValidated);

            var baseline = Assert.Single(await new JobHistoryMetricsProvider(store)
                .GetRecentRunMetricsAsync(null, "import_users", limit: 5));
            Assert.Equal(250, baseline.RowsValidated);
        }

        [Fact]
        public async Task ValidatedRows_SurviveAnImport()
        {
            var store = new SQLiteJobHistoryStore(_dbPath);
            await store.InitializeAsync();
            var start = new DateTime(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc);
            await store.ImportJobHistoryAsync(new JobHistoryEntry(
                0, "imported", start, start.AddMinutes(1), "SUCCESS", null, RowsProcessed: 40, RowsValidated: 4));

            Assert.Equal(4, Assert.Single(await store.GetHistoryForNameAsync(null, "imported", 5)).RowsValidated);
        }

        [Fact]
        public async Task StoreWithoutTheValidatedColumn_GainsIt_AndOldRunsReadAsUnknown()
        {
            var store = new SQLiteJobHistoryStore(_dbPath);
            await store.InitializeAsync();
            await store.LogJobEndAsync(await store.LogJobStartAsync("legacy_job"), "SUCCESS", rowsProcessed: 7);
            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath}"))
            {
                await connection.OpenAsync();
                using var drop = connection.CreateCommand();
                drop.CommandText = "ALTER TABLE job_history DROP COLUMN rows_validated;";
                await drop.ExecuteNonQueryAsync();
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            var reopened = new SQLiteJobHistoryStore(_dbPath);
            await reopened.InitializeAsync();
            Assert.Null(Assert.Single(await reopened.GetHistoryAsync("legacy_job")).RowsValidated);

            await reopened.LogJobEndAsync(await reopened.LogJobStartAsync("new_job"), "SUCCESS", rowsValidated: 3);
            Assert.Equal(3, Assert.Single(await reopened.GetHistoryAsync("new_job")).RowsValidated);
        }

        [Fact]
        public async Task RunsWithoutDataQualityRules_PersistZeroesAndNullPayload()
        {
            var store = new SQLiteJobHistoryStore(_dbPath);
            await store.InitializeAsync();

            var historyId = await store.LogJobStartAsync("plain_job");
            await store.LogJobEndAsync(historyId, "SUCCESS", rowsProcessed: 42);

            var entry = Assert.Single(await store.GetHistoryAsync("plain_job"));
            Assert.Equal(0, entry.RowsQuarantined);
            Assert.Equal(0, entry.RowsWarned);
            Assert.Null(entry.DataQualityFailures);
            Assert.Null(entry.RowsValidated);
        }

        [Fact]
        public async Task StructuredFailuresAndFreshness_RoundTripWithoutSamples()
        {
            var store = new SQLiteJobHistoryStore(_dbPath);
            await store.InitializeAsync();
            var historyId = await store.LogJobStartAsync("quality_job");
            await store.LogJobEndAsync(historyId, "FAILED", "SECRET:api_key was rejected",
                rowsProcessed: 20, rowsQuarantined: 2, rowsWarned: 3);
            await store.SaveJobColumnMetricsAsync(historyId,
            [
                new DataQualityColumnMetric("warehouse.customers", "updated_at", 20, 0,
                    new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero))
            ]);
            await store.SaveJobDataQualityFailuresAsync(historyId,
            [
                new DataQualityRuleFailureMetric("warehouse.customers", "email", "MATCHES ^.+@.+$", "WARN", 3, "data@example.test"),
                new DataQualityRuleFailureMetric("warehouse.customers", "id", "NOT NULL", "QUARANTINE", 2)
            ]);

            var failures = await store.GetDataQualityFailuresAsync();
            Assert.Equal(2, failures.Count);
            Assert.All(failures, f => Assert.Equal(historyId, f.RunId));
            Assert.Contains(failures, f => f.TargetTable == "warehouse.customers" && f.Action == "WARN" && f.FailureCount == 3);

            var status = Assert.Single(await store.GetDataQualityStatusesAsync());
            Assert.Equal(historyId.ToString(), status.RunId);
            Assert.Equal(2, status.FailedRuleCount);
            Assert.Equal("OBSERVED", status.FreshnessState);
            Assert.Equal("2026-07-01T12:00:00.0000000+00:00", status.FreshestValueUtc?.ToString("O"));
            Assert.DoesNotContain("api_key", status.ErrorSummary ?? "", StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task PreExistingStore_IsMigratedAdditively_AndKeepsItsRows()
        {
            // Simulate a store created before the DQ columns existed: write a row, drop the
            // columns, then re-open. The rolling-expand contract is that the older row survives
            // and reads back with defaults.
            var store = new SQLiteJobHistoryStore(_dbPath);
            await store.InitializeAsync();
            var historyId = await store.LogJobStartAsync("legacy_job");
            await store.LogJobEndAsync(historyId, "SUCCESS", rowsProcessed: 7);

            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath}"))
            {
                await connection.OpenAsync();
                foreach (var column in new[] { "rows_quarantined", "rows_warned", "data_quality_failures" })
                {
                    using var drop = connection.CreateCommand();
                    drop.CommandText = $"ALTER TABLE job_history DROP COLUMN {column};";
                    await drop.ExecuteNonQueryAsync();
                }
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            var reopened = new SQLiteJobHistoryStore(_dbPath);
            await reopened.InitializeAsync();

            var entry = Assert.Single(await reopened.GetHistoryAsync("legacy_job"));
            Assert.Equal(7, entry.RowsProcessed);   // pre-existing data intact
            Assert.Equal(0, entry.RowsQuarantined); // new columns default cleanly
            Assert.Null(entry.DataQualityFailures);
        }

        [Fact]
        public void HistoryPayload_CarriesCountsOnly_NeverSampleValues()
        {
            var report = new DataQualityReport();
            report.RecordFailure("Email", "MATCHES ^ok$", FailAction.Warn, "leaked@example.com", isPii: false);
            report.RecordFailure("Email", "MATCHES ^ok$", FailAction.Warn, "another@example.com", isPii: false);
            report.RecordFailure("Age", ">= 0", FailAction.Quarantine, -5m, isPii: false);

            var payload = report.ToHistoryPayload();

            Assert.Equal("Age:>= 0=1;Email:MATCHES ^ok$=2", payload);
            Assert.DoesNotContain("@example.com", payload);
            Assert.DoesNotContain("-5", payload);
        }

        [Fact]
        public void Report_TalliesRowsAndCapsSamples()
        {
            var report = new DataQualityReport { MaxSamplesPerRule = 3 };
            for (int i = 0; i < 10; i++)
            {
                report.RecordRowValidated();
                report.RecordFailure("Id", "NOT NULL", FailAction.Quarantine, i, isPii: false);
                report.RecordRowQuarantined();
            }

            Assert.Equal(10, report.RowsValidated);
            Assert.Equal(10, report.RowsQuarantined);
            Assert.Equal(10, report.TotalFailures);
            var failure = Assert.Single(report.Failures);
            Assert.Equal(10, failure.Count);          // count stays exact
            Assert.Equal(3, failure.Samples.Count);   // samples are capped
        }

        [Fact]
        public void PiiFailures_AreMaskedAtCaptureTime()
        {
            var report = new DataQualityReport();
            report.RecordFailure("Ssn", "MATCHES ^ok$", FailAction.Warn, "123-45-6789", isPii: true);

            var failure = Assert.Single(report.Failures);
            Assert.Equal(DataQualityReport.PiiMask, failure.Samples.Single());
            Assert.DoesNotContain("123-45-6789", failure.ToMessage());
        }
    }
}
