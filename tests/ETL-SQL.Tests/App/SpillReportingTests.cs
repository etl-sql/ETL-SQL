using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using Xunit;

namespace ETL_SQL.Tests.App;

public class SpillReportingTests
{
    [Fact]
    public void EveryThresholdRoundTripsThroughProfileSql()
    {
        foreach (var type in Enum.GetValues<ThresholdType>())
        {
            var sql = new SetThresholdStatement(type, new LiteralExpression(1m, TokenType.NUMBER)).ToSql();
            var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
            Assert.Equal(type, Assert.IsType<SetThresholdStatement>(Assert.Single(script.Statements)).Type);
        }
    }

    [Theory]
    [InlineData(100000, false)]
    [InlineData(500, true)]
    public async Task PersistentRunReportsOnlyExecutionSpills(int threshold, bool spills)
    {
        var directory = Directory.CreateTempSubdirectory("spill-report-");
        var session = Guid.NewGuid().ToString("N");
        try
        {
            var script = Path.Combine(directory.FullName, "probe.etlsql");
            await File.WriteAllTextAsync(script, $"""
                SET PROFILE ON;
                SET TEMP_TABLE_SPILL_THRESHOLD = {threshold};
                SET WINDOW_SPILL_THRESHOLD = 500;
                SET BATCH_SIZE = 5000;
                GENERATE 4000 ROWS INTO #mock AS (id = 'SEQUENCE(1,1)');
                SELECT @@total_spilled_bytes AS total_bytes;
                SELECT statement, spilled_bytes FROM eng.profile;
                """, CancellationToken.None);
            var output = await RunAsync("run", script, "--session", session, "--json", "--perf", "--no-record");
            var packets = output.Split('\n').Where(line => line.StartsWith('{'))
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            var results = packets.Where(p => p.GetProperty("type").GetString() == "results")
                .Select(p => p.GetProperty("rows")).ToArray();
            long total = results[0][0].GetProperty("total_bytes").GetInt64();
            var profile = results[1].EnumerateArray().ToArray();
            Assert.Equal(spills, total > 0);
            Assert.Equal(total, profile.Sum(row => row.GetProperty("spilled_bytes").GetInt64()));
            var metrics = packets.Single(p => p.TryGetProperty("metrics", out _)).GetProperty("metrics");
            Assert.Equal(Math.Round(total / 1048576d, 2), metrics.GetProperty("spilledMb").GetDouble());
            var statements = profile.Select(row => row.GetProperty("statement").GetString()).ToArray();
            Assert.Contains("SET PROFILING ON", statements);
            Assert.Contains($"SET TEMP_TABLE_SPILL_THRESHOLD = {threshold};", statements);
            Assert.Contains("SET WINDOW_SPILL_THRESHOLD = 500;", statements);
            Assert.Contains("SET BATCH_SIZE = 5000;", statements);
        }
        finally
        {
            await RunAsync("session", "clear", session);
            directory.Delete(recursive: true);
        }

        async Task<string> RunAsync(params string[] args)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = directory.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "ETL-SQL.dll"));
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                var error = process.StandardError.ReadToEndAsync(timeout.Token);
                var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                Assert.True(process.ExitCode == 0, output + await error);
                return output;
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
        }
    }
}
