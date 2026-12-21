using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using Xunit;
using Xunit.Abstractions;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// this subsystem, the design contract AT-6 and Q-A5: a protocol worker runs the bytes it verified during
/// admission. The file at the script path is never parsed, hashed or rewritten for that run, so a
/// file changed after admission changes nothing. Synthetic scripts only.
/// </summary>
[Collection(WorkerProcessProtocolCollection.Name)]
public sealed class WorkerVerifiedScriptTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-at-bytes-" + Guid.NewGuid().ToString("N"));
    private readonly IServiceProvider _original = global::ETL_SQL.Program.ServiceProvider;
    private readonly ITestOutputHelper _output;

    public WorkerVerifiedScriptTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
        global::ETL_SQL.Program.ServiceProvider = DependencyInjectionSetup.BuildServiceProvider();
    }

    public void Dispose()
    {
        global::ETL_SQL.Program.ServiceProvider = _original;
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _output.WriteLine($"cleanup: temporary directory kept ({ex.GetType().Name})");
        }
    }

    private const string Valid = "PRINT 'synthetic-verified';\n";
    private const string Invalid = "THIS IS NOT A STATEMENT (;\n";

    private async Task<(int ExitCode, string FileAfter)> RunAsync(string onDisk, string verified)
    {
        var path = Path.Combine(_dir, "job.etlsql");
        await File.WriteAllTextAsync(path, onDisk);
        var context = new CliContext
        {
            Command = "run",
            ScriptFile = new FileInfo(path),
            IsSilentMode = true,
            VerifiedScriptBytes = Encoding.UTF8.GetBytes(verified),
        };
        var exitCode = await EngineRunner.Run(context);
        return (exitCode, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task VerifiedBytesRun_WhatEverTheFileNowHolds()
    {
        var (exitCode, after) = await RunAsync(onDisk: Invalid, verified: Valid);
        Assert.Equal(0, exitCode);
        Assert.Equal(Invalid, after);
    }

    [Fact]
    public async Task VerifiedBytesAreWhatIsParsed_Control()
    {
        // The reverse: a valid file cannot rescue invalid verified bytes.
        var (exitCode, after) = await RunAsync(onDisk: Valid, verified: Invalid);
        Assert.NotEqual(0, exitCode);
        Assert.Equal(Valid, after);
    }

    [Fact]
    public async Task VerifiedBytesRun_IsNotReportedAsMissingWhenTheFileIsGone()
    {
        var path = Path.Combine(_dir, "gone.etlsql");
        var context = new CliContext
        {
            Command = "run",
            ScriptFile = new FileInfo(path),
            IsSilentMode = true,
            VerifiedScriptBytes = Encoding.UTF8.GetBytes(Valid),
        };
        Assert.Equal(0, await EngineRunner.Run(context));
        Assert.False(File.Exists(path));
    }
}
