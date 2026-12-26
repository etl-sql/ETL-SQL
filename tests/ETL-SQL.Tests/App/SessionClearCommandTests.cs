using System.Diagnostics;
using System.IO;
using Xunit;

namespace ETL_SQL.Tests.App;

public class SessionClearCommandTests
{
    [WindowsFact] // Linux deletes a file that is in use.
    [Trait("Platform", "Windows")]
    public async Task AFileInUse_IsAnErrorWithoutAStackTrace()
    {
        var root = Directory.CreateTempSubdirectory("session-clear-");
        try
        {
            var session = root.CreateSubdirectory("busy");
            var database = Path.Combine(session.FullName, "metadata.db");
            await File.WriteAllTextAsync(database, "db");
            using var held = new FileStream(database, FileMode.Open, FileAccess.Read, FileShare.Read);

            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = root.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            start.Environment["Session__Root"] = root.FullName;
            foreach (var arg in new[] { Path.Combine(AppContext.BaseDirectory, "ETL-SQL.dll"), "session", "clear", "busy" })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token) + await error;
            await process.WaitForExitAsync(timeout.Token);

            Assert.Equal(1, process.ExitCode);
            Assert.Contains("Session 'busy' was not cleared completely", output);
            Assert.DoesNotContain("   at ", output);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
