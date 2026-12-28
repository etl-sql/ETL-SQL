using System;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Tests.Security;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.CredentialAdmission;

[Collection(WorkerIsolationSerialCollection.Name)]
public class QueueFrameTests
{
    [Fact]
    public async Task QueueOnlyFrameReachesRunContext()
    {
        Assert.False(ProcessJobExecutor.HasRunInputs(ProcessJobExecutor.BuildRunInputs(null, null)));
        var inputs = ProcessJobExecutor.BuildRunInputs(null, null, 37);
        Assert.True(ProcessJobExecutor.HasRunInputs(inputs));
        var original = Console.In;
        try
        {
            Console.SetIn(new StringReader(inputs.Serialize()));
            var command = CliOrchestrator.BuildRootCommand(context => Task.FromResult(context.QueueWaitMs));
            Assert.Equal(37, await command.Parse(["run", "fixture.etlsql", "--inputs-stdin"]).InvokeAsync());
        }
        finally
        {
            Console.SetIn(original);
        }
    }

    [Fact]
    public void WarmRequestCarriesWaitPerRun()
    {
        var request = new ETL_SQL.Orchestrator.Execution.WarmRunnerRequest("id", "fixture", null, null, 39, 1);
        var payload = System.Text.Json.JsonSerializer.Serialize(request);
        Assert.Equal(39, System.Text.Json.JsonSerializer.Deserialize<ETL_SQL.App.WarmRunnerRequest>(payload)!.QueueWaitMs);
    }

    [Fact]
    public void AWorkerReceivesTheIdentityOfItsJob()
    {
        var job = ETL_SQL.Core.Data.JobId.New();
        var inputs = ProcessJobExecutor.BuildRunInputs(null, null, jobId: job, jobStateRefused: true, jobName: "Load");
        Assert.True(ProcessJobExecutor.HasRunInputs(inputs));
        Assert.Equal(job, WorkerRunInputs.Parse(inputs.Serialize()).JobId);
        Assert.True(WorkerRunInputs.Parse(inputs.Serialize()).JobStateRefused);
        Assert.Equal("Load", WorkerRunInputs.Parse(inputs.Serialize()).JobName);

        var request = new ETL_SQL.Orchestrator.Execution.WarmRunnerRequest("id", "fixture", null, null, 0, 1, JobId: job, JobStateRefused: true);
        var received = System.Text.Json.JsonSerializer.Deserialize<ETL_SQL.App.WarmRunnerRequest>(
            System.Text.Json.JsonSerializer.Serialize(request))!;
        Assert.Equal((job, true), (received.JobId, received.JobStateRefused));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("1")]
    [InlineData("\" \"")]
    [InlineData("\"a\",\"jobId\":\"b\"")]
    public void RejectsAMalformedJob(string value) =>
        Assert.Throws<InvalidDataException>(() => WorkerRunInputs.Parse("""{"v":1,"variables":{},"jobId":""" + value + "}"));

    [Theory]
    [InlineData("null")]
    [InlineData("\" \"")]
    [InlineData("\"a\",\"jobName\":\"b\"")]
    public void RejectsAMalformedJobName(string value) =>
        Assert.Throws<InvalidDataException>(() => WorkerRunInputs.Parse("""{"v":1,"variables":{},"jobName":""" + value + "}"));

    [Theory]
    [InlineData("false")]
    [InlineData("\"true\"")]
    [InlineData("true,\"jobStateRefused\":true")]
    public void RejectsAMalformedJobStateRule(string value) =>
        Assert.Throws<InvalidDataException>(() => WorkerRunInputs.Parse("""{"v":1,"variables":{},"jobStateRefused":""" + value + "}"));

    [Theory]
    [InlineData(0)]
    [InlineData(42)]
    [InlineData(int.MaxValue)]
    public void RoundTripsSchedulerWait(int wait)
    {
        var frame = WorkerRunInputs.Parse("""{"v":1,"variables":{},"queueWaitMs":""" + wait + "}");
        Assert.Empty(frame.Variables);
        Assert.Null(frame.IdentityKey);
        var expected = wait == 0 ? "" : ",\"queueWaitMs\":" + wait;
        Assert.Equal("""{"v":1,"variables":{}""" + expected + "}", frame.Serialize());
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("2147483648")]
    [InlineData("0.5")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("\"1\"")]
    [InlineData("0,\"queueWaitMs\":1")]
    public void RejectsMalformedWait(string value)
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            WorkerRunInputs.Parse("""{"v":1,"variables":{},"queueWaitMs":""" + value + "}"));
        Assert.Equal(WorkerRunInputs.InvalidPayloadMessage, error.Message);
    }
}
