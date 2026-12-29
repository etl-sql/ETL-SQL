using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace ETL_SQL.Tests.App;

/// <summary>#194: what the command line writes to each stream, checked on the real executable.</summary>
public sealed class CliOutputStreamTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("etlsql-cli-streams-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private async Task<(int Exit, string[] Out, string Err)> Cli(Dictionary<string, string>? settings, params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ETL-SQL.exe" : "ETL-SQL"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            WorkingDirectory = _dir,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["Logging__AppLog__Directory"] = Path.Combine(_dir, "logs");
        start.Environment["Session__Root"] = Path.Combine(_dir, "sessions");
        start.Environment["Orchestrator__DatabasePath"] = Path.Combine(_dir, "history.db");
        foreach (var (key, value) in settings ?? []) start.Environment[key] = value;

        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
        return (process.ExitCode, (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), await error);
    }

    private string Script(string sql)
    {
        var path = Path.Combine(_dir, "job.etlsql");
        File.WriteAllText(path, sql);
        return path;
    }

    private static string[] Types(IEnumerable<string> lines) =>
        lines.Select(line => JsonDocument.Parse(line).RootElement.GetProperty("type").GetString()!).ToArray();

    [Fact]
    public async Task Version_PrintsOnlyTheVersion()
    {
        var (exit, output, error) = await Cli(null, "--version");

        Assert.Equal(0, exit);
        Assert.Matches(@"^\d+\.\d+\.\d+", Assert.Single(output));
        Assert.Equal("", error);
    }

    [Theory]
    [InlineData("SELECT CAST('bad' AS INT) AS n;", "bad", "12")]
    [InlineData("CREATE CONNECTION incoming AS FLATFILE(PATH = 'orders.csv', HEAADR = ON); SELECT region FROM incoming;", "HEAADR", "HEADER")]
    [InlineData("CREATE CONNECTION incoming AS FLATFILE(PATH = 'missing.csv', HEADER = ON); SELECT region FROM incoming;", "missing.csv", "orders.csv")]
    [InlineData("CREATE CONNECTION demo AS SQLITE(DATABASE = ':memory:'); EXECUTE demo BEGIN SELECT TOP 1 1; END;", "TOP 1 1", "1 LIMIT 1")]
    public async Task Run_UnpositionedFailureDoesNotInventCoordinates(string sql, string invalid, string replacement)
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "orders.csv"), "region\nNorth\n");
        var path = Script(sql);
        var (exit, output, error) = await Cli(null, "run", path, "--no-record");
        var message = string.Join("\n", output) + error;
        Assert.Equal(1, exit);
        Assert.Contains("Execution Error", message);
        Assert.Contains("Error Number:", message);
        Assert.DoesNotContain("Line: 0", message);
        Assert.DoesNotContain("Column: 0", message);
        Assert.Matches(@"location unavailable|Line: [1-9]\d*, Column: [1-9]\d*", message);

        var retry = await Cli(null, "run", Script(sql.Replace(invalid, replacement)), "--no-record");
        Assert.Equal(0, retry.Exit);
    }

    [Fact]
    public async Task Run_JsonUnpositionedErrorKeepsDiagnosticsOffStdout()
    {
        var path = Script("SELECT CAST('bad' AS INT) AS n;");
        var (exit, output, error) = await Cli(null, "run", path, "--json", "--no-record");
        Assert.Equal(1, exit);
        Assert.Contains("location unavailable", error);
        Assert.Contains("Code: 50000", error);
        Assert.Contains("done", Types(output));
    }

    [Theory]
    [InlineData("regoin")]
    [InlineData("incoming.regoin")]
    public async Task Run_CsvBindingErrorPointsToProjection(string projection)
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "orders.csv"), "region\nNorth\n");
        var path = Script($"""
            CREATE CONNECTION incoming AS FLATFILE(PATH = 'orders.csv', HEADER = ON);
            SELECT {projection} FROM incoming;
            """);
        var (exit, output, error) = await Cli(null, "run", path, "--no-record");
        var message = string.Join("\n", output) + error;

        Assert.Equal(1, exit);
        Assert.Contains("Known columns: incoming: region", message);
        Assert.Contains("Line: 2, Column: 8", message);
    }

    [Fact]
    public async Task Run_UnknownColumnPointsToTheMisspelledToken()
    {
        var path = Script("""
            CREATE CONNECTION demo AS MOCKDB();
            SELECT Regoin, Total
            INTO #staged_orders
            FROM demo.Orders;
            """);
        var (exit, output, error) = await Cli(null, "run", path, "--no-record");
        var message = string.Join("\n", output) + error;

        Assert.Equal(1, exit);
        Assert.Contains("Unknown column 'Regoin'", message);
        Assert.Contains("Region", message);
        Assert.Contains("Line: 2, Column: 8", message);
    }

    [Fact]
    public async Task RunJson_WritesOnlyJsonToStandardOutput()
    {
        var (exit, output, error) = await Cli(null, "run", Script("SELECT 5 AS N;"), "--json");

        Assert.Equal(0, exit);
        Assert.Contains("results", Types(output));
        Assert.Equal("done", Types(output)[^1]);
        Assert.Equal("", error);
    }

    [Fact]
    public async Task RunJson_SendsStartupProblemsToStandardError()
    {
        var (exit, output, error) = await Cli(null, "run", Path.Combine(_dir, "missing.etlsql"), "--json");

        Assert.Equal(1, exit);
        Assert.Empty(output);
        Assert.Contains("missing.etlsql", error);
    }

    [Fact]
    public async Task Verbose_StillShowsTheStartupSteps()
    {
        var (_, _, error) = await Cli(null, "run", Script("PRINT 'x';"), "--verbose");

        Assert.Contains("[PROC_START]", error);
        Assert.Contains("[DI_READY]", error);
    }

    [Fact]
    public async Task Doctor_OnACleanWorkstation_HasNothingToWarnAbout()
    {
        // The suite's isolation switch would otherwise supply a database path where none is set.
        var (_, output, _) = await Cli(new()
        {
            ["Orchestrator__DatabasePath"] = "",
            ["ETLSQL_TEST_ISOLATE_DEFAULT_ORCHESTRATOR_DB"] = "",
        }, "doctor", "--json");

        Assert.Equal("N/A", Check(output, "Authorized Hosts").Status);
        Assert.Equal("N/A", Check(output, "Orchestrator History DB").Status);
    }

    [Fact]
    public async Task Doctor_ReportsTheHostListThatIsEnforced()
    {
        var restricted = Check((await Cli(new() { ["Security__AllowedHosts__0"] = "db.example.test" }, "doctor", "--json")).Out, "Authorized Hosts");
        Assert.Equal("OK", restricted.Status);
        Assert.Contains("1", restricted.Detail);

        // A host other machines submit work to should not allow every destination.
        var service = Check((await Cli(new() { ["Orchestrator__ApiKey"] = "synthetic-key" }, "doctor", "--json")).Out, "Authorized Hosts");
        Assert.Equal("WARN", service.Status);
        Assert.Contains("Security:AllowedHosts", service.Detail);
    }

    [Fact]
    public async Task Doctor_WarnsWhenAConfiguredHistoryDatabaseIsMissing()
    {
        var missing = Check((await Cli(null, "doctor", "--json")).Out, "Orchestrator History DB");

        Assert.Equal("WARN", missing.Status);
        Assert.Contains("history.db", missing.Detail);
    }

    [Fact]
    public async Task AHelperThatRunsTooLong_IsStoppedRatherThanAbandoned()
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 60 127.0.0.1")
            : new ProcessStartInfo("sleep", "60");
        var pid = 0;

        var exit = await ETL_SQL.App.EngineRunner.RunHelperAsync(start, TimeSpan.FromMilliseconds(500), started => pid = started.Id);

        Assert.Null(exit);
        Assert.NotEqual(0, pid);
        Assert.DoesNotContain(Process.GetProcesses(), p => p.Id == pid);
    }

    private static (string Status, string Detail) Check(string[] output, string name)
    {
        var check = JsonDocument.Parse(string.Join('\n', output)).RootElement.GetProperty("checks").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == name);
        return (check.GetProperty("status").GetString()!, check.GetProperty("detail").GetString()!);
    }
}
