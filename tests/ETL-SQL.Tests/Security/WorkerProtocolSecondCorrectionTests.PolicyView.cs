using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// PA P5 c3: the frozen enterprise policy view on the wire, its binding (dispatch policy-15 property 5:
/// the exact consumed bytes are hashed before they are parsed), and its installation in the real worker.
/// </summary>
public sealed partial class WorkerProtocolSecondCorrectionTests
{
    private static readonly DateTimeOffset PolicyIssued = DateTimeOffset.UtcNow.AddHours(-1);
    private static readonly string SyntheticPolicyHash = new('a', 64);

    private static EffectiveEnterprisePolicy LiveParent(params (string Key, string? Value)[] values) =>
        new(true, true, WorkerPolicyView.StatusLive, "synthetic-v1", "synthetic source", PolicyIssued, PolicyIssued.AddDays(1),
            PolicyIssued, Document: null, values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase))
        {
            PolicyHash = SyntheticPolicyHash,
        };

    private static EffectiveEnterprisePolicy UnavailableParent() =>
        new(true, false, WorkerPolicyView.StatusUnavailable, null, null, null, null, PolicyIssued, null,
            new Dictionary<string, string?>(), "synthetic diagnostic");

    private WorkerAssignment EnrolledAssignment(string runDirectory, EffectiveEnterprisePolicy parent, string script = "SELECT 1 AS Val;\n")
    {
        Directory.CreateDirectory(runDirectory);
        var path = Path.Combine(runDirectory, "job.etlsql");
        var bytes = Encoding.UTF8.GetBytes(script);
        File.WriteAllBytes(path, bytes);
        return WorkerAssignmentFactory.Create(Route(path, bytes), Context() with { Policy = parent }, DateTimeOffset.UtcNow);
    }

    // ── codec ────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void PV_AViewRoundTripsExactlyAndHasOneSerialization()
    {
        var view = WorkerPolicyProjector.Project(LiveParent(("Security:MaxParallelDegree", "2"), ("Connectors:AllowedTypes:0", "Csv")));
        var reordered = WorkerPolicyProjector.Project(LiveParent(("Connectors:AllowedTypes:0", "Csv"), ("Security:MaxParallelDegree", "2")));

        var bytes = WorkerPolicyView.Serialize(view);
        var parsed = WorkerPolicyView.Parse(bytes);

        Assert.Equal(bytes, WorkerPolicyView.Serialize(reordered));
        Assert.True(parsed.IsWorkerView);
        Assert.True(parsed.IsEnrolled);
        Assert.Null(parsed.Document);
        Assert.Equal((view.Status, view.IsAvailable, view.PolicyVersion, view.PolicyHash, view.IssuedAtUtc, view.ExpiresAtUtc, view.OfflineDeadlineUtc),
            (parsed.Status, parsed.IsAvailable, parsed.PolicyVersion, parsed.PolicyHash, parsed.IssuedAtUtc, parsed.ExpiresAtUtc, parsed.OfflineDeadlineUtc));
        Assert.Equal(view.ConfigurationValues.OrderBy(p => p.Key), parsed.ConfigurationValues.OrderBy(p => p.Key));
        Assert.Equal(bytes, WorkerPolicyView.Serialize(parsed));
    }

    [Fact]
    public void PV_ACachedViewCarriesItsOfflineDeadline()
    {
        var deadline = PolicyIssued.AddHours(8);
        var cached = LiveParent() with { Status = WorkerPolicyView.StatusCached, OfflineDeadlineUtc = deadline };
        Assert.Equal(deadline, WorkerPolicyView.Parse(WorkerPolicyView.Serialize(WorkerPolicyProjector.Project(cached))).OfflineDeadlineUtc);
    }

    [Fact]
    public void PV_SerializeRefusesWhatAWorkerCannotCarry()
    {
        Assert.Throws<InvalidOperationException>(() => WorkerPolicyView.Serialize(LiveParent()));
        Assert.Throws<InvalidOperationException>(() => WorkerPolicyView.Serialize(EffectiveEnterprisePolicy.Standalone with { IsWorkerView = true }));
        var project = (EffectiveEnterprisePolicy parent) => WorkerPolicyView.Serialize(WorkerPolicyProjector.Project(parent));
        Assert.Throws<InvalidOperationException>(() => project(LiveParent() with { Status = "Active" }));
        Assert.Throws<InvalidOperationException>(() => project(LiveParent() with { Status = WorkerPolicyView.StatusCached }));
        Assert.Throws<InvalidOperationException>(() => project(LiveParent() with { ExpiresAtUtc = null }));
    }

    [Theory]
    [InlineData("unknown-member")]
    [InlineData("status-unknown")]
    [InlineData("live-with-deadline")]
    [InlineData("cached-without-deadline")]
    [InlineData("unavailable-with-values")]
    [InlineData("available-without-hash")]
    [InlineData("hash-uppercase")]
    [InlineData("duplicate-key-by-case")]
    [InlineData("value-not-string")]
    [InlineData("not-json")]
    public void PV_ParseRefusesAnyMalformedView(string variant)
    {
        var view = WorkerPolicyProjector.Project(LiveParent(("Security:MaxParallelDegree", "2")));
        var node = JsonNode.Parse(WorkerPolicyView.Serialize(view))!.AsObject();
        switch (variant)
        {
            case "unknown-member": node["document"] = "{}"; break;
            case "status-unknown": node["status"] = "Standalone"; break;
            case "live-with-deadline": node["offlineDeadline"] = node["expiresAt"]!.GetValue<string>(); break;
            case "cached-without-deadline": node["status"] = WorkerPolicyView.StatusCached; break;
            case "unavailable-with-values":
                node["status"] = WorkerPolicyView.StatusUnavailable; node["available"] = false; node["version"] = null; node["hash"] = null;
                node["issuedAt"] = null; node["expiresAt"] = null; break;
            case "available-without-hash": node["hash"] = null; break;
            case "hash-uppercase": node["hash"] = new string('A', 64); break;
            case "duplicate-key-by-case": node["values"]!["security:maxparalleldegree"] = "8"; break;
            case "value-not-string": node["values"]!["Security:MaxParallelDegree"] = 2; break;
            case "not-json": break;
            default: throw new InvalidOperationException(variant);
        }
        var bytes = variant == "not-json" ? Encoding.UTF8.GetBytes("{\"status\":") : Encoding.UTF8.GetBytes(node.ToJsonString());

        Assert.Equal(WorkerRejectionCode.PolicyUnsupported, Assert.Throws<WorkerProtocolException>(() => WorkerPolicyView.Parse(bytes)).Code);
    }

    // ── factory (D-AT2 lifted) ───────────────────────────────────────────────────────────────────

    [Fact]
    public void PV_TheFactoryCarriesTheProjectedViewAndBindsItsBytes()
    {
        var parent = LiveParent(("Security:MaxParallelDegree", "2"), ("SecurityEvents:CollectorEndpoint", "https://collector.invalid"));
        var assignment = EnrolledAssignment(Path.Combine(_dir, "pv-factory", "run"), parent);

        Assert.Equal(WorkerProtocolConstants.PolicyStatusEnrolled, assignment.PolicyStatus);
        var bytes = assignment.PolicyView!;
        Assert.Equal(WorkerExecutionBindings.Sha256(bytes), assignment.Binding.EnterprisePolicySha256);
        Assert.Equal(bytes.LongLength, assignment.Binding.EnterprisePolicyLength);
        var view = WorkerPolicyView.Parse(bytes);
        Assert.Equal("2", view.ConfigurationValues["Security:MaxParallelDegree"]);
        Assert.False(view.ConfigurationValues.ContainsKey("SecurityEvents:CollectorEndpoint"));
        // The governed value reaches the worker's one configuration source as the policy layer.
        var setting = assignment.Configuration.Settings["Security:MaxParallelDegree"];
        Assert.Equal(nameof(WorkerSettingSources.Policy), setting.Source);
    }

    // The policy layer is built from the projected view. Layers are read only at catalog paths, so this also holds
    // because no excluded key is a worker setting: a new catalog entry under an excluded key must fail here first.
    [Fact]
    public void PV_NoExcludedPolicyKeyIsAWorkerSetting()
    {
        foreach (var excluded in WorkerPolicyProjector.ExcludedKeys.Keys)
        {
            Assert.DoesNotContain(WorkerSettingCatalog.Entries.Keys, path => excluded.EndsWith(':')
                ? path.StartsWith(excluded, StringComparison.OrdinalIgnoreCase)
                : string.Equals(path, excluded, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void PV_AStandaloneParentIssuesAStandaloneAssignment()
    {
        var assignment = HostAssignment(Path.Combine(_dir, "pv-standalone", "run"));
        Assert.Equal(WorkerProtocolConstants.PolicyStatusStandalone, assignment.PolicyStatus);
        Assert.Null(assignment.PolicyView);
        Assert.True(assignment.Binding.EnterprisePolicyStandalone);
    }

    [Fact]
    public void PV_TheFactoryRefusesACallerPolicyLayerAndAnExistingWorkerView()
    {
        var (path, bytes) = WriteScript(Path.Combine(_dir, "pv-refusals", "run"));
        var layered = Context() with
        {
            Policy = LiveParent(("Security:MaxParallelDegree", "2")),
            Layers = [WorkerConfigurationLayers.FromValues(WorkerSettingSources.Policy, [new("Security:MaxParallelDegree", "64")])],
        };
        Assert.Equal(WorkerAssignmentRefusals.PolicyUnsupported, Assert.Throws<WorkerAssignmentRefusedException>(() =>
            WorkerAssignmentFactory.Create(Route(path, bytes), layered, DateTimeOffset.UtcNow)).Reason);

        var alreadyProjected = Context() with { Policy = WorkerPolicyProjector.Project(LiveParent()) };
        Assert.Equal(WorkerAssignmentRefusals.PolicyUnsupported, Assert.Throws<WorkerAssignmentRefusedException>(() =>
            WorkerAssignmentFactory.Create(Route(path, bytes), alreadyProjected, DateTimeOffset.UtcNow)).Reason);
    }

    // ── reader ───────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("standalone-with-present-binding", WorkerRejectionCode.Binding)]
    [InlineData("enrolled-with-standalone-binding", WorkerRejectionCode.Binding)]
    [InlineData("bound-length-differs", WorkerRejectionCode.Binding)]
    [InlineData("view-not-base64", WorkerRejectionCode.PolicyUnsupported)]
    [InlineData("view-missing", WorkerRejectionCode.Syntax)]
    public void PV_TheReaderRefusesAViewThatDisagreesWithItsBinding(string variant, WorkerRejectionCode expected)
    {
        var enrolled = Json(EnrolledAssignment(Path.Combine(_dir, "pv-reader-" + variant, "run"), LiveParent(("Security:MaxParallelDegree", "2"))));
        var node = variant == "standalone-with-present-binding" ? Json(HostAssignment(Path.Combine(_dir, "pv-reader-s-" + variant, "run"))) : enrolled;
        switch (variant)
        {
            case "standalone-with-present-binding": node["binding"]!["enterprisePolicy"] = enrolled["binding"]!["enterprisePolicy"]!.DeepClone(); break;
            case "enrolled-with-standalone-binding": node["binding"]!["enterprisePolicy"] = new JsonObject { ["state"] = "standalone" }; break;
            case "bound-length-differs": node["binding"]!["enterprisePolicy"]!["length"] = node["binding"]!["enterprisePolicy"]!["length"]!.GetValue<long>() + 1; break;
            case "view-not-base64": node["policy"]!["view"] = "not base64 !"; break;
            case "view-missing": node["policy"]!.AsObject().Remove("view"); break;
            default: throw new InvalidOperationException(variant);
        }

        Assert.Equal(expected, Assert.Throws<WorkerProtocolException>(() => WorkerAssignmentReader.Read(Bytes(node), DateTimeOffset.UtcNow)).Code);
    }

    // ── the real worker ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task PV_AnEnrolledAssignmentExecutes()
    {
        var assignment = EnrolledAssignment(Path.Combine(_dir, "pv-run-live", "run"), LiveParent(("Security:MaxParallelDegree", "4")));
        var drive = await DriveWorkerAsync(Body(assignment), Bound, Marker(assignment));
        Assert.Equal(["hello", "accepted", "result"], drive.Frames);
        Assert.Equal(0, drive.ExitCode);
    }

    // The installed view governs the run: an enrolled-unavailable view denies a governed operation at the
    // operation boundary, which the same script under a standalone assignment performs.
    [Fact]
    public async Task PV_TheInstalledViewGovernsTheRun()
    {
        const string script = "SET MAX_PARALLEL_DEGREE = 2;\nSELECT 1 AS Val;\n";
        var unavailable = EnrolledAssignment(Path.Combine(_dir, "pv-run-unavailable", "run"), UnavailableParent(), script);
        var denied = await DriveWorkerAsync(Body(unavailable), Bound, Marker(unavailable));
        Assert.Equal(["hello", "accepted", "result"], denied.Frames);
        Assert.NotEqual(0, denied.ExitCode);
        Assert.Contains("Enterprise policy is no longer available.", denied.Stderr, StringComparison.Ordinal);

        var standalone = EnrolledAssignment(Path.Combine(_dir, "pv-run-standalone", "run"), EffectiveEnterprisePolicy.Standalone, script);
        var allowed = await DriveWorkerAsync(Body(standalone), Bound, Marker(standalone));
        Assert.Equal(["hello", "accepted", "result"], allowed.Frames);
        Assert.Equal(0, allowed.ExitCode);
    }

    // Property 5: the view the worker would parse is the bound one, byte for byte; it is hashed before it is read.
    [Theory]
    [InlineData("other-view")]
    [InlineData("same-length-other-bytes")]
    [InlineData("not-a-view")]
    [InlineData("not-a-view-same-length")]
    public async Task PV_AViewThatDiffersFromTheBoundOneRefuses(string variant)
    {
        var assignment = EnrolledAssignment(Path.Combine(_dir, "pv-swap-" + variant, "run"), LiveParent(("Security:MaxParallelDegree", "4")));
        // The "not-a-view" bytes would refuse W212 if they were parsed: W218 shows they were refused unread, on their
        // length or (same length) on their hash.
        var other = variant switch
        {
            "not-a-view-same-length" => Enumerable.Repeat((byte)'x', assignment.PolicyView!.Length).ToArray(),
            "other-view" => WorkerPolicyView.Serialize(WorkerPolicyProjector.Project(LiveParent(("Security:MaxParallelDegree", "64")))),
            "not-a-view" => Encoding.UTF8.GetBytes("{}"),
            _ => WorkerPolicyView.Serialize(WorkerPolicyProjector.Project(LiveParent(("Security:MaxParallelDegree", "8")))),
        };
        if (variant == "same-length-other-bytes") Assert.Equal(assignment.PolicyView!.Length, other.Length);

        var body = Body(assignment, b => b["policy"]!["view"] = Convert.ToBase64String(other));
        AssertFixedRejection(await DriveWorkerAsync(body, Bound, Marker(assignment)), "W218");
    }

    [Fact]
    public async Task PV_ABoundViewThatIsNotAWorkerViewRefuses()
    {
        var assignment = EnrolledAssignment(Path.Combine(_dir, "pv-invalid", "run"), LiveParent(("Security:MaxParallelDegree", "4")));
        var node = JsonNode.Parse(assignment.PolicyView!)!.AsObject();
        node["status"] = "Standalone";
        var invalid = Encoding.UTF8.GetBytes(node.ToJsonString());

        var body = Body(assignment, b =>
        {
            b["policy"]!["view"] = Convert.ToBase64String(invalid);
            BindingOf(b)["enterprisePolicy"]!["sha256"] = WorkerExecutionBindings.Sha256(invalid);
            BindingOf(b)["enterprisePolicy"]!["length"] = invalid.LongLength;
        });
        AssertFixedRejection(await DriveWorkerAsync(body, Bound, Marker(assignment)), "W212");
    }
}
