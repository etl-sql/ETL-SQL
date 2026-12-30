using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors;
using ETL_SQL.Core;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Functions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Functions;
using ETL_SQL.Engine.Handlers;
using ETL_SQL.Engine.Services;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;


namespace ETL_SQL.SqlLogicTests
{
    public partial class SltRunner : IDisposable
    {
        private static readonly long TotalSystemMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        private const double MemoryGuardFraction = 0.75;

        private static int _instanceCounter;

        private readonly ILogger _logger;
        private Evaluator _evaluator;
        private readonly int _instanceId = System.Threading.Interlocked.Increment(ref _instanceCounter);
        private int _queryCount;

        private static long _queriesRun;
        private static long _queriesSpilled;

        /// <summary>Result-checked queries run by every runner in this process.</summary>
        public static long QueriesRun => System.Threading.Interlocked.Read(ref _queriesRun);

        /// <summary>
        /// Result-checked queries whose execution wrote spill bytes. The spill lane lowers the
        /// thresholds to a few rows, but a query over a table smaller than the threshold still runs
        /// in memory; this count is what the lane actually covered, not what it hoped to.
        /// </summary>
        public static long QueriesSpilled => System.Threading.Interlocked.Read(ref _queriesSpilled);

        private static long _columnStoredTables;

        /// <summary>Tables that <see cref="UseColumnStorage"/> stored by column.</summary>
        public static long ColumnStoredTables => System.Threading.Interlocked.Read(ref _columnStoredTables);

        /// <summary>
        /// Stores the corpus tables by column where the engine can. It does that only for a table whose name starts
        /// with '#', and the corpus uses plain names, so without this option nearly every query reads a table that is
        /// stored by row. COUNT(DISTINCT x) is in the corpus, and still returned one row per input row for a
        /// column-stored table (#346).
        /// </summary>
        public bool UseColumnStorage { get; set; } =
            Environment.GetEnvironmentVariable("ETL_SQL_SLT_COLUMN_STORAGE") == "1";

        /// <summary>Where the file comes from. Imported files use the result format of their own project.</summary>
        internal SltSource Source { get; set; }

        /// <summary>Prints text in an integer column the way SQLite does. For files imported from SQLite only.</summary>
        internal bool UseSqliteFormat => Source == SltSource.Sqlite;

        /// <summary>The number of queries that needed <see cref="UseSqliteFormat"/>.</summary>
        internal int TextAsIntegerQueries { get; private set; }

        private Mock<ExecutePushdownStatementHandler> _pushdown = null!;

        /// <summary>
        /// The corpus tests ETL-SQL, not a database behind it. Fails unless every table is held by the engine itself and
        /// no query was handed to a connector.
        /// </summary>
        public void AssertRanInEngine()
        {
            var elsewhere = _evaluator.Connections
                .Where(c => c.Key != "slt" && c.Value is not IEngineLocalDataSource)
                .Select(c => $"{c.Key} ({c.Value.GetType().Name})").ToList();
            if (elsewhere.Count > 0)
                throw new InvalidOperationException($"These tables are not held by the engine: {string.Join(", ", elsewhere)}.");
            if (_pushdown.Invocations.Any(call => call.Method.Name.StartsWith("Execute", StringComparison.Ordinal)))
                throw new InvalidOperationException("A query was handed to a connector.");
        }

        public static void ResetSpillCoverage()
        {
            System.Threading.Interlocked.Exchange(ref _columnStoredTables, 0);
            System.Threading.Interlocked.Exchange(ref _sessionsReopened, 0);
            System.Threading.Interlocked.Exchange(ref _queriesRun, 0);
            System.Threading.Interlocked.Exchange(ref _queriesSpilled, 0);
        }

        public SltRunner(ILogger? logger = null)
        {
            _logger = logger ?? new ConsoleLogger();
            _evaluator = CreateEvaluator(_logger);

            // Auto-initialize a MOCKDB connection for standard SQL tests.
            // Task.Run avoids a deadlock if a sync context is present.
            Task.Run(() => InitializeAsync()).GetAwaiter().GetResult();
        }

        private async Task InitializeAsync()
        {
            var setup = @"CREATE CONNECTION slt AS MOCKDB();
SET LINEAGE = OFF;
SET TELEMETRY = OFF;";
            var tokens = new Lexer(setup).Tokenize();
            var script = new Parser(tokens, setup).Parse();
            await _evaluator.Evaluate(script);
        }

        /// <summary>The engine name skipif/onlyif directives are matched against.</summary>
        public const string OurEngineName = "etlsql";

        public string? CurrentFile { get; set; }

        /// <summary>Engine statement handlers this runner could not construct from its own services.</summary>
        public IReadOnlyList<string> UnavailableHandlers { get; private set; } = Array.Empty<string>();

        public long TempTableSpillThresholdRows
        {
            get => _evaluator.TempTableSpillThresholdRows;
            set => _evaluator.TempTableSpillThresholdRows = value;
        }

        public bool IsPersistentSession
        {
            get => _evaluator.IsPersistentSession;
            set => _evaluator.IsPersistentSession = value;
        }

        public string? SessionId
        {
            get => _evaluator.SessionId;
            set => _evaluator.SessionId = value;
        }

        public string SessionRoot
        {
            get => _evaluator.SessionRoot;
            set => _evaluator.SessionRoot = value;
        }

        public async Task RunTestAsync(SltRecord record)
        {
            // Every stacked skipif/onlyif must agree before the record runs. Halt records carry no
            // SQL; the file loop stops on them (see SltTests).
            if (!record.AppliesTo(OurEngineName) || record.Type == SltRecordType.Halt) return;

            if (string.IsNullOrWhiteSpace(record.Sql)) return;

            _queryCount++;
            if (_queryCount % 10 == 0)
                ThrowIfMemoryExceeded();
            LogProgress(record);

            // A record is query-like if it has an expected result payload (covers plain Query records
            // AND query records wrapped inside skipif/onlyif directives).
            bool isQueryLike = record.Type == SltRecordType.Query || record.ExpectedResult != null;

            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(5));
            // Decided after the try block. Raising "expected failure" inside it sent that exception
            // to the catch below, which ignores every exception of a record that expects one, so a
            // `statement error` record passed whatever the engine did.
            Exception? failure = null;
            try
            {
                // Inside the try: a statement that does not parse is a failed statement too.
                var tokens = new Lexer(record.Sql).Tokenize();
                var script = new Parser(tokens, record.Sql).Parse();
                if (UseSavedSession) await ReopenSessionBeforeAsync(script, record.Sql, isQueryLike);
                var spilledBefore = _evaluator.Telemetry?.TotalSpilledBytes ?? 0;
                await EvaluateAsync(script, cts.Token);

                if (isQueryLike)
                {
                    System.Threading.Interlocked.Increment(ref _queriesRun);
                    if ((_evaluator.Telemetry?.TotalSpilledBytes ?? 0) > spilledBefore)
                        System.Threading.Interlocked.Increment(ref _queriesSpilled);
                    VerifyResults(record, _evaluator.LastResult, script);
                }

                // Clear results to prevent memory accumulation during long test runs
                _evaluator.LastResult = null;
                _evaluator.LastResultSets.Clear();

                if (_queryCount % 200 == 0)
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                    GC.WaitForPendingFinalizers();
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                throw new Exception($"Line {record.LineNumber}: Query execution timed out after 5 minutes. SQL: {record.Sql}");
            }
            catch (Exception ex)
            {
                failure = ex;
                if (record.ExpectSuccess)
                {
                    try
                    {
                        var failLog = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "slt_failure_debug.log");
                        var sb = new System.Text.StringBuilder();
                        sb.AppendLine($"--- FAILURE AT LINE {record.LineNumber} ---");
                        sb.AppendLine($"SQL: {record.Sql}");
                        sb.AppendLine($"Error: {ex.Message}");
                        if (_evaluator.Connections.TryGetValue("t3", out var t3src) && t3src is InMemoryDataSource t3mem)
                        {
                            var t3Batches = new List<DataTable>();
                            await foreach (var batch in t3mem.ReadBatches()) t3Batches.Add(batch);
                            var t3Rows = t3Batches.SelectMany(b => b.Rows).ToList();
                            sb.AppendLine($"t3 row count: {t3Rows.Count}");
                            var matchingT3 = t3Rows.Where(r =>
                            {
                                var val = r["a3"];
                                if (val == null || val == DBNull.Value) return false;
                                try
                                {
                                    long l = Convert.ToInt64(val);
                                    return l == 637 || l == 591 || l == 710 || l == 644;
                                }
                                catch { return false; }
                            }).ToList();
                            sb.AppendLine($"t3 matching rows: {matchingT3.Count}");
                        }
                        if (_evaluator.Connections.TryGetValue("t7", out var t7src) && t7src is InMemoryDataSource t7mem)
                        {
                            var t7Batches = new List<DataTable>();
                            await foreach (var batch in t7mem.ReadBatches()) t7Batches.Add(batch);
                            var t7Rows = t7Batches.SelectMany(b => b.Rows).ToList();
                            sb.AppendLine($"t7 row count: {t7Rows.Count}");
                            var matchingT7 = t7Rows.Where(r =>
                            {
                                var val = r["e7"];
                                if (val == null || val == DBNull.Value) return false;
                                try
                                {
                                    long l = Convert.ToInt64(val);
                                    return l == 280;
                                }
                                catch { return false; }
                            }).ToList();
                            sb.AppendLine($"t7 matching rows: {matchingT7.Count}");
                        }
                        System.IO.File.AppendAllText(failLog, sb.ToString());
                    }
                    catch (Exception debugEx)
                    {
                        try
                        {
                            System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "slt_failure_debug.log"), $"Debug logging failed: {debugEx.Message}\n");
                        }
                        catch (System.IO.IOException logEx)
                        {
                            Console.Error.WriteLine($"The SLT failure log can't be written: {logEx.Message}");
                        }
                    }
                    throw new Exception($"Line {record.LineNumber}: Statement failed: {ex.Message}", ex);
                }
            }

            if (record.ExpectSuccess) return;
            if (failure == null)
                throw new Exception($"Line {record.LineNumber}: Expected failure, but statement succeeded. SQL: {record.Sql}");
            if (record.ExpectedError != null && !failure.Message.Contains(record.ExpectedError, StringComparison.OrdinalIgnoreCase))
                throw new Exception($"Line {record.LineNumber}: Expected an error containing '{record.ExpectedError}', got: {failure.Message}", failure);
        }

        /// <summary>
        /// With <see cref="UseColumnStorage"/>, creates a table under a '#' name, so that the engine itself chooses its
        /// storage, and then gives it the name that the corpus uses.
        /// </summary>
        private async Task EvaluateAsync(Script script, System.Threading.CancellationToken token)
        {
            if (!UseColumnStorage
                || script.Statements is not [CreateTableStatement { TargetTable: { ConnectionName: null } target } create]
                || target.TableName.StartsWith('#')
                || _evaluator.Connections.ContainsKey(target.TableName))
            {
                await _evaluator.Evaluate(script, token);
                if (UseColumnStorage)
                    foreach (var made in script.Statements.OfType<CreateTableStatement>())
                        if (_evaluator.Connections.TryGetValue(made.TargetTable.TableName, out var source) && source is AppendOnlyColumnDataSource)
                            System.Threading.Interlocked.Increment(ref _columnStoredTables);
                return;
            }

            var name = target.TableName;
            var renamed = new CreateTableStatement(new TableReference("#" + name), create.IfNotExists, create.Columns) { OrReplace = create.OrReplace };
            renamed.TableConstraints.AddRange(create.TableConstraints);
            await _evaluator.Evaluate(script with { Statements = [renamed] }, token);
            if (!_evaluator.Connections.Remove("#" + name, out var table)) return;
            _evaluator.Connections[name] = table;
            if (table is AppendOnlyColumnDataSource) System.Threading.Interlocked.Increment(ref _columnStoredTables);
        }

        private void ThrowIfMemoryExceeded()
        {
            // Environment.WorkingSet reads the value on each call. A shared Process object is not
            // thread-safe: one runner's Refresh() cleared the cached info while another runner read
            // it, and parallel SLT files failed with NullReferenceException or "Process has exited".
            var workingSet = Environment.WorkingSet;
            var limitBytes = (long)(TotalSystemMemoryBytes * MemoryGuardFraction);
            if (workingSet <= limitBytes) return;

            var usedMB = workingSet / 1024 / 1024;
            var limitMB = limitBytes / 1024 / 1024;
            var totalMB = TotalSystemMemoryBytes / 1024 / 1024;
            throw new InvalidOperationException(
                $"SLT memory guard: working set {usedMB}MB exceeds 75% of system memory " +
                $"({totalMB}MB total, limit={limitMB}MB). Aborted at query {_queryCount}.");
        }

        /// <summary>
        /// Crash-forensics breadcrumb for this runner's file: always holds the statement that was
        /// about to run. Named per test file so concurrent workers cannot overwrite each other.
        /// </summary>
        private string ProgressFilePath
        {
            get
            {
                // Runners created without a CurrentFile (CorpusRegressionTests builds several) would
                // otherwise all share one "unknown" log and overwrite each other -- the same
                // collision this per-file naming exists to remove.
                var name = CurrentFile != null
                    ? $"{System.IO.Path.GetFileNameWithoutExtension(CurrentFile)}-{_instanceId}"
                    : $"unnamed-{_instanceId}";
                return System.IO.Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory, $"slt_progress.{name}.log");
            }
        }

        private void LogProgress(SltRecord record)
        {
            // Always print the about-to-run line so the last output before a crash/cancel is informative.
            var sql = record.Sql?.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
            if (sql.Length > 80) sql = sql[..80] + "…";
            var file = CurrentFile != null ? System.IO.Path.GetFileName(CurrentFile) + " " : "";
            var prefix = $"[{_queryCount,5}] {file}L{record.LineNumber}: {sql}";

            try
            {
                // One progress file per test file. The corpus runs several files concurrently, so a
                // single shared log would only ever hold whichever worker wrote last — after a crash
                // that names an arbitrary survivor rather than the statement that died. Keeping them
                // separate means every worker's last statement is still on disk to compare.
                System.IO.File.WriteAllText(ProgressFilePath, prefix + Environment.NewLine);
            }
            catch (System.IO.IOException ex)
            {
                Console.Error.WriteLine($"The SLT progress file can't be written: {ex.Message}");
            }

            // Every 50 queries also emit memory stats so you can spot the spike.
            if (_queryCount % 50 == 0)
            {
                var managedMB = GC.GetTotalMemory(false) / 1024 / 1024;
                var workingMB = Environment.WorkingSet / 1024 / 1024;
                Console.Error.WriteLine($"{prefix}  | managed={managedMB}MB working={workingMB}MB");
            }
            else
            {
                Console.Error.WriteLine(prefix);
            }
        }

        private static readonly Regex _hashPattern =
            new(@"^(\d+) values hashing to ([0-9a-f]+)$", RegexOptions.Compiled);

        private void VerifyResults(SltRecord record, DataTable? actual, Script script)
        {
            if (record.ExpectedClrTypes != null)
                SltRuntimeTypes.Verify(record.ExpectedClrTypes, actual, record.LineNumber);
            SltRuntimeTypes.VerifyDeclared(actual, record.LineNumber);
            var expectedTrimmed = (record.ExpectedResult ?? "").Trim('\r', '\n');

            if (actual == null)
            {
                if (!string.IsNullOrEmpty(expectedTrimmed))
                    throw new Exception($"Line {record.LineNumber}: Expected results, but query returned no data.");
                return;
            }

            if (Source is SltSource.DuckDb or SltSource.DataFusion && !_hashPattern.IsMatch(expectedTrimmed))
            {
                var hasOrder = script.Statements.LastOrDefault() switch
                {
                    SelectStatement select => select.OrderBy is { Count: > 0 } || select.OrderByAll,
                    SetOperationStatement set => set.Tail is { } tail && (tail.OrderBy is { Count: > 0 } || tail.OrderByAll),
                    _ => true
                };
                if (SltImportedFormat.Compare(Source, record, actual, hasOrder) is { } problem)
                    throw new Exception($"Line {record.LineNumber}: {problem}");
                return;
            }

            // Without a code for each column, the values of a wrong number of columns could still match.
            if (!UseSqliteFormat && !string.IsNullOrEmpty(record.ColumnTypes) && record.ColumnTypes.Length != actual.ColumnNames.Count)
                throw new Exception($"Line {record.LineNumber}: The query returns {actual.ColumnNames.Count} column(s), but the record has {record.ColumnTypes.Length} result code(s): {record.ColumnTypes}.");

            // Build rows as string arrays using SLT-canonical formatting
            var rows = new List<string[]>();
            var textAsInteger = false;
            foreach (var r in actual.Rows)
            {
                var rowVals = new string[actual.ColumnNames.Count];
                for (int c = 0; c < actual.ColumnNames.Count; c++)
                {
                    char typeChar = 'T';
                    if (!string.IsNullOrEmpty(record.ColumnTypes) && c < record.ColumnTypes.Length)
                    {
                        typeChar = char.ToUpperInvariant(record.ColumnTypes[c]);
                    }
                    if (UseSqliteFormat && typeChar == 'I' && r[c] is string text
                        && !decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    {
                        rowVals[c] = SqliteCorpus.TextAsInteger(text);
                        textAsInteger = true;
                    }
                    else
                    {
                        if (!UseSqliteFormat && typeChar == 'I' && HasFraction(r[c]))
                            throw new Exception($"Line {record.LineNumber}: Column {c + 1} has a fraction, which result code I would hide: {r[c]}. Use D, R or T.");
                        rowVals[c] = FormatSltValue(r[c], typeChar);
                    }
                }
                rows.Add(rowVals);
            }
            if (textAsInteger) TextAsIntegerQueries++;

            // Softened type checking validation (SQLite dynamically typed tests)
            // No strict assertions since dynamic types are expected in the SLT corpus.

            // Apply sort mode
            IEnumerable<string[]> sortedRows = record.SortMode switch
            {
                SltSortMode.RowSort => rows.OrderBy(r => string.Join("\t", r), StringComparer.Ordinal),
                _ => rows
            };

            IEnumerable<string> flatValues = sortedRows.SelectMany(r => r);
            if (record.SortMode == SltSortMode.ValueSort)
                flatValues = flatValues.OrderBy(v => v, StringComparer.Ordinal);

            var flat = flatValues.ToList();

            // Hash-based comparison (SQLite SLT corpus format)
            var m = _hashPattern.Match(expectedTrimmed);
            if (m.Success)
            {
                var expectedCount = int.Parse(m.Groups[1].Value);
                var expectedHash = m.Groups[2].Value;

                if (flat.Count != expectedCount)
                    throw new Exception($"Line {record.LineNumber}: Value count mismatch. Expected {expectedCount} values, got {flat.Count}.");

                var actualHash = ComputeSltHash(flat);
                if (actualHash != expectedHash)
                    throw new Exception(
                        $"Line {record.LineNumber}: Hash mismatch. Expected {expectedHash}, got {actualHash}. " +
                        $"Sample values: {string.Join(", ", flat.Take(5))}");
                return;
            }

            // Explicit value comparison
            var expectedValues = expectedTrimmed
                .Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .ToList();

            if (flat.Count != expectedValues.Count)
                throw new Exception($"Line {record.LineNumber}: Row count mismatch. Expected {expectedValues.Count} values, got {flat.Count}.");

            for (int i = 0; i < flat.Count; i++)
            {
                if (flat[i] != expectedValues[i])
                    throw new Exception($"Line {record.LineNumber}: Value mismatch at index {i}. Expected '{expectedValues[i]}', got '{flat[i]}'.");
            }
        }

        private static bool HasFraction(object? value) => value switch
        {
            decimal number => number != decimal.Truncate(number),
            double number => double.IsFinite(number) && number != Math.Truncate(number),
            float number => float.IsFinite(number) && number != MathF.Truncate(number),
            _ => false
        };

        /// <summary>
        /// Formats one result value the way the record's column type asks for. A value the type
        /// cannot hold is a failure, not a zero: `I` and `R` used to turn any text that was not a
        /// number into "0" or "0.000", so a query that returned the wrong column still matched.
        /// </summary>
        internal static string FormatSltValue(object? value, char typeChar)
        {
            // Numeric binary rejection, case folding and unknown-code rejection were approved
            // by the Product Owner on 2026-12-14 in #238.
            typeChar = char.ToUpperInvariant(typeChar);
            if (!"IRDT".Contains(typeChar) || (value is byte[] && typeChar != 'T'))
                throw new FormatException($"Unsupported value or result code '{typeChar}'.");
            if (value == null || value == DBNull.Value) return "NULL";
            if (value is byte[] bytes)
                return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

            if (typeChar is 'I' or 'D') return FormatExact(value, typeChar);
            if (typeChar == 'R')
            {
                double d = value switch
                {
                    bool flag => flag ? 1 : 0,
                    double db => db,
                    float fl => fl,
                    decimal dec => (double)dec,
                    int i => i,
                    long l => l,
                    short sh => sh,
                    byte by => by,
                    _ => ParseNumber(value, typeChar)
                };

                if (double.IsNaN(d)) return "NaN";
                if (double.IsPositiveInfinity(d)) return "Inf";
                if (double.IsNegativeInfinity(d)) return "-Inf";
                return d.ToString("F3", CultureInfo.InvariantCulture);
            }

            if (value is bool bv) return bv ? "1" : "0";
            if (value is decimal whole && whole == Math.Truncate(whole) && whole >= long.MinValue && whole <= long.MaxValue)
                return ((long)whole).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (value is double wd && wd == Math.Truncate(wd) && wd >= long.MinValue && wd <= long.MaxValue)
                return ((long)wd).ToString(System.Globalization.CultureInfo.InvariantCulture);
            // The engine's invariant text, so a raw date or number reads the same on every host.
            return ETL_SQL.Core.Data.TypeConverter.ToInvariantText(value) ?? "NULL";
        }

        private static string FormatExact(object value, char code)
        {
            var culture = CultureInfo.InvariantCulture;
            if (value is double or float)
            {
                var number = Convert.ToDouble(value, culture);
                if (double.IsNaN(number)) return "NaN";
                if (double.IsInfinity(number)) return number < 0 ? "-Inf" : "Inf";
                if (number == 0) return "0";
                if (code == 'D') return ((IFormattable)value).ToString("R", culture);
                return new System.Numerics.BigInteger(number).ToString(culture);
            }
            if (value is bool flag) return flag ? "1" : "0";
            if (value is decimal dec)
                return (code == 'I' ? decimal.Truncate(dec) : dec).ToString(culture);
            if (value is byte or sbyte or short or ushort or int or uint or long or ulong)
                return ((IFormattable)value).ToString(null, culture);

            var text = ETL_SQL.Core.Data.TypeConverter.ToInvariantText(value) ?? "";
            if (text is "NaN" or "Inf" or "-Inf") return text;
            // Check scale and mantissa before parsing. Decimal.TryParse alone may round.
            var match = Regex.Match(text, @"\A[+-]?(?<whole>[0-9]*)(?:\.(?<fraction>[0-9]*))?(?:[eE](?<exponent>[+-]?[0-9]+))?\z",
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            var fraction = match.Groups["fraction"].Value;
            var digits = match.Groups["whole"].Value + fraction;
            var exponent = match.Groups["exponent"];
            int power = 0;
            if (!match.Success || digits.Length == 0 ||
                (exponent.Success && !int.TryParse(exponent.Value, NumberStyles.AllowLeadingSign, culture, out power)) ||
                (long)fraction.Length - power > 28 ||
                !decimal.TryParse(digits, NumberStyles.None, culture, out _) ||
                !decimal.TryParse(text, NumberStyles.Float, culture, out decimal parsed))
                throw new FormatException($"Column type '{code}' received a non-numeric value '{text}' or inexact decimal.");
            return (code == 'I' ? decimal.Truncate(parsed) : parsed).ToString(culture);
        }

        private static double ParseNumber(object value, char typeChar)
        {
            var text = ETL_SQL.Core.Data.TypeConverter.ToInvariantText(value);
            if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number))
                return number;
            throw new FormatException($"Column type '{typeChar}' received the non-numeric value '{text}' ({value.GetType().Name}).");
        }

        private static string ComputeSltHash(List<string> values)
        {
            var sb = new StringBuilder();
            foreach (var v in values) { sb.Append(v); sb.Append('\n'); }
            var hash = MD5.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return BitConverter.ToString(hash).Replace("-", "").ToLower();
        }

        internal static ETL_SQL.Engine.Functions.FunctionRegistry Functions()
        {
            var registry = new ETL_SQL.Engine.Functions.FunctionRegistry();
            FileFunctions.Register(registry);
            StandardFunctions.Register(registry);
            JsonFunctions.Register(registry);
            XmlFunctions.Register(registry);
            FuzzyFunctions.Register(registry);
            return registry;
        }

        private Evaluator CreateEvaluator(ILogger l)
        {
            var services = new ServiceCollection();

            var security = new SecurityService(l) { IsTestMode = true };
            var registry = Functions();

            // The real tracker: SELECT INTO reads what it returns, so with a mock no suite could run SELECT INTO.
            ILineageTracker tracker = new LineageTracker(l);

            var docker = new Mock<IDockerManager>();
            var sessions = new Mock<ISessionStateManager>();
            // A persistent session's spill is encrypted with the manager's key, and an empty key now
            // fails closed. Derive one per session so a reopened session reads its own extents.
            sessions.Setup(m => m.GetSpillKey(It.IsAny<string>()))
                .Returns((string id) => SHA256.HashData(Encoding.UTF8.GetBytes("slt-spill:" + id)));
            var pushdown = _pushdown = new Mock<ExecutePushdownStatementHandler>(l);
            var bufferManager = new Mock<IBufferManager>();

            var connectors = new ConnectorRegistry();
            connectors.Register(new ETL_SQL.Connectors.MockDb.MockDbConnector());

            // Without this the evaluator resolves no IConfiguration, DefaultThresholds falls back to
            // its built-in constants, and every Engine__* override the lane sets is silently ignored —
            // so a run configured to spill at 25 rows would quietly execute at 1,000,000 and exercise
            // none of the spill paths it claimed to. Environment variables only: the corpus needs no
            // appsettings.json, and reading one would couple these tests to the shipped defaults.
            var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
            services.AddSingleton<IConfiguration>(configuration);

            services.AddSingleton(l);
            services.AddSingleton(security);
            services.AddSingleton<IFunctionRegistry>(registry);
            services.AddSingleton(tracker);
            services.AddSingleton(docker.Object);
            ISessionStateManager sessionManager = UseSavedSession ? Sessions(l, security, configuration) : sessions.Object;
            services.AddSingleton(sessionManager);
            services.AddSingleton(pushdown.Object);
            services.AddSingleton(bufferManager.Object);
            services.AddSingleton<IConnectorRegistry>(connectors);

            // Every handler the engine ships, as the hosts register them. A hand-written list of 26
            // had drifted from the engine's 67, so a corpus statement of any other kind failed as
            // "no handler" instead of being tested. A handler whose services this runner does not
            // provide is named in UnavailableHandlers, which SltRunnerHandlerTests pins.
            // They are services, because each branch of PARALLEL asks the provider for its own handlers.
            using var available = services.BuildServiceProvider();
            var unavailable = new List<string>();
            foreach (var type in typeof(DeclareStatementHandler).Assembly.GetTypes()
                .Where(t => typeof(IStatementHandler).IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract)
                .OrderBy(t => t.FullName, StringComparer.Ordinal))
            {
                if (type == typeof(ExecutePushdownStatementHandler)) { services.AddSingleton<IStatementHandler>(pushdown.Object); continue; }
                try
                {
                    ActivatorUtilities.CreateInstance(available, type);
                    services.AddTransient(provider => (IStatementHandler)ActivatorUtilities.CreateInstance(provider, type));
                }
                catch (InvalidOperationException) { unavailable.Add(type.Name); }
            }
            UnavailableHandlers = unavailable;

            var serviceProvider = services.BuildServiceProvider();
            var evaluator = new Evaluator(serviceProvider.GetServices<IStatementHandler>(), serviceProvider, registry, tracker, docker.Object, connectors, sessionManager, security, l, new ETL_SQL.Core.Metadata.LanguageHelpRegistry(), new EvaluatorComponentRegistry());
            evaluator.IsPersistentSession = false;
            if (UseSavedSession) KeepInSession(evaluator);
            return evaluator;
        }

        private class ConsoleLogger : ILogger
        {
            public bool IsDebugEnabled => true;
            public bool IsVerboseEnabled => true;
            public bool IsVerbose { get; set; }
            public bool SuppressConsole { get; set; }
            public bool IsJsonMode { get; set; }
            public string? SessionId { get; set; }
#pragma warning disable CS0067
            public event Action<string, string?, ConsoleColor>? OnMessage;
#pragma warning restore CS0067

            public void Log(LogLevel level, string message, Exception? ex = null)
            {
                if (level >= LogLevel.Warning) Console.WriteLine($"[{level}] {message}");
            }

            public void Debug(string message) => Log(LogLevel.Debug, message);
            public void Info(string message) => Log(LogLevel.Info, message);
            public void Warning(string message) => Log(LogLevel.Warning, message);
            public void Error(string message, Exception? ex = null) => Log(LogLevel.Error, message, ex);
            public void WriteLine(string message, ConsoleColor color = ConsoleColor.White) => Console.WriteLine(message);

            public void Debug(string template, params object?[] args) => Log(LogLevel.Debug, message: template);
            public void Info(string template, params object?[] args) => Log(LogLevel.Info, template);
            public void Warning(string template, params object?[] args) => Log(LogLevel.Warning, template);
            public void Error(string template, Exception? ex, params object?[] args) => Log(LogLevel.Error, template, ex);
        }

        public void Dispose()
        {
            _evaluator.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (System.IO.Directory.Exists(_sessionFolder)) System.IO.Directory.Delete(_sessionFolder, recursive: true);
        }
    }
}
