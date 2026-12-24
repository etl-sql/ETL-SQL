using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Engine.Spill;
using Xunit;

namespace ETL_SQL.SqlLogicTests
{
    [Trait("Category", "SLT")]
    public class SltTests
    {
        [SltFact]
        public async Task RunAllSltTests()
        {
            var testFiles = GetTestFiles()
                .Select(f => (string)f[0])
                .ToList();

            // The lane opted in (ETL_SQL_RUN_SLT=1); a missing corpus or a file filter that matches
            // nothing must fail, not pass having run zero files.
            Assert.True(testFiles.Count > 0,
                "No SLT files found: tests/slt_data is missing or ETL_SQL_SLT_FILE="
                + $"'{Environment.GetEnvironmentVariable("ETL_SQL_SLT_FILE")}' matched nothing.");

            var failures = new System.Collections.Concurrent.ConcurrentBag<(string FilePath, Exception Exception)>();

            var failLog = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "slt_failure_debug.log");
            if (File.Exists(failLog))
            {
                try
                {
                    File.Delete(failLog);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.WriteLine($"Could not delete the previous failure log {failLog}: {ex.Message}");
                }
            }

            object fileLock = new object();
            int count = 0;
            SltRunner.ResetSpillCoverage();
            using var observation = new SpillObservation();

            await Parallel.ForEachAsync(testFiles, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (filePath, ct) =>
            {
                int currentCount;
                lock (fileLock)
                {
                    count++;
                    currentCount = count;
                }
                Console.WriteLine($"Running file {currentCount}/{testFiles.Count}: {Path.GetFileName(filePath)}");

                try
                {
                    using var runner = new SltRunner();
                    runner.CurrentFile = filePath;
                    var records = SltParser.ParseFile(filePath);

                    foreach (var record in records)
                    {
                        if (record.Type == SltRecordType.Halt && record.AppliesTo(SltRunner.OurEngineName))
                        {
                            break;
                        }

                        await runner.RunTestAsync(record);
                    }
                }
                catch (Exception ex)
                {
                    failures.Add((filePath, ex));
                    var relativePath = Path.GetRelativePath(Directory.GetCurrentDirectory(), filePath);

                    lock (fileLock)
                    {
                        try
                        {
                            var sb = new System.Text.StringBuilder();
                            sb.AppendLine($"=======================================================");
                            sb.AppendLine($"FAILED TEST FILE: {relativePath}");
                            sb.AppendLine($"Error: {ex.Message}");
                            sb.AppendLine($"=======================================================");
                            File.AppendAllText(failLog, sb.ToString());
                        }
                        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException)
                        {
                            Console.WriteLine($"Could not write the failure log {failLog}: {logError.Message}");
                        }
                    }
                }
            });

            var spillCoverage = ReportSpillCoverage(observation);
            Console.WriteLine($"SLT column storage: {SltRunner.ColumnStoredTables} tables.");
            if (Environment.GetEnvironmentVariable("ETL_SQL_SLT_COLUMN_STORAGE") == "1")
                Assert.True(SltRunner.ColumnStoredTables > 0, "Column storage was requested, but no table was stored by column.");
            if (Environment.GetEnvironmentVariable("ETL_SQL_SLT_REQUIRE_MULTI_PASS") == "1")
            {
                Assert.True(observation.MaxPasses > 1, $"Only {observation.MaxPasses} sort passes observed.");
                bool json = Environment.GetEnvironmentVariable("Security__SpillFormat") == "Json";
                Assert.True(json ? observation.JsonChunks > 0 : observation.ArrowChunks > 0);
                Assert.Equal(0L, json ? observation.ArrowChunks : observation.JsonChunks);
            }

            if (failures.Any())
            {
                var summary = string.Join(Environment.NewLine, failures.Select(f => $"{Path.GetFileName(f.FilePath)}: {f.Exception.Message}"));
                throw new Exception($"SLT test run completed with {failures.Count} file failure(s) out of {testFiles.Count} total files.{Environment.NewLine}{Environment.NewLine}Failures:{Environment.NewLine}{summary}");
            }

            // The spill lane sets ETL_SQL_SLT_MIN_SPILL_PERCENT: a threshold override that stops
            // reaching the engine, or a corpus whose tables fall below the thresholds, would
            // otherwise leave the lane green with nothing spilled.
            var minimum = Environment.GetEnvironmentVariable("ETL_SQL_SLT_MIN_SPILL_PERCENT");
            if (!string.IsNullOrWhiteSpace(minimum)
                && double.TryParse(minimum, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var minimumPercent))
            {
                Assert.True(spillCoverage.Percent >= minimumPercent,
                    $"Only {spillCoverage.Spilled} of {spillCoverage.Run} SLT queries spilled ({spillCoverage.Percent:F1}%); " +
                    $"the lane requires at least {minimumPercent:F1}%.");
            }
        }

        private static (long Run, long Spilled, double Percent) ReportSpillCoverage(SpillObservation observation)
        {
            var run = SltRunner.QueriesRun;
            var spilled = SltRunner.QueriesSpilled;
            var percent = run == 0 ? 0 : 100.0 * spilled / run;
            Console.WriteLine($"SLT spill coverage: {spilled} of {run} result-checked queries spilled ({percent:F1}%).");

            var evidenceDir = Environment.GetEnvironmentVariable("ETL_SQL_SLT_EVIDENCE_DIR");
            if (!string.IsNullOrWhiteSpace(evidenceDir))
            {
                Directory.CreateDirectory(evidenceDir);
                File.WriteAllText(Path.Combine(evidenceDir, "slt-spill-coverage.json"),
                    System.Text.Json.JsonSerializer.Serialize(new { queriesRun = run, queriesSpilled = spilled, percent = Math.Round(percent, 2), spills = observation.Snapshot() }));
            }
            return (run, spilled, percent);
        }

        public static IEnumerable<object[]> GetTestFiles()
        {
            // Resolve relative to the assembly directory first to support static discovery in xUnit
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var root = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "slt_data"));

            if (!Directory.Exists(root))
            {
                root = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "..", "..", "slt_data"));
            }

            if (!Directory.Exists(root)) return Enumerable.Empty<object[]>();

            // Exclusions (see docs/architecture/standards/slt-coverage.md for full rationale):
            //
            //   select4_debug.test — truncated artifact: same 1025 setup statements as select4.test
            //     but only 1019 of its 2832 queries (cuts off before complex join tests). No unique
            //     content; deleted from repo. Left here as a safety net in case it reappears.
            //
            //   slt_lang_aggfunc.test — SQLite-only by design. The file opens with "skipif sqlite; halt"
            //     meaning every non-SQLite engine should skip it. It tests total() (returns 0.0 not NULL
            //     for empty sets), group_concat() (not standard SQL), and non-numeric string coercion to 0
            //     in avg()/sum() — all SQLite-specific behaviors ETL-SQL intentionally does not emulate.
            var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "select4_debug.test",
                "slt_lang_aggfunc.test",
            };

            // index/ subdirectory: real SLT index-optimization tests (10,000+ queries per file)
            // that use CREATE INDEX on regular (non-temp) tables — not supported in ETL-SQL.
            // ETL-SQL supports CREATE INDEX only on #temp tables.
            var indexDir = Path.Combine(root, "index") + Path.DirectorySeparatorChar;
            var fileFilter = Environment.GetEnvironmentVariable("ETL_SQL_SLT_FILE");

            var files = Directory.GetFiles(root, "*.test", SearchOption.AllDirectories)
                .Where(f => new FileInfo(f).Length > 0)
                .Where(f => !excluded.Contains(Path.GetFileName(f)))
                .Where(f => !f.StartsWith(indexDir, StringComparison.OrdinalIgnoreCase));

            var tier = Environment.GetEnvironmentVariable("ETL_SQL_SLT_TIER");
            if (tier is "PR" or "Certification")
            {
                files = files.Where(f => Path.GetFileName(f) == "multi_pass_sort.test" ||
                    (tier == "Certification" && Path.GetDirectoryName(f) == Path.TrimEndingDirectorySeparator(root)));
            }

            if (!string.IsNullOrWhiteSpace(fileFilter))
            {
                files = files.Where(f => Path.GetFileName(f).Contains(fileFilter, StringComparison.OrdinalIgnoreCase));
            }

            return files
                .OrderBy(f => f)
                .Select(f => new object[] { f });
        }
    }
}
