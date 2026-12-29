using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using Xunit;

namespace ETL_SQL.Tests.Security;

public sealed class LegacyWorkerRetirementGateTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    public void IsRetired_EvaluatesOnlyExplicitOptIn(string? value, bool expected)
    {
        var prev = Environment.GetEnvironmentVariable(LegacyWorkerRetirementGate.EnvironmentVariableName);
        try
        {
            Environment.SetEnvironmentVariable(LegacyWorkerRetirementGate.EnvironmentVariableName, null);
            Assert.Equal(expected, LegacyWorkerRetirementGate.IsRetired(value));
        }
        finally
        {
            Environment.SetEnvironmentVariable(LegacyWorkerRetirementGate.EnvironmentVariableName, prev);
        }
    }

    [Fact]
    public void IsRetired_IsFalseByDefault_WithoutEnvironmentVariable()
    {
        var prev = Environment.GetEnvironmentVariable(LegacyWorkerRetirementGate.EnvironmentVariableName);
        try
        {
            Environment.SetEnvironmentVariable(LegacyWorkerRetirementGate.EnvironmentVariableName, null);
            Assert.False(LegacyWorkerRetirementGate.IsRetired());
        }
        finally
        {
            Environment.SetEnvironmentVariable(LegacyWorkerRetirementGate.EnvironmentVariableName, prev);
        }
    }

    [Theory]
    [InlineData("runner")]
    [InlineData("run")]
    public async Task ChildProcess_WhenLegacyWorkersRetired_RefusesRunnerAndInputsStdin(string mode)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ETL-SQL.exe" : "ETL-SQL");
        Assert.True(File.Exists(exe), $"Expected executable at {exe}");

        var tempDir = Directory.CreateTempSubdirectory("etlsql-retire-").FullName;
        try
        {
            var scriptPath = Path.Combine(tempDir, "noop.sql");
            await File.WriteAllTextAsync(scriptPath, "PRINT 'should-not-run';");

            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
            };
            psi.Environment[LegacyWorkerRetirementGate.EnvironmentVariableName] = "1";
            psi.Environment["Logging__AppLog__Directory"] = Path.Combine(tempDir, "logs");
            if (mode == "runner")
            {
                psi.ArgumentList.Add("runner");
            }
            else
            {
                psi.ArgumentList.Add("run");
                psi.ArgumentList.Add(scriptPath);
                psi.ArgumentList.Add("--no-record");
                psi.ArgumentList.Add("--inputs-stdin");
            }

            using var proc = Process.Start(psi)!;
            proc.StandardInput.Close();
            var stdout = await proc.StandardOutput.ReadToEndAsync();
            var stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            Assert.Equal(LegacyWorkerRetirementGate.RefusalExitCode, proc.ExitCode);
            Assert.Contains(LegacyWorkerRetirementGate.RefusalCode, stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("should-not-run", stdout, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
