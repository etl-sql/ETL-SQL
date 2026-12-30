using System.Reflection;
using System.Text.Json;
using ETL_SQL.Core;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Channels;
using ETL_SQL.Orchestrator.Service;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Portal.Tests;

public class WorkerReportTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReportCompletionRequiresWorkerManifest(bool supplied)
    {
        var api = typeof(JobApiEndpoints);
        var type = api.GetNestedType("JobEntry", BindingFlags.NonPublic)!;
        using var cts = new CancellationTokenSource();
        var id = Guid.NewGuid().ToString("N");
        var entry = Activator.CreateInstance(type, id, cts, null, "owner", null)!;
        using var provider = new ServiceCollection().AddSingleton<IScriptExecutor>(new Worker(supplied)).BuildServiceProvider();
        var request = new JobSubmitRequest { ScriptText = "", SessionId = id, Metadata = new() { ["IsReport"] = "true", ["ReportId"] = "worker" } };
        try
        {
            var run = api.GetMethod("RunJobAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
            await (Task)run.Invoke(null, [entry, request,
                new ExecutionIdentity { EffectiveUser = "test", RealUser = "test", IsAdmin = false },
                provider.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, cts.Token])!;
            Assert.Equal(supplied ? "Completed" : "Failed", type.GetProperty("Status")!.GetValue(entry)!.ToString());
            var json = (string?)type.GetProperty("ReportManifestJson")!.GetValue(entry);
            if (!supplied) Assert.Null(json);
            else
            {
                Assert.Contains("Regional sales", json);
                Assert.Equal(["finance"], (IReadOnlyList<string>)type.GetProperty("SharedConnectionDependencies")!.GetValue(entry)!);
            }
        }
        finally
        {
            var path = Path.GetFullPath(Path.Combine("Snapshots", $"report_worker_{id}.snapshot.json"));
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task ReportPipeCarriesManifestAndAliases()
    {
        using var pipe = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.In);
        var inputs = new WorkerRunInputs(new Dictionary<string, string>(), null) { ReportPipe = pipe.GetClientHandleAsString() };
        var parsed = await WorkerRunInputs.ReadAsync(new StringReader(inputs.Serialize()));
        using var writer = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.Out,
            pipe.ClientSafePipeHandle);
        Assert.Equal(inputs.ReportPipe, parsed.ReportPipe);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var read = WorkerReport.ReadAsync(pipe, deadline.Token);
        var report = new WorkerReport(JsonSerializer.SerializeToElement(new { title = "Sales" }), ["finance"]);
        await report.WriteAsync(writer, deadline.Token);
        var received = await read;
        Assert.Equal("Sales", received.Manifest.GetProperty("title").GetString());
        Assert.Equal(["finance"], received.Dependencies);
    }

    [Fact]
    public async Task IncompleteAndOversizedFramesFail()
    {
        using var shortFrame = new MemoryStream(BitConverter.GetBytes(10));
        await Assert.ThrowsAsync<EndOfStreamException>(() => WorkerReport.ReadAsync(shortFrame, CancellationToken.None));
        using var hugeFrame = new MemoryStream(BitConverter.GetBytes(WorkerReport.MaximumBytes + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerReport.ReadAsync(hugeFrame, CancellationToken.None));
    }

    private sealed class Worker(bool supplied) : IScriptExecutor, IReportWorker
    {
        public Task<ScriptExecutionResult> ExecuteTextAsync(string scriptText, string? sessionId = null,
            CancellationToken cancellationToken = default, string? jobName = null, long queueWaitMs = 0,
            ExecutionIdentity? executionIdentity = null) => Task.FromResult(new ScriptExecutionResult(true, 1));

        public Task<(ScriptExecutionResult, WorkerReport?)> ExecuteReportAsync(
            string script, string? sessionId, CancellationToken ct, string? jobName, ExecutionIdentity? identity)
        {
            WorkerReport? report = supplied ? new(JsonSerializer.SerializeToElement(new ETL_SQL.Reporting.ReportManifest { Title = "Regional sales" }), ["finance"]) : null;
            return Task.FromResult((new ScriptExecutionResult(true, 1), report));
        }
    }
}
