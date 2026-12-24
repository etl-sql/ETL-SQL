using System.Diagnostics;
using System.Text.Json;
using ETL_SQL.ReportHosting;
using ETL_SQL.Tests.Reporting;
using Xunit;

namespace ETL_SQL.Tests.App;

/// <summary>
/// Two result columns with the same name show their own values on the command line, in the VS Code editor and in a report (#351).
/// The Portal API has its own test. The editor talks to <c>ui repl</c>, so this is what it shows.
/// </summary>
public sealed class RepeatedColumnNameHostTests : IDisposable
{
    private const string Tables = "CREATE TABLE #t (id INT, v INT); INSERT INTO #t VALUES (1, 5), (2, 6); ";
    private const string Join = "SELECT a.v, b.v FROM #t a JOIN #t b ON a.id = b.id + 1;";
    private readonly string _dir = Directory.CreateTempSubdirectory("etlsql-names-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public async Task Command_line()
    {
        var path = Path.Combine(_dir, "job.etlsql");
        await File.WriteAllTextAsync(path, Tables + Join);
        AssertBothValues(await RunAsync([], "run", path, "--json"));
    }

    [Fact]
    public async Task Vs_code_editor()
    {
        AssertBothValues(await RunAsync(
            [JsonSerializer.Serialize(new { Action = "run", Script = Tables + Join }), """{"Action":"exit"}"""],
            "ui", "repl", "--json", "--session", "names"));
    }

    [Fact]
    public async Task Report_table()
    {
        var path = Path.Combine(_dir, "names.rptsql");
        await File.WriteAllTextAsync(path, Tables + $"""
            CREATE VISUAL T AS TABLE (SOURCE = ({Join.TrimEnd(';')}));
            CREATE PAGE P AS DASHBOARD (STRUCTURE = 'A', MAP('A' = T));
            """);
        await using var service = new DashboardService(path, DashboardTestHelper.CreateMockScopeFactory());
        var table = (await service.GetManifestAsync()).Visuals.Single(visual => visual.Name == "T");

        Assert.Equal(["v", "v_1"], table.Columns);
        Assert.Equal(["6", "5"], Assert.Single(table.Rows));
    }

    private static void AssertBothValues(string[] output)
    {
        var results = output.Where(line => line.StartsWith("""{"type":"results""", StringComparison.Ordinal))
            .Select(line => JsonDocument.Parse(line).RootElement).ToList();
        var result = Assert.Single(results);
        Assert.Equal("""["v","v_1"]""", result.GetProperty("columns").GetRawText());
        Assert.Equal("""[{"v":6,"v_1":5}]""", result.GetProperty("rows").GetRawText());
    }

    private async Task<string[]> RunAsync(string[] input, params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ETL-SQL.exe" : "ETL-SQL"), args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _dir,
        };
        start.Environment["Logging__AppLog__Directory"] = Path.Combine(_dir, "logs");
        start.Environment["Session__Root"] = Path.Combine(_dir, "sessions");
        start.Environment["Orchestrator__DatabasePath"] = Path.Combine(_dir, "history.db");

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        foreach (var line in input) await process.StandardInput.WriteLineAsync(line);
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        Assert.True(process.ExitCode == 0, await error);
        return (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
