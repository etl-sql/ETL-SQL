using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace ETL_SQL.Tests.Logging;

/// <summary>Runs the real ReportPlayer host and reads everything it writes while serving query parameters.</summary>
public sealed class ReportPlayerRequestLogTests
{
    private const string Report = """
        DECLARE @note STRING INPUT = 'none';
        DECLARE @qty INT INPUT = 1;
        IF @note <> 'none' BEGIN RAISERROR(@note, 10, 1); END
        PRINT 'LOADED_CONTROL';
        SELECT 'A' AS Category, CAST(@qty AS INT) AS Value INTO #d;
        CREATE VISUAL t AS TABLE (SOURCE = (SELECT @note AS Note, Value FROM #d), TITLE = 'T');
        CREATE PAGE Main AS DASHBOARD (STRUCTURE = 'A', MAP ('A' = t));
        """;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task QueryValuesStayOutOfEveryHostLog(bool named, bool verbose)
    {
        var root = Directory.CreateTempSubdirectory("etlsql_player_log_").FullName;
        var output = new StringBuilder();
        using var player = new Process();
        try
        {
            var script = Path.Combine(root, "fixture.rptsql");
            await File.WriteAllTextAsync(script, Report);
            var manifest = Path.Combine(root, "reports.json");
            await File.WriteAllTextAsync(manifest, """{"reports":[{"name":"Synth","path":"fixture.rptsql"}]}""");

            player.StartInfo = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = root,
                ArgumentList = { PlayerAssembly(), "--no-browser" }
            };
            if (named) player.StartInfo.ArgumentList.Add("--manifest");
            player.StartInfo.ArgumentList.Add(named ? manifest : script);
            player.StartInfo.Environment["Logging__AppLog__Directory"] = Path.Combine(root, "applog");
            if (verbose)
            {
                player.StartInfo.Environment["Logging__LogLevel__Default"] = "Trace";
                // A provider-specific override must not bring the raw query back.
                player.StartInfo.Environment["Logging__Console__LogLevel__Microsoft.AspNetCore.Hosting.Diagnostics"] = "Trace";
                player.StartInfo.Environment["Logging__Console__IncludeScopes"] = "true";
            }

            var listening = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Collect(string? line)
            {
                if (line is null) return;
                lock (output) output.AppendLine(line);
                if (line.StartsWith("REPORT_URL=", StringComparison.Ordinal)) listening.TrySetResult(line["REPORT_URL=".Length..].TrimEnd('/'));
            }
            player.OutputDataReceived += (_, e) => Collect(e.Data);
            player.ErrorDataReceived += (_, e) => Collect(e.Data);
            Assert.True(player.Start());
            player.BeginOutputReadLine();
            player.BeginErrorReadLine();

            var url = await listening.Task.WaitAsync(TimeSpan.FromSeconds(60));
            var api = url + (named ? "/reports/Synth" : "") + "/api";
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

            var served = await client.GetStringAsync(api + "/manifest?%40note=SYNTH%20MARK%2F001&other=SYNTHPLAIN002");
            Assert.Contains("SYNTH MARK/001", served, StringComparison.Ordinal); // the request took effect
            await client.GetStringAsync(api + "/refresh"); // re-runs the report and logs @note in a request of its own
            var failed = await client.GetStringAsync(api + "/manifest?%40qty=SYNTHQTY003");
            Assert.Contains("SYNTHQTY003", failed, StringComparison.Ordinal);    // and so did the failing one
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url + "/none?SYNTHBARE004")).StatusCode);
            using var malformed = new StringContent("{\"name\":\"@note\",\"value\":SYNTHPOST005}", Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.InternalServerError, (await client.PostAsync(api + "/parameter?x=SYNTHPLAIN002", malformed)).StatusCode);
            using var valid = new StringContent("{\"name\":\"@note\",\"value\":\"SYNTHPOST005\"}", Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(api + "/parameter", valid)).StatusCode);
            await client.GetStringAsync(api + "/manifest?%40qty=2");
            await client.GetStringAsync(api + "/refresh");
        }
        finally
        {
            try
            {
                player.Kill(entireProcessTree: true);
                await player.WaitForExitAsync();
            }
            catch (InvalidOperationException)
            {
                output.AppendLine("player was not running");
            }
        }

        var logs = output + string.Concat(Directory.GetFiles(Path.Combine(root, "applog")).Select(ReadOpenLog));
        Directory.Delete(root, recursive: true);

        Assert.DoesNotContain("SYNTH", logs.Replace("/reports/Synth", "", StringComparison.Ordinal), StringComparison.Ordinal);
        // Positive control: request logging is on and still names the route, the parameter and the failure.
        Assert.Matches(new Regex(@"GET http://\S+/api/manifest\?%40note=\*{8}&other=\*{8}"), logs);
        Assert.Contains("LOADED_CONTROL", logs, StringComparison.Ordinal);
        Assert.Contains("JsonException", logs, StringComparison.Ordinal);
    }

    private static string PlayerAssembly()
    {
        // tests/<project>/bin/<configuration>/<framework>/ -> src/ETL-SQL.ReportPlayer/bin/<configuration>/<framework>/
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var repository = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        var assembly = Path.Combine(repository, "src", "ETL-SQL.ReportPlayer", "bin", output.Parent!.Name, output.Name, "ETL-SQL-Player.dll");
        Assert.True(File.Exists(assembly), $"ReportPlayer was not built at {assembly}.");
        return assembly;
    }

    /// <summary>The player may still be writing the log.</summary>
    private static string ReadOpenLog(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }
}
