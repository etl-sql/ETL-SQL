using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// durable dispatch C1: the assignment carries the job's identity and its committed state
/// as of dispatch with the base revision, in canonical order; both are execution inputs bound by the digest, and the
/// reader refuses a malformed or oversized snapshot before anything runs.
/// </summary>
public sealed partial class WorkerProtocolSecondCorrectionTests
{
    private const string StateJobId = "0123456789abcdef0123456789abcdef";

    private static WorkerJobState SampleState() =>
        WorkerJobState.Create(7, [new("watermark", "2026-12-16"), new("cleared", null), new("Batch", "3")]);

    private WorkerAssignment StateAssignment(string runDirectory, string? jobId = StateJobId, WorkerJobState? state = null)
    {
        var (path, bytes) = WriteScript(runDirectory);
        return Issue(Route(path, bytes) with { JobId = jobId, State = state ?? SampleState() });
    }

    [Fact]
    public void JS_TheAssignmentCarriesTheJobAndItsStateAndTheReaderKeepsThem()
    {
        var assignment = StateAssignment(Path.Combine(_dir, "js-carry", "run"));
        var read = WorkerAssignmentReader.Read(Body(assignment), DateTimeOffset.UtcNow);

        Assert.Equal(StateJobId, read.JobId);
        Assert.Equal(7, read.State!.BaseRevision);
        Assert.Equal([new WorkerJobStateEntry("Batch", "3"), new WorkerJobStateEntry("cleared", null), new WorkerJobStateEntry("watermark", "2026-12-16")],
            read.State.Entries);
        Assert.Equal(WorkerExecutionInputs.Digest(assignment), WorkerExecutionInputs.Digest(read));
    }

    [Fact]
    public void JS_ARunWithoutOrchestrationStateCarriesNulls()
    {
        var (path, bytes) = WriteScript(Path.Combine(_dir, "js-none", "run"));
        var assignment = Issue(Route(path, bytes));
        var body = Json(assignment);

        Assert.Null(body["attempt"]!["jobId"]);
        Assert.True(body.ContainsKey("state"));
        Assert.Null(body["state"]);
        var read = WorkerAssignmentReader.Read(Body(assignment), DateTimeOffset.UtcNow);
        Assert.Null(read.JobId);
        Assert.Null(read.State);
    }

    [Fact]
    public void JS_TheJobAndItsStateAreExecutionInputs()
    {
        var assignment = StateAssignment(Path.Combine(_dir, "js-digest", "run"));
        var digest = WorkerExecutionInputs.Digest(assignment);

        Assert.NotEqual(digest, WorkerExecutionInputs.Digest(assignment with { JobId = "fedcba9876543210fedcba9876543210" }));
        Assert.NotEqual(digest, WorkerExecutionInputs.Digest(assignment with { State = WorkerJobState.Create(8, assignment.State!.Entries) }));
        Assert.NotEqual(digest, WorkerExecutionInputs.Digest(assignment with
        {
            State = WorkerJobState.Create(7, [new("watermark", "2026-12-17"), new("cleared", null), new("Batch", "3")]),
        }));
        Assert.NotEqual(digest, WorkerExecutionInputs.Digest(assignment with
        {
            State = WorkerJobState.Create(7, [new("watermark", "2026-12-16"), new("cleared", ""), new("Batch", "3")]),
        }));
        Assert.NotEqual(digest, WorkerExecutionInputs.Digest(assignment with { State = WorkerJobState.Create(7, []) }));
        Assert.NotEqual(WorkerExecutionInputs.Digest(assignment with { State = null }),
            WorkerExecutionInputs.Digest(assignment with { State = WorkerJobState.Create(0, []) }));
    }

    [Fact]
    public void JS_ACanonicalSnapshotIsOrdinalUniqueAndBounded()
    {
        Assert.Equal(["B", "a", "\U0001F600", "\uFF21"],
            WorkerJobState.Create(0, [new("\uFF21", null), new("a", null), new("\U0001F600", null), new("B", null)]).Entries.Select(e => e.Key));

        Assert.Throws<ArgumentException>(() => WorkerJobState.Create(-1, []));
        Assert.Throws<ArgumentException>(() => WorkerJobState.Create(0, [new("k", "1"), new("k", "2")]));
        Assert.Throws<ArgumentException>(() => WorkerJobState.Create(0, [new("", "1")]));
        Assert.Throws<ArgumentException>(() => WorkerJobState.Create(0, [new(new string('k', WorkerJobState.MaximumKeyLength + 1), "1")]));
        Assert.Throws<ArgumentException>(() => WorkerJobState.Create(0,
            Enumerable.Range(0, WorkerJobState.MaximumEntries + 1).Select(i => new WorkerJobStateEntry($"k{i:D5}", null))));
        var half = new string('v', (int)(WorkerJobState.MaximumBytes / 2));
        Assert.Throws<ArgumentException>(() => WorkerJobState.Create(0, [new("a", half), new("b", half)]));

        Assert.Equal(WorkerJobState.MaximumEntries, WorkerJobState.Create(0,
            Enumerable.Range(0, WorkerJobState.MaximumEntries).Select(i => new WorkerJobStateEntry($"k{i:D5}", null))).Entries.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("dot.ted")]
    [InlineData("ünïcode")]
    public void JS_TheFactoryRefusesAnInvalidJobOrStateWithoutAJob(string? jobId)
    {
        // A state needs a job; a job id must be the store's opaque id in its safe form.
        var refused = Assert.Throws<WorkerAssignmentRefusedException>(() =>
            StateAssignment(Path.Combine(_dir, "js-factory", "run"), jobId));
        Assert.Equal(WorkerAssignmentRefusals.AttemptInvalid, refused.Reason);
    }

    [Fact]
    public void JS_AStoreIdOfAnyFormWithinItsBoundsIsCarriedVerbatim()
    {
        foreach (var id in new[] { "legacy-job_1", "0123456789ABCDEF", new string('a', WorkerJobIds.MaximumLength) })
            Assert.Equal(id, WorkerAssignmentReader.Read(Body(StateAssignment(Path.Combine(_dir, "js-ids", "run"), id)), DateTimeOffset.UtcNow).JobId);

        Assert.Throws<WorkerAssignmentRefusedException>(() =>
            StateAssignment(Path.Combine(_dir, "js-ids-long", "run"), new string('a', WorkerJobIds.MaximumLength + 1)));
    }

    public static TheoryData<string, WorkerRejectionCode> MalformedStates() => new()
    {
        { "no-state-member", WorkerRejectionCode.Syntax },
        { "state-not-object", WorkerRejectionCode.Syntax },
        { "no-job-id-member", WorkerRejectionCode.Syntax },
        { "state-without-job", WorkerRejectionCode.Syntax },
        { "job-id-unsafe", WorkerRejectionCode.Syntax },
        { "job-id-too-long", WorkerRejectionCode.Limits },
        { "no-base-revision", WorkerRejectionCode.Syntax },
        { "negative-base-revision", WorkerRejectionCode.Syntax },
        { "entries-not-array", WorkerRejectionCode.Syntax },
        { "entry-without-value", WorkerRejectionCode.Syntax },
        { "entry-value-number", WorkerRejectionCode.Syntax },
        { "entry-extra-member", WorkerRejectionCode.Syntax },
        { "unordered", WorkerRejectionCode.Syntax },
        { "duplicate", WorkerRejectionCode.Syntax },
        { "empty-key", WorkerRejectionCode.Syntax },
        { "key-too-long", WorkerRejectionCode.Limits },
        { "too-many-entries", WorkerRejectionCode.Limits },
        { "too-many-bytes", WorkerRejectionCode.Limits },
    };

    [Theory]
    [MemberData(nameof(MalformedStates))]
    public void JS_TheReaderRefusesAMalformedOrOversizedSnapshot(string mutation, WorkerRejectionCode expected)
    {
        var assignment = StateAssignment(Path.Combine(_dir, "js-reader", "run"));
        var body = Body(assignment, root =>
        {
            var state = root["state"]!.AsObject();
            var entries = state["entries"]!.AsArray();
            JsonObject Entry(string key, JsonNode? value) => new() { ["key"] = key, ["value"] = value };
            switch (mutation)
            {
                case "no-state-member": root.Remove("state"); break;
                case "state-not-object": root["state"] = 7; break;
                case "no-job-id-member": root["attempt"]!.AsObject().Remove("jobId"); break;
                case "state-without-job": root["attempt"]!["jobId"] = null; break;
                case "job-id-unsafe": root["attempt"]!["jobId"] = "a/b"; break;
                case "job-id-too-long": root["attempt"]!["jobId"] = new string('a', WorkerJobIds.MaximumLength + 1); break;
                case "no-base-revision": state.Remove("baseRevision"); break;
                case "negative-base-revision": state["baseRevision"] = -1; break;
                case "entries-not-array": state["entries"] = "x"; break;
                case "entry-without-value": entries[0]!.AsObject().Remove("value"); break;
                case "entry-value-number": entries[0]!["value"] = 3; break;
                case "entry-extra-member": entries[0]!["extra"] = 1; break;
                case "unordered":
                    state["entries"] = new JsonArray(Entry("b", "1"), Entry("a", "1"));
                    break;
                case "duplicate":
                    state["entries"] = new JsonArray(Entry("a", "1"), Entry("a", "2"));
                    break;
                case "empty-key": state["entries"] = new JsonArray(Entry("", "1")); break;
                case "key-too-long":
                    state["entries"] = new JsonArray(Entry(new string('k', WorkerJobState.MaximumKeyLength + 1), "1"));
                    break;
                case "too-many-entries":
                    state["entries"] = new JsonArray(Enumerable.Range(0, WorkerJobState.MaximumEntries + 1)
                        .Select(i => (JsonNode)Entry($"k{i:D5}", null)).ToArray());
                    break;
                case "too-many-bytes":
                    var half = new string('v', (int)(WorkerJobState.MaximumBytes / 2));
                    state["entries"] = new JsonArray(Entry("a", half), Entry("b", half));
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(mutation));
            }
        });

        var refused = Assert.Throws<WorkerProtocolException>(() => WorkerAssignmentReader.Read(body, DateTimeOffset.UtcNow));
        Assert.Equal(expected, refused.Code);
    }

    [Fact]
    public async Task JS_AWorkerAcceptsAStateBearingAssignment()
    {
        var assignment = StateAssignment(Path.Combine(_dir, "js-accept", "run"));
        Assert.Equal("accepted", (await DriveWorkerAsync(Body(assignment), Bound, Marker(assignment))).Outcome);
    }

    [Fact]
    public async Task JS_AWorkerRefusesAStateTheParentDidNotIssue()
    {
        // The frame's state is bound by the inputs digest: changing one value after issue is a binding mismatch.
        var assignment = StateAssignment(Path.Combine(_dir, "js-tamper", "run"));
        var body = Body(assignment, root => root["state"]!["entries"]![2]!["value"] = "2027-01-01");
        AssertFixedRejection(await DriveWorkerAsync(body, Bound, Marker(assignment)), "W218");
    }
}
