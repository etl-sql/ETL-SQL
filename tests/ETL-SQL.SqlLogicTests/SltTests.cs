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
            // CI runs the lane on a German host. This does the same on a computer with other settings.
            if (Environment.GetEnvironmentVariable("ETL_SQL_SLT_CULTURE") is { Length: > 0 } culture)
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(culture);

            var testFiles = GetTestFiles()
                .Select(f => (string)f[0])
                .ToList();

            // The lane opted in (ETL_SQL_RUN_SLT=1); a missing corpus or a file filter that matches
            // nothing must fail, not pass having run zero files.
            Assert.True(testFiles.Count > 0,
                "No SLT files found: tests/slt_data is missing or ETL_SQL_SLT_FILE="
                + $"'{Environment.GetEnvironmentVariable("ETL_SQL_SLT_FILE")}' matched nothing.");

            var failures = new System.Collections.Concurrent.ConcurrentBag<(string FilePath, Exception Exception)>();

            var importedFiles = SqliteCorpus.ReadImportedFiles(FindRoot()!);
            var textAsIntegerCounts = SqliteCorpus.ReadExpectedCounts(FindRoot()!);

            // A file normally stops at its first failure. This records each failure and goes on, so that one wrong
            // answer does not hide the thousands of queries after it.
            bool allFailures = Environment.GetEnvironmentVariable("ETL_SQL_SLT_ALL_FAILURES") == "1";
            var evidence = new SltFileEvidence(Environment.GetEnvironmentVariable("ETL_SQL_SLT_EVIDENCE_DIR"));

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

                var watch = System.Diagnostics.Stopwatch.StartNew();
                int recordsRun = 0, failed = 0;
                try
                {
                    using var runner = new SltRunner();
                    runner.CurrentFile = filePath;
                    var relative = Path.GetRelativePath(FindRoot()!, filePath).Replace('\\', '/');
                    runner.Source = SourceOf(relative, importedFiles);
                    var records = SltParser.ParseFile(filePath, runner.Source);

                    foreach (var record in records)
                    {
                        if (record.Type == SltRecordType.Halt && record.AppliesTo(SltRunner.OurEngineName))
                        {
                            break;
                        }

                        if (record.AppliesTo(SltRunner.OurEngineName)) recordsRun++;
                        try
                        {
                            await runner.RunTestAsync(record);
                        }
                        catch (Exception ex) when (allFailures)
                        {
                            failed++;
                            evidence.AddFailure(filePath, record, ex);
                        }
                    }

                    runner.AssertRanInEngine();
                    evidence.AddTextAsInteger(filePath, runner.TextAsIntegerQueries);
                    if (failed == 0 && SqliteCorpus.CheckCount(textAsIntegerCounts, relative, runner.TextAsIntegerQueries) is { } problem)
                        throw new Exception(problem);

                    if (failed > 0) failures.Add((filePath, new Exception($"{failed} of {recordsRun} records failed.")));
                }
                catch (Exception ex)
                {
                    failed++;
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
                evidence.AddFile(filePath, recordsRun, failed, watch.Elapsed);
            });

            var spillCoverage = ReportSpillCoverage(observation);
            Console.WriteLine($"SLT column storage: {SltRunner.ColumnStoredTables} tables.");
            Console.WriteLine($"SLT declared types: {SltRuntimeTypes.DeclaredColumns} result columns checked.");
            if (Environment.GetEnvironmentVariable("ETL_SQL_SLT_COLUMN_STORAGE") == "1")
                Assert.True(SltRunner.ColumnStoredTables > 0, "Column storage was requested, but no table was stored by column.");
            if (Environment.GetEnvironmentVariable("ETL_SQL_SLT_SAVED_SESSION") == "1")
            {
                Console.WriteLine($"SLT saved session: loaded {SltRunner.SessionsReopened} times.");
                Assert.True(SltRunner.SessionsReopened > 0, "A saved session was requested, but none was loaded.");
            }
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
                    System.Text.Json.JsonSerializer.Serialize(new { queriesRun = run, queriesSpilled = spilled, percent = Math.Round(percent, 2), columnStoredTables = SltRunner.ColumnStoredTables, sessionsReopened = SltRunner.SessionsReopened, spills = observation.Snapshot() }));
            }
            return (run, spilled, percent);
        }

        /// <summary>Splits the files over several runs. "2/8" is the second of eight parts.</summary>
        internal static IEnumerable<string> TakePart(IEnumerable<string> files, string? part)
        {
            if (string.IsNullOrWhiteSpace(part)) return files;
            var numbers = part.Split('/');
            if (numbers.Length != 2 || !int.TryParse(numbers[0], out var number) || !int.TryParse(numbers[1], out var count)
                || number < 1 || number > count)
                throw new ArgumentException($"ETL_SQL_SLT_PART must look like 2/8, but is '{part}'.");
            return files.Where((_, i) => i % count == number - 1);
        }

        /// <summary>The folder tests/slt_data, or null when it is missing.</summary>
        internal static string? FindRoot()
        {
            // Resolve relative to the assembly directory first to support static discovery in xUnit
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var root = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "slt_data"));

            if (!Directory.Exists(root))
            {
                root = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "..", "..", "slt_data"));
            }

            return Directory.Exists(root) ? root : null;
        }

        /// <summary>The project that a file comes from. Its path is relative to slt_data.</summary>
        internal static SltSource SourceOf(string path, IReadOnlySet<string> sqliteFiles) =>
            path.StartsWith("duckdb/", StringComparison.OrdinalIgnoreCase) ? SltSource.DuckDb
            : path.StartsWith("datafusion/", StringComparison.OrdinalIgnoreCase) ? SltSource.DataFusion
            : sqliteFiles.Contains(path) ? SltSource.Sqlite : SltSource.Own;

        public static IEnumerable<object[]> GetTestFiles()
        {
            var root = FindRoot();
            if (root == null) return Enumerable.Empty<object[]>();

            bool indexFiles = Environment.GetEnvironmentVariable("ETL_SQL_SLT_INDEX") == "1";
            var fileFilter = Environment.GetEnvironmentVariable("ETL_SQL_SLT_FILE");

            var files = FilesOfLane(root, indexFiles);

            var tier = Environment.GetEnvironmentVariable("ETL_SQL_SLT_TIER");
            if (tier is "PR" or "Certification")
            {
                files = files.Where(f => Path.GetFileName(f) == "multi_pass_sort.test" ||
                    (tier == "Certification" && (Path.GetDirectoryName(f) == Path.TrimEndingDirectorySeparator(root)
                        || SourceOf(RelativePath(root, f), new HashSet<string>()) != SltSource.Own)));
            }

            if (!string.IsNullOrWhiteSpace(fileFilter))
            {
                files = files.Where(f => Path.GetFileName(f).Contains(fileFilter, StringComparison.OrdinalIgnoreCase));
            }

            // Many index files have the same name, so this filter reads the path below slt_data, such as index/view/10/.
            var pathFilter = Environment.GetEnvironmentVariable("ETL_SQL_SLT_PATH");
            if (!string.IsNullOrWhiteSpace(pathFilter))
            {
                files = files.Where(f => RelativePath(root, f).Contains(pathFilter, StringComparison.OrdinalIgnoreCase));
            }

            return TakePart(files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase), Environment.GetEnvironmentVariable("ETL_SQL_SLT_PART"))
                .Select(f => new object[] { f });
        }

        /// <summary>
        /// The files of a lane. The index folder has 214 files with about 1.9 million queries, which is too much for the slt lane,
        /// so ETL_SQL_SLT_INDEX=1 runs that folder instead of the rest of the corpus. <see cref="SltNotRun"/> says what no lane runs.
        /// </summary>
        internal static IEnumerable<string> FilesOfLane(string root, bool indexFiles) =>
            Directory.GetFiles(root, "*.test", SearchOption.AllDirectories)
                .Where(f => new FileInfo(f).Length > 0)
                .Where(f => RelativePath(root, f).StartsWith("index/", StringComparison.OrdinalIgnoreCase) == indexFiles);

        private static string RelativePath(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');
    }
}
