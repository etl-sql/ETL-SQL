using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Verifies authorized zero-byte report job assignments, strict job-kind digest binding,
/// rejection of empty non-report/ad-hoc/tampered assignments, and backwards-compatible
/// serialization for ordinary Script assignments.
/// </summary>
public sealed class ReportJobEmptyScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etlsql-report-empty-{Guid.NewGuid():N}");

    public ReportJobEmptyScriptTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private (WorkerIssuanceContext Context, ExecutionIdentity Identity, string ScriptPath, string EnvelopePath, byte[] EnvelopeBytes, string Key) Setup(
        byte[] scriptBytes, bool adHoc = false, string? jobId = "job-report-1", string? jobName = "monthly-report")
    {
        var runDir = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        var scriptPath = Path.Combine(runDir, "job.etlsql");
        File.WriteAllBytes(scriptPath, scriptBytes);
        var key = ProcessCallerIdentityEnvelope.CreateRunKey();
        var identity = new ExecutionIdentity
        {
            EffectiveUser = "user:alice",
            RealUser = "user:alice",
            TenantId = "tenant-a",
            IsAdmin = false,
        };
        var envelope = Encoding.UTF8.GetBytes(ProcessCallerIdentityEnvelope.Create(
            identity, adHoc ? null : jobName, ProcessCallerIdentityEnvelope.ComputeScriptHash(scriptBytes), key));
        var envelopePath = Path.Combine(runDir, "identity.env");
        File.WriteAllBytes(envelopePath, envelope);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Session:Root"] = _root })
            .Build();
        var ctx = new WorkerIssuanceContext
        {
            Policy = EffectiveEnterprisePolicy.Standalone,
            ParentConfiguration = config,
            Layers = [],
        };
        return (ctx, identity, scriptPath, envelopePath, envelope, key);
    }

    [Fact]
    public void ScriptAssignment_OmitsJobKindAndPreservesExistingDigestFormat()
    {
        var now = DateTimeOffset.UtcNow;
        var bytes = "PRINT 'hello';"u8.ToArray();
        var s = Setup(bytes);
        var assignment = WorkerAssignmentFactory.Create(new WorkerRoute
        {
            Scope = WorkerRouteScope.ForTenant("tenant-a"),
            Identity = s.Identity,
            JobName = "monthly-report",
            JobId = "job-script-1",
            JobRevision = 1,
            AttemptId = Guid.NewGuid(),
            OccurrenceId = "occ-1",
            ScriptPath = s.ScriptPath,
            ScriptBytes = bytes,
            EnvelopePath = s.EnvelopePath,
            IdentityKey = s.Key,
            EnvelopeBytes = s.EnvelopeBytes,
        }, s.Context, now);

        var serialized = Encoding.UTF8.GetString(WorkerAssignmentWriter.Serialize(assignment));
        var root = JsonNode.Parse(serialized)!.AsObject();
        Assert.False(root["attempt"]!.AsObject().ContainsKey("jobKind"));

        var parsed = WorkerAssignmentReader.Read(WorkerAssignmentWriter.Serialize(assignment), now);
        Assert.Equal(WorkerJobKind.Script, parsed.JobKind);
        Assert.Equal(
            WorkerExecutionInputs.JobIdentityDigest("monthly-report", 1, false),
            WorkerExecutionInputs.JobIdentityDigest("monthly-report", 1, false, WorkerJobKind.Script));
        Assert.NotEqual(
            WorkerExecutionInputs.JobIdentityDigest("monthly-report", 1, false, WorkerJobKind.Script),
            WorkerExecutionInputs.JobIdentityDigest("monthly-report", 1, false, WorkerJobKind.Report));
    }

    [Fact]
    public void ReportEmptyScriptAssignment_RoundTripsAndBindsJobKindInDigests()
    {
        var now = DateTimeOffset.UtcNow;
        var bytes = Array.Empty<byte>();
        var s = Setup(bytes);
        var assignment = WorkerAssignmentFactory.Create(new WorkerRoute
        {
            Scope = WorkerRouteScope.ForTenant("tenant-a"),
            Identity = s.Identity,
            JobName = "monthly-report",
            JobId = "job-report-1",
            JobRevision = 2,
            JobKind = WorkerJobKind.Report,
            AttemptId = Guid.NewGuid(),
            OccurrenceId = "occ-report-1",
            ScriptPath = s.ScriptPath,
            ScriptBytes = bytes,
            EnvelopePath = s.EnvelopePath,
            IdentityKey = s.Key,
            EnvelopeBytes = s.EnvelopeBytes,
        }, s.Context, now);

        var wire = WorkerAssignmentWriter.Serialize(assignment);
        var parsed = WorkerAssignmentReader.Read(wire, now);
        Assert.Equal(WorkerJobKind.Report, parsed.JobKind);
        Assert.Equal(0, parsed.ScriptLength);
        Assert.Equal(WorkerAssignmentReader.EmptyScriptSha256, parsed.ScriptSha256);
        Assert.Equal(WorkerExecutionInputs.Digest(assignment), WorkerExecutionInputs.Digest(parsed));

        // Tampering jobKind from report -> script MUST break inputsSha256 / reader validation.
        var tampered = JsonNode.Parse(wire)!.AsObject();
        tampered["attempt"]!["jobKind"] = "script";
        Assert.Throws<WorkerProtocolException>(() =>
            WorkerAssignmentReader.Read(Encoding.UTF8.GetBytes(tampered.ToJsonString()), now));

        // Unknown jobKind MUST be rejected with Syntax.
        var unknown = JsonNode.Parse(wire)!.AsObject();
        unknown["attempt"]!["jobKind"] = "maintenance";
        var ex = Assert.Throws<WorkerProtocolException>(() =>
            WorkerAssignmentReader.Read(Encoding.UTF8.GetBytes(unknown.ToJsonString()), now));
        Assert.Equal(WorkerRejectionCode.Syntax, ex.Code);
    }

    [Fact]
    public void EmptyScript_IsRefusedForScriptAndAdHocAndWrongDigestAndIncludes()
    {
        var bytes = Array.Empty<byte>();
        var s = Setup(bytes);

        // Non-report Script job with 0 bytes refused by factory.
        Assert.Throws<WorkerAssignmentRefusedException>(() => WorkerAssignmentFactory.Create(new WorkerRoute
        {
            Scope = WorkerRouteScope.ForTenant("tenant-a"),
            Identity = s.Identity,
            JobName = "ordinary",
            JobId = "job-1",
            JobKind = WorkerJobKind.Script,
            AttemptId = Guid.NewGuid(),
            OccurrenceId = "occ-s",
            ScriptPath = s.ScriptPath,
            ScriptBytes = bytes,
            EnvelopePath = s.EnvelopePath,
            IdentityKey = s.Key,
            EnvelopeBytes = s.EnvelopeBytes,
        }, s.Context, DateTimeOffset.UtcNow));

        // Ad-hoc Report job with 0 bytes refused by factory.
        Assert.Throws<WorkerAssignmentRefusedException>(() => WorkerAssignmentFactory.Create(new WorkerRoute
        {
            Scope = WorkerRouteScope.ForTenant("tenant-a"),
            Identity = s.Identity,
            AdHoc = true,
            JobKind = WorkerJobKind.Report,
            AttemptId = Guid.NewGuid(),
            OccurrenceId = "occ-a",
            ScriptPath = s.ScriptPath,
            ScriptBytes = bytes,
            EnvelopePath = s.EnvelopePath,
            IdentityKey = s.Key,
            EnvelopeBytes = s.EnvelopeBytes,
        }, s.Context, DateTimeOffset.UtcNow));

        // Report job missing JobId refused by factory.
        Assert.Throws<WorkerAssignmentRefusedException>(() => WorkerAssignmentFactory.Create(new WorkerRoute
        {
            Scope = WorkerRouteScope.ForTenant("tenant-a"),
            Identity = s.Identity,
            JobName = "monthly-report",
            JobId = null,
            JobKind = WorkerJobKind.Report,
            AttemptId = Guid.NewGuid(),
            OccurrenceId = "occ-nid",
            ScriptPath = s.ScriptPath,
            ScriptBytes = bytes,
            EnvelopePath = s.EnvelopePath,
            IdentityKey = s.Key,
            EnvelopeBytes = s.EnvelopeBytes,
        }, s.Context, DateTimeOffset.UtcNow));

        // Wire tampering: Report with 0 bytes but non-empty SHA-256 MUST fail reader.
        var now = DateTimeOffset.UtcNow;
        var valid = WorkerAssignmentFactory.Create(new WorkerRoute
        {
            Scope = WorkerRouteScope.ForTenant("tenant-a"),
            Identity = s.Identity,
            JobName = "monthly-report",
            JobId = "job-report-1",
            JobKind = WorkerJobKind.Report,
            AttemptId = Guid.NewGuid(),
            OccurrenceId = "occ-w",
            ScriptPath = s.ScriptPath,
            ScriptBytes = bytes,
            EnvelopePath = s.EnvelopePath,
            IdentityKey = s.Key,
            EnvelopeBytes = s.EnvelopeBytes,
        }, s.Context, now);
        var badDigest = JsonNode.Parse(WorkerAssignmentWriter.Serialize(valid))!.AsObject();
        badDigest["script"]!["sha256"] = Convert.ToHexString(SHA256.HashData("x"u8)).ToLowerInvariant();
        Assert.Throws<WorkerProtocolException>(() =>
            WorkerAssignmentReader.Read(Encoding.UTF8.GetBytes(badDigest.ToJsonString()), now));
    }
}
