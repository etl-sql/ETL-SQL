using System;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// durable dispatch Q2 execution binding against the real worker.
/// Every failure is a fixed pre-acceptance rejection: hello, one rejected frame, exit 2, nothing executed.
/// </summary>
public sealed partial class WorkerProtocolSecondCorrectionTests
{
    private static byte[] Body(WorkerAssignment assignment, Action<JsonObject>? mutate = null)
    {
        var node = JsonNode.Parse(WorkerAssignmentWriter.Serialize(assignment))!.AsObject();
        mutate?.Invoke(node);
        return Encoding.UTF8.GetBytes(node.ToJsonString());
    }

    private static string Marker(WorkerAssignment assignment) => WorkerLaunchMarker.For(assignment).Format();

    private static JsonObject BindingOf(JsonObject body) => body["binding"]!.AsObject();

    [Fact]
    public async Task Q2_AV3MatchExecutes()
    {
        var host = HostAssignment(Path.Combine(_dir, "q2-host", "run"));
        Assert.Equal("accepted", (await DriveWorkerAsync(Body(host), Bound, Marker(host))).Outcome);
        var tenant = TenantAssignment(Path.Combine(_dir, "q2-tenant", "run"), "synthetic-job", "synthetic-job");
        Assert.Equal("accepted", (await DriveWorkerAsync(Body(tenant), Bound, Marker(tenant))).Outcome);
    }

    // Property 2: the route is selected by the parent's marker; a missing, malformed or lower marker refuses.
    [Fact]
    public async Task Q2_AMissingLaunchMarkerRefuses()
    {
        var assignment = HostAssignment(Path.Combine(_dir, "q2-nomarker", "run"));
        AssertFixedRejection(await DriveWorkerAsync(Body(assignment), Bound, omitMarker: true), "W217");
    }

    [Theory]
    [InlineData("2")]
    [InlineData("garbage")]
    [InlineData("claims-min-2")]
    [InlineData("extra-field")]
    public async Task Q2_AMalformedOrLowerLaunchMarkerRefuses(string variant)
    {
        var assignment = HostAssignment(Path.Combine(_dir, "q2-badmarker-" + variant, "run"));
        var good = Marker(assignment);
        var marker = variant switch
        {
            "claims-min-2" => good.Replace("claims-min=3", "claims-min=2", StringComparison.Ordinal),
            "extra-field" => good + ";tenant=x",
            _ => variant,
        };
        AssertFixedRejection(await DriveWorkerAsync(Body(assignment), Bound, marker), "W217");
    }

    // Property 7 / AST-DD-11: v2 claims under claims-min=3 refuse. The minimum comes from the marker, never the frame.
    [Fact]
    public async Task Q2_V2ClaimsUnderClaimsMinThreeRefuse()
    {
        var assignment = HostAssignment(Path.Combine(_dir, "q2-v2claims", "run"));
        AssertFixedRejection(await DriveWorkerAsync(Body(assignment, b => BindingOf(b)["claimsVersion"] = 2), Bound, Marker(assignment)), "W218");
    }

    // Property 4: each identifier differing from the parent's launch expectation refuses.
    [Theory]
    [InlineData("occurrence")]
    [InlineData("attempt")]
    [InlineData("assignment")]
    [InlineData("job")]
    [InlineData("frame-occurrence")]
    public async Task Q2_AnIdentifierThatDiffersFromTheLaunchMarkerRefuses(string which)
    {
        var assignment = HostAssignment(Path.Combine(_dir, "q2-id-" + which, "run"));
        var expected = WorkerLaunchMarker.For(assignment);
        var marker = which switch
        {
            "occurrence" => expected with { OccurrenceId = "occ-other" },
            "attempt" => expected with { AttemptId = Guid.NewGuid() },
            "assignment" => expected with { AssignmentId = Guid.NewGuid() },
            "job" => expected with { JobSha256 = WorkerExecutionInputs.JobIdentityDigest("other-job", null, adHoc: false) },
            _ => expected,
        };
        var body = which == "frame-occurrence" ? Body(assignment, b => BindingOf(b)["occurrenceId"] = "occ-other") : Body(assignment);
        AssertFixedRejection(await DriveWorkerAsync(body, Bound, marker.Format()), "W218");
    }

    // Property 5: inputs that differ from the bound digest refuse (variables, session, resume).
    [Theory]
    [InlineData("variable")]
    [InlineData("session")]
    [InlineData("resume")]
    public async Task Q2_InputsThatDifferFromTheBoundDigestRefuse(string which)
    {
        var assignment = HostAssignment(Path.Combine(_dir, "q2-inputs-" + which, "run"));
        var body = Body(assignment, b =>
        {
            switch (which)
            {
                case "variable": b["variables"] = new JsonArray(new JsonObject { ["name"] = "@region", ["value"] = "south" }); break;
                case "session": b["session"]!["id"] = "other_session"; break;
                case "resume": b["session"]!["resume"] = true; break;
            }
        });
        AssertFixedRejection(await DriveWorkerAsync(body, Bound, Marker(assignment)), "W218");
    }

    [Fact]
    public async Task Q2_AScriptSubstitutionRefuses()
    {
        var run = Path.Combine(_dir, "q2-script", "run");
        var assignment = HostAssignment(run);
        File.WriteAllText(Path.Combine(run, "job.etlsql"), "SELECT 2 AS Val;\n");
        AssertFixedRejection(await DriveWorkerAsync(Body(assignment), Bound, Marker(assignment)), "W210");
    }

    // An envelope that is valid for the run but is not the bytes the parent bound refuses.
    [Fact]
    public async Task Q2_AnEnvelopeSubstitutionRefuses()
    {
        var run = Path.Combine(_dir, "q2-envelope", "run");
        var assignment = TenantAssignment(run, "synthetic-job", "synthetic-job");
        var identity = new ExecutionIdentity { EffectiveUser = "synthetic-user", RealUser = "synthetic-user", IsAdmin = false, TenantId = "tenant-synthetic-a" };
        var script = File.ReadAllBytes(Path.Combine(run, "job.etlsql"));
        File.WriteAllText(assignment.EnvelopePath!, ProcessCallerIdentityEnvelope.Create(
            identity, "synthetic-job", ProcessCallerIdentityEnvelope.ComputeScriptHash(script), assignment.IdentityKey!) + "\n");
        AssertFixedRejection(await DriveWorkerAsync(Body(assignment), Bound, Marker(assignment)), "W218");
    }

    // Property 3: a scoped run can never be downgraded to unscoped-absent.
    [Fact]
    public async Task Q2_UnscopedAbsentOnAScopedRunRefuses()
    {
        var assignment = TenantAssignment(Path.Combine(_dir, "q2-downgrade", "run"), "synthetic-job", "synthetic-job");
        var body = Body(assignment, b => BindingOf(b)["envelope"] = new JsonObject { ["state"] = WorkerExecutionBindings.StateUnscopedAbsent });
        AssertFixedRejection(await DriveWorkerAsync(body, Bound, Marker(assignment)), "W218");
    }

    // Property 3 at the reader, on its own: unscoped-absent is refused for any run with a tenant or an identity,
    // before the envelope is read (the envelope digest check behind it is a second layer).
    [Theory]
    [InlineData("tenant")]
    [InlineData("identity-on-unscoped")]
    public void Q2_TheReaderRefusesUnscopedAbsentWheneverATenantOrIdentityIsPresent(string which)
    {
        var assignment = which == "tenant"
            ? TenantAssignment(Path.Combine(_dir, "q2-reader-tenant", "run"), "synthetic-job", "synthetic-job")
            : HostAssignment(Path.Combine(_dir, "q2-reader-identity", "run"));
        var body = Body(assignment, b =>
        {
            BindingOf(b)["envelope"] = new JsonObject { ["state"] = WorkerExecutionBindings.StateUnscopedAbsent };
            if (which == "identity-on-unscoped")
            {
                var run = Path.GetDirectoryName(assignment.ScriptPath)!;
                b["identity"] = new JsonObject { ["envelopePath"] = Path.Combine(run, "identity.envelope"), ["identityKey"] = "synthetic-run-key" };
            }
        });
        var refusal = Assert.Throws<WorkerProtocolException>(() => WorkerAssignmentReader.Read(body, DateTimeOffset.UtcNow));
        Assert.Equal(WorkerRejectionCode.Binding, refusal.Code);
    }

    // Properties 5 and 6: the policy consumed must be exactly the bound one, or bound absence must be true absence.
    [Theory]
    [InlineData("staged-but-absent")]
    [InlineData("bound-but-missing")]
    [InlineData("other-bytes")]
    public async Task Q2_APolicyThatDiffersFromTheBindingRefuses(string which)
    {
        var run = Path.Combine(_dir, "q2-policy-" + which, "staging", "run");
        Directory.CreateDirectory(run);
        var policyPath = Path.Combine(run, WorkspacePolicyLoader.FileName);
        var bound = Encoding.UTF8.GetBytes(ValidPolicy);
        WorkerAssignment assignment;
        switch (which)
        {
            case "staged-but-absent":
                File.WriteAllBytes(policyPath, bound);
                assignment = HostAssignment(run);
                break;
            case "bound-but-missing":
                assignment = HostAssignment(run, bound);
                break;
            default:
                // Same length, different bytes, both valid: only the digest tells them apart.
                assignment = HostAssignment(run, Encoding.UTF8.GetBytes(ValidPolicy + " "));
                File.WriteAllBytes(policyPath, Encoding.UTF8.GetBytes(ValidPolicy + "\n"));
                break;
        }
        AssertFixedRejection(await DriveWorkerAsync(Body(assignment), Bound, Marker(assignment)), "W218");
    }

    // Property 6: an unreadable or indeterminate policy path is never treated as absent.
    [Fact]
    public async Task Q2_AnUnreadablePolicyPathIsNeverGovernedAbsence()
    {
        var run = Path.Combine(_dir, "q2-policy-dir", "staging", "run");
        var assignment = HostAssignment(run);
        Directory.CreateDirectory(Path.Combine(run, WorkspacePolicyLoader.FileName));
        AssertFixedRejection(await DriveWorkerAsync(Body(assignment), Bound, Marker(assignment)), "W216");
    }
}
