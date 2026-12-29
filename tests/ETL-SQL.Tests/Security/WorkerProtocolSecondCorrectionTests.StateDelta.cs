using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// durable dispatch C3: the result frame carries the run's job-state delta — keys set and keys removed, with
/// the base revision — canonical and bounded. The parent's reader refuses a malformed or oversized delta, and a run whose
/// changes cannot be reported whole reports failure and no delta.
/// </summary>
public sealed partial class WorkerProtocolSecondCorrectionTests
{
    private static KeyValuePair<string, string?> Change(string key, string? value) => new(key, value);

    [Fact]
    public void C3_ADeltaIsCanonicalAndKeepsEachKeysLastChange()
    {
        var delta = WorkerJobStateDelta.TryCreate(4, [Change("b", "1"), Change("a", "x"), Change("b", null), Change("a", "y"), Change("B", "z")])!;

        Assert.Equal(4, delta.BaseRevision);
        Assert.Equal([new WorkerJobStateEntry("B", "z"), new WorkerJobStateEntry("a", "y")], delta.Set);
        Assert.Equal(["b"], delta.Remove);
        Assert.False(delta.IsEmpty);
        Assert.True(WorkerJobStateDelta.TryCreate(0, [])!.IsEmpty);
    }

    [Fact]
    public void C3_ADeltaBeyondAResultsBoundsCannotBeCreated()
    {
        var half = new string('v', (int)(WorkerJobState.MaximumBytes / 2));
        Assert.Null(WorkerJobStateDelta.TryCreate(0, [Change("a", half), Change("b", half)]));
        Assert.Null(WorkerJobStateDelta.TryCreate(0, Enumerable.Range(0, WorkerJobState.MaximumEntries + 1).Select(i => Change($"k{i:D5}", i % 2 == 0 ? "v" : null))));
        Assert.Null(WorkerJobStateDelta.TryCreate(0, [Change(new string('k', WorkerJobState.MaximumKeyLength + 1), "v")]));
        Assert.Null(WorkerJobStateDelta.TryCreate(0, [Change("", "v")]));
        Assert.Null(WorkerJobStateDelta.TryCreate(-1, []));
        Assert.NotNull(WorkerJobStateDelta.TryCreate(0, Enumerable.Range(0, WorkerJobState.MaximumEntries).Select(i => Change($"k{i:D5}", "v"))));
    }

    [Fact]
    public void C3_TheResultFrameCarriesTheDeltaAndTheReaderKeepsIt()
    {
        var delta = WorkerJobStateDelta.TryCreate(9, [Change("watermark", "2026-12-17"), Change("gone", null)])!;
        var frame = WorkerReportFrame.Result(Guid.NewGuid(), Guid.NewGuid(), 0, null, WorkerAuditReport.Clean, delta);

        var read = WorkerReportFrame.Parse(frame.Serialize());

        Assert.Equal(9, read.State!.BaseRevision);
        Assert.Equal(delta.Set, read.State.Set);
        Assert.Equal(delta.Remove, read.State.Remove);

        var stateless = JsonNode.Parse(WorkerReportFrame.Result(Guid.NewGuid(), Guid.NewGuid(), 0, null, WorkerAuditReport.Clean).Serialize())!.AsObject();
        Assert.True(stateless.ContainsKey("state"));
        Assert.Null(stateless["state"]);
        Assert.Null(WorkerReportFrame.Parse(Encoding.UTF8.GetBytes(stateless.ToJsonString())).State);
    }

    public static TheoryData<string, WorkerRejectionCode> MalformedDeltas() => new()
    {
        { "no-state-member", WorkerRejectionCode.Syntax },
        { "state-not-object", WorkerRejectionCode.Syntax },
        { "no-base-revision", WorkerRejectionCode.Syntax },
        { "no-set", WorkerRejectionCode.Syntax },
        { "no-remove", WorkerRejectionCode.Syntax },
        { "negative-base-revision", WorkerRejectionCode.Syntax },
        { "set-value-null", WorkerRejectionCode.Syntax },
        { "set-entry-extra-member", WorkerRejectionCode.Syntax },
        { "set-unordered", WorkerRejectionCode.Syntax },
        { "set-duplicate", WorkerRejectionCode.Syntax },
        { "remove-not-string", WorkerRejectionCode.Syntax },
        { "remove-unordered", WorkerRejectionCode.Syntax },
        { "set-and-removed", WorkerRejectionCode.Syntax },
        { "empty-key", WorkerRejectionCode.Syntax },
        { "set-key-too-long", WorkerRejectionCode.Limits },
        { "removed-key-too-long", WorkerRejectionCode.Limits },
        { "too-many-keys", WorkerRejectionCode.Limits },
        { "too-many-bytes", WorkerRejectionCode.Limits },
    };

    [Theory]
    [MemberData(nameof(MalformedDeltas))]
    public void C3_TheReaderRefusesAMalformedOrOversizedDelta(string mutation, WorkerRejectionCode expected)
    {
        var delta = WorkerJobStateDelta.TryCreate(3, [Change("a", "1"), Change("c", "2"), Change("r", null)])!;
        var root = JsonNode.Parse(WorkerReportFrame.Result(Guid.NewGuid(), Guid.NewGuid(), 0, null, WorkerAuditReport.Clean, delta).Serialize())!.AsObject();
        var state = root["state"]!.AsObject();
        JsonObject Set(string key, JsonNode? value) => new() { ["key"] = key, ["value"] = value };
        switch (mutation)
        {
            case "no-state-member": root.Remove("state"); break;
            case "state-not-object": root["state"] = new JsonArray(); break;
            case "no-base-revision": state.Remove("baseRevision"); break;
            case "no-set": state.Remove("set"); break;
            case "no-remove": state.Remove("remove"); break;
            case "negative-base-revision": state["baseRevision"] = -1; break;
            case "set-value-null": state["set"]![0]!["value"] = null; break;
            case "set-entry-extra-member": state["set"]![0]!["extra"] = 1; break;
            case "set-unordered": state["set"] = new JsonArray(Set("c", "2"), Set("a", "1")); break;
            case "set-duplicate": state["set"] = new JsonArray(Set("a", "1"), Set("a", "2")); break;
            case "remove-not-string": state["remove"] = new JsonArray(7); break;
            case "remove-unordered": state["remove"] = new JsonArray("s", "r"); break;
            case "set-and-removed": state["remove"] = new JsonArray("a"); break;
            case "empty-key": state["remove"] = new JsonArray(""); break;
            case "set-key-too-long": state["set"] = new JsonArray(Set(new string('k', WorkerJobState.MaximumKeyLength + 1), "1")); break;
            case "removed-key-too-long": state["remove"] = new JsonArray(new string('k', WorkerJobState.MaximumKeyLength + 1)); break;
            case "too-many-keys":
                state["set"] = new JsonArray();
                state["remove"] = new JsonArray(Enumerable.Range(0, WorkerJobState.MaximumEntries + 1).Select(i => (JsonNode)$"k{i:D5}").ToArray());
                break;
            case "too-many-bytes":
                var half = new string('v', (int)(WorkerJobState.MaximumBytes / 2));
                state["set"] = new JsonArray(Set("a", half), Set("b", half));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }

        var refused = Assert.Throws<WorkerProtocolException>(() => WorkerReportFrame.Parse(Encoding.UTF8.GetBytes(root.ToJsonString())));
        Assert.Equal(expected, refused.Code);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task C3_LauncherPreservesOnlyReportedState(bool hasSnapshot, bool succeeds)
    {
        var run = Directory.CreateDirectory(Path.Combine(_dir, "launcher-state", "run"));
        var path = Path.Combine(run.FullName, "job.etlsql");
        var script = hasSnapshot ? "SELECT SET_JOB_STATE('watermark', 'next');" : "SELECT 1 AS Val;";
        var bytes = Encoding.UTF8.GetBytes(succeeds ? script : script + " SELECT 1/0;");
        await File.WriteAllBytesAsync(path, bytes);
        var assignment = Issue(Route(path, bytes) with
        {
            JobId = hasSnapshot ? StateJobId : null,
            State = hasSnapshot ? StorelessState : null
        });
        using var gate = new BlockingGate(true, released: true);
        var outcome = await ColdWorkerLauncher.RunAsync(new ColdWorkerLaunchRequest
        {
            Executable = Hold(WorkerExecutableSelection.Resolve(Bin)),
            Assignment = assignment
        }, gate).WaitAsync(Bound);
        Assert.True(outcome.Observation == ColdWorkerObservation.Completed, outcome.ToString());
        Assert.Equal(succeeds, outcome.ResultExitCode == 0);
        if (!hasSnapshot)
        {
            Assert.Null(outcome.ResultState);
            return;
        }
        var delta = Assert.IsType<WorkerJobStateDelta>(outcome.ResultState);
        Assert.Equal(StorelessState.BaseRevision, delta.BaseRevision);
        Assert.Empty(delta.Remove);
        if (succeeds) Assert.Equal(new WorkerJobStateEntry("watermark", "next"), Assert.Single(delta.Set));
        else Assert.True(delta.IsEmpty);
    }

    private async Task<(WorkerReportFrame Result, string Stderr)> DriveForResultAsync(string name, string script, WorkerJobState? state)
    {
        var runDirectory = Path.Combine(_dir, name, "run");
        Directory.CreateDirectory(runDirectory);
        var path = Path.Combine(runDirectory, "job.etlsql");
        var bytes = Encoding.UTF8.GetBytes(script);
        File.WriteAllBytes(path, bytes);
        var assignment = Issue(Route(path, bytes) with { JobId = state is null ? null : StateJobId, State = state });
        var drive = await DriveWorkerAsync(Body(assignment), Bound, Marker(assignment));
        Assert.Equal(["hello", "accepted", "result"], drive.Frames);
        return (WorkerReportFrame.Parse(drive.Bodies![2]), drive.Stderr);
    }

    [Fact]
    public async Task C3_AWorkerReportsItsRunsChangesAsTheDelta()
    {
        var (result, _) = await DriveForResultAsync("c3-e2e-delta",
            "SELECT SET_JOB_STATE('watermark', '2026-12-17');\nSELECT SET_JOB_STATE('added', 'x');\n", StorelessState);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(4, result.State!.BaseRevision);
        Assert.Equal([new WorkerJobStateEntry("added", "x"), new WorkerJobStateEntry("watermark", "2026-12-17")], result.State.Set);
        Assert.Empty(result.State.Remove);
    }

    [Fact]
    public async Task C3_AFailedRunReportsAnEmptyDeltaAndAStatelessRunNone()
    {
        var (failed, _) = await DriveForResultAsync("c3-e2e-failed",
            "SELECT SET_JOB_STATE('watermark', '2026-12-17');\nSELECT 1/0;\n", StorelessState);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.True(failed.State!.IsEmpty);

        var (stateless, _) = await DriveForResultAsync("c3-e2e-stateless", "SELECT 1 AS Val;\n", null);
        Assert.Equal(0, stateless.ExitCode);
        Assert.Null(stateless.State);
    }

    [Fact]
    public async Task C3_ChangesBeyondAResultsBoundsFailTheRunAndReportNoDelta()
    {
        var size = WorkerJobState.MaximumBytes + 1;
        var (result, stderr) = await DriveForResultAsync("c3-e2e-overflow",
            $"SELECT SET_JOB_STATE('big', REPLICATE('x', {size}));\n", StorelessState);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Null(result.State);
        Assert.Contains("exceed a result's bounds", stderr, StringComparison.Ordinal);
    }
}
