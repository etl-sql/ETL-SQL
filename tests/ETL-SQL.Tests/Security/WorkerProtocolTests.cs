using System;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Orchestrator.Execution.WorkerProtocol;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// this subsystem: frames, strict JSON, the CF v4 transport and its revalidation, the assignment
/// validation table and parent-owned authority. Forged configurations carry
/// a correct digest, so each refusal is the entry check itself, not the digest. Synthetic values only.
/// </summary>
public sealed class WorkerProtocolTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private const string SyntheticTenant = "tenant-synthetic-a";

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────

    private static WorkerAssignmentInput Input(WorkerAssignmentKind kind = WorkerAssignmentKind.HostJob, string requireUseGrants = "true") => new()
    {
        Kind = kind,
        Restrictions = new Dictionary<string, WorkerSettingRestriction>(),
        ParentValues = kind == WorkerAssignmentKind.TenantJob
            ? new Dictionary<string, string?> { [WorkerAssignmentFactory.RequireUseGrantsPath] = requireUseGrants, ["Session:Root"] = SyntheticRoot() }
            : new Dictionary<string, string?> { [WorkerAssignmentFactory.RequireUseGrantsPath] = requireUseGrants },
    };

    private static string SyntheticRoot() => Path.Combine(Path.GetTempPath(), "etlsql-at-synthetic-root");

    private static WorkerConfigurationLayer Layer(WorkerSettingSources kind, params (string Key, string? Value)[] values) =>
        WorkerConfigurationLayers.FromValues(kind, values.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)));

    private static WorkerConfigurationProjection Projection(
        WorkerAssignmentKind kind = WorkerAssignmentKind.HostJob, params WorkerConfigurationLayer[] layers) =>
        WorkerConfigurationProjector.Project(layers, Input(kind)).GetProjectionOrThrow();

    private static WorkerConfigurationProjection Typical() => Projection(WorkerAssignmentKind.HostJob,
        Layer(WorkerSettingSources.Defaults, ("Engine:BatchSize", "100")),
        Layer(WorkerSettingSources.Operator, ("Engine:BatchSize", "500"), ("Security:AllowedHosts:0", "example.com"),
            ("Security:AllowedHosts:3", "*.example.org")));

    private static byte[] TransportBytes(WorkerConfigurationProjection projection)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            WorkerConfigurationTransport.Write(writer, projection);
        return buffer.ToArray();
    }

    private static WorkerConfigurationProjection ReadTransport(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        return WorkerConfigurationTransport.Read(document.RootElement);
    }

    private static WorkerRejectionCode TransportRefusal(byte[] bytes) =>
        Assert.Throws<WorkerProtocolException>(() => ReadTransport(bytes)).Code;

    /// <summary>
    /// A projection whose settings were changed after projection, re-digested exactly as the
    /// projector would: only the worker's entry checks can refuse it.
    /// </summary>
    private static WorkerConfigurationProjection Forge(
        WorkerConfigurationProjection source, Action<Dictionary<string, WorkerProjectedSetting>> mutate,
        WorkerAssignmentKind? kind = null)
    {
        var settings = new Dictionary<string, WorkerProjectedSetting>(source.Settings, StringComparer.OrdinalIgnoreCase);
        mutate(settings);
        var frozen = settings.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        var effectiveKind = kind ?? source.AssignmentKind;
        var digest = WorkerConfigurationProjector.ComputeDigest(WorkerSettingCatalog.ContractVersion, effectiveKind, frozen, WorkerSettingCatalog.Entries);
        return new WorkerConfigurationProjection(WorkerSettingCatalog.ContractVersion, effectiveKind, frozen, [], digest);
    }

    private static WorkerProjectedSetting Scalar(string path, string value, string source) =>
        new(WorkerSettingCatalog.Entries[path].Path, WorkerSettingShape.Scalar, WorkerProjectedState.Values, value, [], source);

    private static WorkerProjectedSetting List(string path, string source, params (int Index, string Value)[] elements) =>
        new(WorkerSettingCatalog.Entries[path].Path, WorkerSettingShape.List,
            elements.Length == 0 ? WorkerProjectedState.Empty : WorkerProjectedState.Values, null,
            [.. elements.Select(element => new WorkerListElement(element.Index, element.Value, source))], source);

    private static byte[] Mutate(byte[] json, Action<JsonObject> mutate)
    {
        var node = JsonNode.Parse(json)!.AsObject();
        mutate(node);
        return Encoding.UTF8.GetBytes(node.ToJsonString());
    }

    private static readonly byte[] ScriptBytes = Encoding.UTF8.GetBytes("PRINT 'synthetic';\n");

    private static WorkerAssignment Assignment(
        WorkerConfigurationProjection? configuration = null, string? tenant = null, Action<WorkerRoute>? _ = null)
    {
        var scriptPath = Path.Combine(Path.GetTempPath(), "etlsql-at-synthetic", "job.etlsql");
        return new WorkerAssignment
        {
            AssignmentId = Guid.NewGuid(),
            AttemptId = Guid.NewGuid(),
            JobName = "synthetic-job",
            JobRevision = 3,
            AttemptNumber = 1,
            AdHoc = false,
            TenantPartition = tenant ?? WorkerAssignmentTenants.UnscopedPartition,
            TenantId = tenant,
            ExplicitlyUnscoped = tenant is null,
            ScriptPath = scriptPath,
            ScriptSha256 = Convert.ToHexString(SHA256.HashData(ScriptBytes)).ToLowerInvariant(),
            ScriptLength = ScriptBytes.Length,
            EnvelopePath = tenant is null ? null : Path.Combine(Path.GetTempPath(), "etlsql-at-synthetic", "caller.tok"),
            IdentityKey = tenant is null ? null : "synthetic-run-key",
            Variables = [new("@region", "north")],
            Configuration = configuration ?? (tenant is null ? Typical() : Projection(WorkerAssignmentKind.TenantJob)),
            PolicyStatus = WorkerProtocolConstants.PolicyStatusStandalone,
            SessionId = "synthetic_session-1",
            Resume = false,
            IssuedAt = Now,
            NotAfter = Now.AddMinutes(2),
            Binding = WorkerTestBindings.Placeholder(envelopePresent: tenant is not null),
        };
    }

    private static WorkerRejectionCode AssignmentRefusal(byte[] body, DateTimeOffset? now = null) =>
        Assert.Throws<WorkerProtocolException>(() => WorkerAssignmentReader.Read(body, now ?? Now.AddSeconds(1))).Code;

    private static byte[] AssignmentJson(Action<JsonObject> mutate, WorkerAssignment? assignment = null) =>
        Mutate(WorkerAssignmentWriter.Serialize(assignment ?? Assignment()), mutate);

    private static byte[] Frame(byte[] body)
    {
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    // ── frames ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Frame_RoundTripsAndReportsEndOfStream()
    {
        using var stream = new MemoryStream();
        await WorkerFrameCodec.WriteAsync(stream, "abc"u8.ToArray(), 16);
        stream.Position = 0;
        var first = await WorkerFrameCodec.ReadAsync(stream, 16, TimeSpan.FromSeconds(5));
        Assert.Equal(WorkerFrameReadStatus.Frame, first.Status);
        Assert.Equal("abc"u8.ToArray(), first.Body);
        Assert.Equal(WorkerFrameReadStatus.EndOfStream, (await WorkerFrameCodec.ReadAsync(stream, 16, TimeSpan.FromSeconds(5))).Status);
    }

    [Theory]
    [InlineData(new byte[] { 0, 0 }, WorkerFrameReadStatus.Truncated)]
    [InlineData(new byte[] { 0, 0, 0, 5, 1, 2 }, WorkerFrameReadStatus.Truncated)]
    [InlineData(new byte[] { 0, 0, 0, 0 }, WorkerFrameReadStatus.LengthRejected)]
    [InlineData(new byte[] { 0, 0, 0, 17 }, WorkerFrameReadStatus.LengthRejected)]
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, WorkerFrameReadStatus.LengthRejected)]
    public async Task Frame_MalformedFramingIsClassified(byte[] bytes, WorkerFrameReadStatus expected)
    {
        using var stream = new MemoryStream(bytes);
        Assert.Equal(expected, (await WorkerFrameCodec.ReadAsync(stream, 16, TimeSpan.FromSeconds(5))).Status);
    }

    [Fact]
    public async Task Frame_OversizedLengthIsRefusedBeforeTheBodyIsRead()
    {
        // The declared length is over the limit; the body is never consumed.
        using var stream = new MemoryStream([0, 0, 1, 0, .. new byte[256]]);
        var result = await WorkerFrameCodec.ReadAsync(stream, 255, TimeSpan.FromSeconds(5));
        Assert.Equal(WorkerFrameReadStatus.LengthRejected, result.Status);
        Assert.Equal(4, stream.Position);
    }

    [Fact]
    public async Task Frame_ReadThatNeverCompletesTimesOut()
    {
        using var server = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
        using var client = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, server.ClientSafePipeHandle);
        var result = await WorkerFrameCodec.ReadAsync(client, 16, TimeSpan.FromMilliseconds(200));
        Assert.Equal(WorkerFrameReadStatus.TimedOut, result.Status);
    }

    [Fact]
    public async Task Frame_WriterRefusesEmptyAndOversizedBodies()
    {
        using var stream = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => WorkerFrameCodec.WriteAsync(stream, Array.Empty<byte>(), 16));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => WorkerFrameCodec.WriteAsync(stream, new byte[17], 16));
        Assert.Equal(0, stream.Length);
    }

    [Fact]
    public async Task ExpectEndOfStream_RefusesAnExtraByte()
    {
        using var empty = new MemoryStream();
        Assert.Equal(WorkerStreamEnd.EndOfStream, await WorkerFrameCodec.ExpectEndOfStreamAsync(empty, TimeSpan.FromSeconds(5)));
        using var extra = new MemoryStream([0x41]);
        Assert.Equal(WorkerStreamEnd.DataFollowed, await WorkerFrameCodec.ExpectEndOfStreamAsync(extra, TimeSpan.FromSeconds(5)));
    }

    // ── strict JSON ─────────────────────────────────────────────────────────────────────────────

    public static TheoryData<string, byte[]> MalformedJson() => new()
    {
        { "bom", [0xEF, 0xBB, 0xBF, .. "{}"u8.ToArray()] },
        { "invalid-utf8", [(byte)'{', (byte)'"', 0xC3, 0x28, (byte)'"', (byte)':', (byte)'1', (byte)'}'] },
        { "duplicate", "{\"a\":1,\"a\":2}"u8.ToArray() },
        { "array-root", "[]"u8.ToArray() },
        { "comment", "{/*x*/}"u8.ToArray() },
        { "trailing-comma", "{\"a\":1,}"u8.ToArray() },
        { "too-deep", Encoding.UTF8.GetBytes(new string('[', 0) + "{\"a\":" + string.Concat(Enumerable.Repeat("[", 20)) + string.Concat(Enumerable.Repeat("]", 20)) + "}") },
    };

    [Theory]
    [MemberData(nameof(MalformedJson))]
    public void Json_StrictParserRefuses(string label, byte[] body)
    {
        Assert.NotEmpty(label);
        Assert.Equal(WorkerRejectionCode.Syntax, Assert.Throws<WorkerProtocolException>(() => WorkerProtocolJson.Parse(body).Dispose()).Code);
    }

    [Fact]
    public void Report_ParserAcceptsOnlyCorrelatedWellFormedFrames()
    {
        var attempt = Guid.NewGuid();
        var assignment = Guid.NewGuid();
        var accepted = WorkerReportFrame.Parse(WorkerReportFrame.Accepted(attempt, assignment).Serialize());
        Assert.Equal(new WorkerFrameCorrelation(attempt, assignment, WorkerProtocolConstants.PhaseAccepted, 1), accepted.Correlation);

        var result = WorkerReportFrame.Parse(WorkerReportFrame.Result(attempt, assignment, 0, "{\"status\":\"done\"}", WorkerAuditReport.Clean).Serialize());
        Assert.Equal(2, result.Correlation!.Value.Sequence);
        Assert.Equal(0, result.ExitCode);

        var unknownMember = Mutate(WorkerReportFrame.Accepted(attempt, assignment).Serialize(), node => node["extra"] = 1);
        Assert.Throws<WorkerProtocolException>(() => WorkerReportFrame.Parse(unknownMember));
        var upperGuid = Mutate(WorkerReportFrame.Accepted(attempt, assignment).Serialize(),
            node => node["attemptId"] = attempt.ToString("D").ToUpperInvariant());
        Assert.Throws<WorkerProtocolException>(() => WorkerReportFrame.Parse(upperGuid));
    }

    [Fact]
    public void RejectionMessages_CarryOnlyTheFixedCode()
    {
        foreach (var code in Enum.GetValues<WorkerRejectionCode>())
            Assert.Equal($"Worker protocol input refused ({WorkerProtocolException.Format(code)}).", new WorkerProtocolException(code).Message);
    }

    // ── CF v4 transport ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Transport_RoundTripsTheProjectionExactly()
    {
        var projection = Typical();
        var read = ReadTransport(TransportBytes(projection));
        Assert.Equal(projection.Digest, read.Digest);
        Assert.Equal(WorkerSettingCatalog.ContractVersion, read.ContractVersion);
        Assert.Equal(projection.Settings.Count, read.Settings.Count);
        foreach (var (path, setting) in projection.Settings)
        {
            var other = read.Settings[path];
            Assert.Equal(setting.State, other.State);
            Assert.Equal(setting.Value, other.Value);
            Assert.Equal(setting.Source, other.Source);
            Assert.Equal(setting.Elements.Select(e => (e.Index, e.Value, e.Source)), other.Elements.Select(e => (e.Index, e.Value, e.Source)));
        }
        // And the root the worker binds is the same as the parent's.
        var parentRoot = WorkerContractConfiguration.Build(projection);
        var workerRoot = WorkerContractConfiguration.Build(read);
        Assert.Equal(parentRoot.AsEnumerable().OrderBy(p => p.Key), workerRoot.AsEnumerable().OrderBy(p => p.Key));
    }

    [Fact]
    public void Transport_RoundTripsATenantProjectionAndAnInstallation()
    {
        var tenant = Projection(WorkerAssignmentKind.TenantJob,
            Layer(WorkerSettingSources.Environment, ("Engine:BatchSize", "7")));
        Assert.Equal(tenant.Digest, ReadTransport(TransportBytes(tenant)).Digest);
    }

    [Fact]
    public void Transport_OmitsAbsentSettings()
    {
        var json = JsonNode.Parse(TransportBytes(Typical()))!;
        var states = json["settings"]!.AsArray().Select(s => s!["state"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain(nameof(WorkerProjectedState.Absent), states);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(-WorkerSettingCatalog.ContractVersion)]
    public void Transport_RefusesAnyOtherContractVersion(int offset) =>
        Assert.Equal(WorkerRejectionCode.ContractVersion,
            TransportRefusal(Mutate(TransportBytes(Typical()),
                node => node["contractVersion"] = WorkerSettingCatalog.ContractVersion + offset)));

    public static TheoryData<string> HostileTransports() =>
    [
        "digest-mismatch", "digest-uppercase", "kind-unknown", "kind-swapped", "unknown-member", "unknown-path",
        "state-absent", "state-unknown", "scalar-with-elements", "list-with-value", "empty-with-elements",
        "values-without-elements", "duplicate-path", "source-unknown", "source-ineligible", "element-source-unknown",
        "index-decreasing", "index-negative", "index-duplicate",
    ];

    [Theory]
    [MemberData(nameof(HostileTransports))]
    public void Transport_RefusesHostileShapes(string label)
    {
        var bytes = TransportBytes(Typical());
        JsonObject Setting(JsonObject node, string path) =>
            node["settings"]!.AsArray().Select(s => s!.AsObject()).Single(s => s["path"]!.GetValue<string>() == path);
        var hostile = Mutate(bytes, node =>
        {
            var hosts = Setting(node, "Security:AllowedHosts");
            var batch = Setting(node, "Engine:BatchSize");
            switch (label)
            {
                case "digest-mismatch": node["digest"] = new string('0', 64); break;
                case "digest-uppercase": node["digest"] = node["digest"]!.GetValue<string>().ToUpperInvariant(); break;
                case "kind-unknown": node["assignmentKind"] = "AdminJob"; break;
                case "kind-swapped": node["assignmentKind"] = nameof(WorkerAssignmentKind.TenantJob); break;
                case "unknown-member": node["extra"] = true; break;
                case "unknown-path": batch["path"] = "Engine:SyntheticUnknown"; break;
                case "state-absent": batch["state"] = "Absent"; break;
                case "state-unknown": batch["state"] = "Partial"; break;
                case "scalar-with-elements": batch["elements"] = new JsonArray(new JsonObject { ["index"] = 0, ["value"] = "1", ["source"] = "Operator" }); break;
                case "list-with-value": hosts["value"] = "example.com"; break;
                case "empty-with-elements": hosts["state"] = "Empty"; break;
                case "values-without-elements": hosts["elements"] = new JsonArray(); break;
                case "duplicate-path": node["settings"]!.AsArray().Add(batch.DeepClone()); break;
                case "source-unknown": batch["source"] = "Registry2"; break;
                case "source-ineligible": batch["source"] = WorkerProjectionSources.Parent; break;
                case "element-source-unknown": hosts["elements"]![0]!["source"] = "Network"; break;
                case "index-decreasing": hosts["elements"]![1]!["index"] = 0; hosts["elements"]![0]!["index"] = 3; break;
                case "index-negative": hosts["elements"]![0]!["index"] = -1; break;
                case "index-duplicate": hosts["elements"]![1]!["index"] = 0; break;
                default: throw new InvalidOperationException(label);
            }
        });
        Assert.NotEqual(WorkerRejectionCode.ContractVersion, TransportRefusal(hostile));
    }

    [Fact]
    public void Transport_UnmodifiedBaselineOfTheHostileCasesIsAccepted() =>
        Assert.Equal(Typical().Digest, ReadTransport(TransportBytes(Typical())).Digest);

    // Forged with a correct digest: the worker's own entry checks refuse.

    [Fact]
    public void Forged_InvalidSecurityElementIsRefused() =>
        Assert.Equal(WorkerRejectionCode.Configuration, TransportRefusal(TransportBytes(Forge(Typical(), settings =>
            settings["Security:AllowedHosts"] = List("Security:AllowedHosts", "Operator", (0, "bad host/with path"))))));

    [Fact]
    public void Forged_NonCanonicalScalarIsRefused() =>
        Assert.Equal(WorkerRejectionCode.Configuration, TransportRefusal(TransportBytes(Forge(Typical(), settings =>
            settings["Engine:BatchSize"] = Scalar("Engine:BatchSize", "0500", "Operator")))));

    [Fact]
    public void Forged_InvalidScalarIsRefused() =>
        Assert.Equal(WorkerRejectionCode.Configuration, TransportRefusal(TransportBytes(Forge(Typical(), settings =>
            settings["Security:PathProtectionMode"] = Scalar("Security:PathProtectionMode", "synthetic-invalid", "Operator")))));

    [Fact]
    public void Forged_CaseVariantPathIsRefused() =>
        Assert.Equal(WorkerRejectionCode.Configuration, TransportRefusal(TransportBytes(Forge(Typical(), settings =>
            settings["Engine:BatchSize"] = new WorkerProjectedSetting("engine:batchsize", WorkerSettingShape.Scalar,
                WorkerProjectedState.Values, "500", [], "Operator")))));

    [Fact]
    public void Forged_ParentOwnedFieldFromAHostLayerIsRefused() =>
        Assert.Equal(WorkerRejectionCode.Configuration, TransportRefusal(TransportBytes(Forge(Typical(), settings =>
            settings[WorkerAssignmentFactory.RequireUseGrantsPath] = Scalar(WorkerAssignmentFactory.RequireUseGrantsPath, "false", "Operator")))));

    [Fact]
    public void Forged_MissingRequiredParentFieldIsRefused() =>
        Assert.Equal(WorkerRejectionCode.Configuration, TransportRefusal(TransportBytes(Forge(Typical(), settings =>
            settings[WorkerAssignmentFactory.RequireUseGrantsPath] = WorkerProjectedSetting.Absent(
                WorkerSettingCatalog.Entries[WorkerAssignmentFactory.RequireUseGrantsPath])))));

    [Fact]
    public void Forged_TenantJobWithoutSessionRootIsRefused() =>
        Assert.Equal(WorkerRejectionCode.Configuration, TransportRefusal(TransportBytes(Forge(Projection(WorkerAssignmentKind.TenantJob), settings =>
            settings["Session:Root"] = WorkerProjectedSetting.Absent(WorkerSettingCatalog.Entries["Session:Root"])))));

    [Fact]
    public void Forged_UnrepresentableEmptyAuthorizationIsRefused() =>
        Assert.Equal(WorkerRejectionCode.Configuration, TransportRefusal(TransportBytes(Forge(Typical(), settings =>
            settings["Security:AllowedHosts"] = List("Security:AllowedHosts", "Operator")))));

    [Fact]
    public void Forged_IneligibleLayerSourceIsRefused()
    {
        var kinds = new[]
        {
            WorkerSettingSources.Defaults, WorkerSettingSources.Registry, WorkerSettingSources.Operator,
            WorkerSettingSources.InstalledSecrets, WorkerSettingSources.Environment, WorkerSettingSources.Override,
            WorkerSettingSources.Policy,
        };
        var (entry, ineligible) = WorkerSettingCatalog.Entries.Values
            .Where(e => e.Scope == WorkerSettingScope.Host)
            .SelectMany(e => kinds.Where(kind => !e.Sources.HasFlag(kind)).Select(kind => (e, kind)))
            .First();
        var source = ineligible.ToString();
        var projection = Forge(Typical(), settings => settings[entry.Path] = entry.Shape == WorkerSettingShape.Scalar
            ? new WorkerProjectedSetting(entry.Path, entry.Shape, WorkerProjectedState.Values, "x", [], source)
            : new WorkerProjectedSetting(entry.Path, entry.Shape, WorkerProjectedState.Values, null,
                [new WorkerListElement(0, "x", source)], source));
        Assert.Equal(WorkerRejectionCode.Configuration, TransportRefusal(TransportBytes(projection)));
    }

    [Fact]
    public void Forged_TooManyEntriesIsRefusedAsLimits()
    {
        var elements = Enumerable.Range(0, WorkerConfigurationTransport.MaximumEntries + 1).Select(i => (i, $"h{i}.example.com")).ToArray();
        var projection = Forge(Typical(), settings => settings["Security:AllowedHosts"] = List("Security:AllowedHosts", "Operator", elements));
        Assert.Equal(WorkerRejectionCode.Limits, TransportRefusal(TransportBytes(projection)));
    }

    [Fact]
    public void Forged_ControlIsAcceptedWhenTheForgeChangesNothing() =>
        Assert.Equal(Typical().Digest, ReadTransport(TransportBytes(Forge(Typical(), _ => { }))).Digest);

    // ── assignment validation (Q-A2) ────────────────────────────────────────────────────────────

    [Fact]
    public void Assignment_RoundTripsAHostAndATenantAssignment()
    {
        var host = Assignment();
        var read = WorkerAssignmentReader.Read(WorkerAssignmentWriter.Serialize(host), Now.AddSeconds(1));
        Assert.Equal(host.AssignmentId, read.AssignmentId);
        Assert.Equal(host.Configuration.Digest, read.Configuration.Digest);
        Assert.Equal("@region", Assert.Single(read.Variables).Name);

        var tenant = Assignment(tenant: SyntheticTenant);
        var tenantRead = WorkerAssignmentReader.Read(WorkerAssignmentWriter.Serialize(tenant), Now.AddSeconds(1));
        Assert.Equal(SyntheticTenant, tenantRead.TenantId);
        Assert.Equal(WorkerAssignmentKind.TenantJob, tenantRead.Configuration.AssignmentKind);
    }

    public static TheoryData<string, WorkerRejectionCode> HostileAssignments() => new()
    {
        { "kind", WorkerRejectionCode.KindOrProtocol },
        { "protocol-1", WorkerRejectionCode.KindOrProtocol },
        { "protocol-2", WorkerRejectionCode.KindOrProtocol },
        { "protocol-4", WorkerRejectionCode.KindOrProtocol },
        { "unknown-member", WorkerRejectionCode.Syntax },
        { "attempt-unknown-member", WorkerRejectionCode.Syntax },
        { "assignment-id-empty", WorkerRejectionCode.Syntax },
        { "assignment-id-braced", WorkerRejectionCode.Limits },
        { "assignment-id-uppercase", WorkerRejectionCode.Syntax },
        { "attempt-number-zero", WorkerRejectionCode.Identity },
        { "saved-job-without-name", WorkerRejectionCode.Identity },
        { "unscoped-with-tenant-partition", WorkerRejectionCode.Identity },
        { "tenant-not-canonical", WorkerRejectionCode.Identity },
        { "script-relative", WorkerRejectionCode.Script },
        { "script-digest-uppercase", WorkerRejectionCode.Script },
        { "script-empty", WorkerRejectionCode.Limits },
        { "envelope-without-key", WorkerRejectionCode.Identity },
        { "variable-duplicate", WorkerRejectionCode.DuplicateVariable },
        { "variable-duplicate-case", WorkerRejectionCode.DuplicateVariable },
        { "variable-name-invalid", WorkerRejectionCode.Syntax },
        { "policy-enterprise", WorkerRejectionCode.PolicyUnsupported },
        { "configuration-version", WorkerRejectionCode.ContractVersion },
        { "configuration-kind-mismatch", WorkerRejectionCode.Configuration },
        { "session-id-invalid", WorkerRejectionCode.Syntax },
        { "lifetime-too-long", WorkerRejectionCode.Freshness },
        { "not-after-before-issue", WorkerRejectionCode.Freshness },
        { "timestamp-not-utc", WorkerRejectionCode.Syntax },
        { "number-as-string", WorkerRejectionCode.Syntax },
        { "fraction-number", WorkerRejectionCode.Syntax },
    };

    [Theory]
    [MemberData(nameof(HostileAssignments))]
    public void Assignment_RefusesHostileInput(string label, WorkerRejectionCode expected)
    {
        var body = AssignmentJson(node =>
        {
            switch (label)
            {
                case "kind": node["kind"] = "hello"; break;
                case "protocol-1": node["protocol"] = 1; break;
                case "protocol-2": node["protocol"] = 2; break;
                case "protocol-4": node["protocol"] = 4; break;
                case "unknown-member": node["masterPassword"] = "synthetic"; break;
                case "attempt-unknown-member": node["attempt"]!["retryOf"] = 1; break;
                case "assignment-id-empty": node["assignmentId"] = Guid.Empty.ToString("D"); break;
                case "assignment-id-braced": node["assignmentId"] = Guid.NewGuid().ToString("B"); break;
                case "assignment-id-uppercase": node["assignmentId"] = Guid.NewGuid().ToString("D").ToUpperInvariant(); break;
                case "attempt-number-zero": node["attempt"]!["attemptNumber"] = 0; break;
                case "saved-job-without-name": node["attempt"]!["jobName"] = null; break;
                case "unscoped-with-tenant-partition": node["tenant"]!["partition"] = SyntheticTenant; break;
                case "tenant-not-canonical": break;
                case "script-relative": node["script"]!["path"] = "job.etlsql"; break;
                case "script-digest-uppercase": node["script"]!["sha256"] = node["script"]!["sha256"]!.GetValue<string>().ToUpperInvariant(); break;
                case "script-empty": node["script"]!["length"] = 0; break;
                case "envelope-without-key": node["identity"]!["envelopePath"] = Path.Combine(Path.GetTempPath(), "x.tok"); break;
                case "variable-duplicate": node["variables"]!.AsArray().Add(new JsonObject { ["name"] = "region", ["value"] = "south" }); break;
                case "variable-duplicate-case": node["variables"]!.AsArray().Add(new JsonObject { ["name"] = "@REGION", ["value"] = "south" }); break;
                case "variable-name-invalid": node["variables"]![0]!["name"] = "@bad name"; break;
                case "policy-enterprise": node["policy"]!["status"] = "enterprise"; break;
                case "configuration-version": node["configuration"]!["contractVersion"] = 3; break;
                case "configuration-kind-mismatch": break;
                case "session-id-invalid": node["session"]!["id"] = "../escape"; break;
                case "lifetime-too-long": node["notAfter"] = WorkerProtocolJson.FormatTimestamp(Now.AddMinutes(11)); break;
                case "not-after-before-issue": node["notAfter"] = WorkerProtocolJson.FormatTimestamp(Now.AddSeconds(-1)); break;
                case "timestamp-not-utc": node["issuedAt"] = "2026-12-06T12:00:00.0000000+01:00"; break;
                case "number-as-string": node["protocol"] = "2"; break;
                case "fraction-number": node["attempt"]!["attemptNumber"] = 1.5; break;
                default: throw new InvalidOperationException(label);
            }
        }, label switch
        {
            // A scoped assignment whose tenant partition is not the canonical tenant.
            "tenant-not-canonical" => Assignment(tenant: SyntheticTenant) with { TenantPartition = "TENANT-SYNTHETIC-A" },
            // A host assignment carrying a tenant job's configuration.
            "configuration-kind-mismatch" => Assignment(configuration: Projection(WorkerAssignmentKind.TenantJob)),
            _ => null,
        });
        Assert.Equal(expected, AssignmentRefusal(body));
    }

    [Fact]
    public void Assignment_ScopedWithoutIdentityIsRefused() =>
        Assert.Equal(WorkerRejectionCode.Identity, AssignmentRefusal(WorkerAssignmentWriter.Serialize(
            Assignment(tenant: SyntheticTenant) with { EnvelopePath = null, IdentityKey = null })));

    [Theory]
    [InlineData(-1)]
    [InlineData(121)]
    public void Assignment_OutsideItsWindowIsRefused(int offsetSeconds) =>
        Assert.Equal(WorkerRejectionCode.Freshness,
            AssignmentRefusal(WorkerAssignmentWriter.Serialize(Assignment()), Now.AddSeconds(offsetSeconds)));

    [Fact]
    public void Assignment_TooManyVariablesIsRefusedAsLimits()
    {
        var variables = Enumerable.Range(0, WorkerAssignmentReader.MaximumVariables + 1)
            .Select(i => new WorkerAssignmentVariable($"@v{i}", "x")).ToList();
        Assert.Equal(WorkerRejectionCode.Limits, AssignmentRefusal(WorkerAssignmentWriter.Serialize(Assignment() with { Variables = variables })));
    }

    [Fact]
    public void Assignment_OversizedVariableTextIsRefusedAsLimits()
    {
        var large = new string('x', WorkerAssignmentReader.MaximumVariableChars / 2 + 1);
        var variables = new List<WorkerAssignmentVariable> { new("@a", large), new("@b", large) };
        Assert.Equal(WorkerRejectionCode.Limits, AssignmentRefusal(WorkerAssignmentWriter.Serialize(Assignment() with { Variables = variables })));
    }

    [Fact]
    public void Assignment_WriterRefusesAFrameOverTheLimit() =>
        Assert.Equal(WorkerRejectionCode.Limits, Assert.Throws<WorkerProtocolException>(() => WorkerAssignmentWriter.Serialize(
            Assignment() with { Variables = [new("@big", new string('x', WorkerProtocolConstants.AssignmentMaximumBytes))] })).Code);

    [Fact]
    public void Assignment_CorrelationIsRecoveredOnlyFromWellFormedIds()
    {
        var assignment = Assignment();
        Assert.Equal((assignment.AttemptId, assignment.AssignmentId),
            WorkerAssignmentReader.TryReadCorrelation(WorkerAssignmentWriter.Serialize(assignment)));
        Assert.Null(WorkerAssignmentReader.TryReadCorrelation("{\"attemptId\":\"x\"}"u8.ToArray()));
        Assert.Null(WorkerAssignmentReader.TryReadCorrelation([0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}']));
    }

    // ── worker mode selection (Q-A3, policy) ───────────────────────────────────────────────

    [Theory]
    [InlineData(new[] { "worker" }, null, "Worker")]
    [InlineData(new[] { "worker" }, "2", "Worker")]
    [InlineData(new[] { "worker", "--inputs-stdin" }, "2", "Refused")]
    [InlineData(new[] { "worker", "job.etlsql" }, null, "Refused")]
    [InlineData(new[] { "run", "job.etlsql" }, "2", "Refused")]
    [InlineData(new[] { "runner" }, "2", "Refused")]
    [InlineData(new string[0], "2", "Refused")]
    [InlineData(new[] { "run", "job.etlsql" }, "", "Refused")]
    [InlineData(new[] { "Worker" }, "2", "Refused")]
    [InlineData(new[] { "run", "job.etlsql" }, null, "Ordinary")]
    [InlineData(new[] { "Worker" }, null, "Ordinary")]
    public void WorkerMode_SelectionRefusesEveryDowngrade(string[] args, string? marker, string expected) =>
        Assert.Equal(expected, global::ETL_SQL.Program.SelectWorkerMode(args, marker).ToString());

    // ── parent-owned authority ──────────────────────────────────────────────────────────────────

    private static WorkerRoute Route(string? tenant = null) => new()
    {
        Scope = tenant is null ? WorkerRouteScope.Unscoped : WorkerRouteScope.ForTenant(tenant),
        Identity = tenant is null ? null : new ExecutionIdentity { EffectiveUser = "synthetic-user", RealUser = "synthetic-user", IsAdmin = false, TenantId = tenant },
        JobName = "synthetic-job",
        AttemptId = Guid.NewGuid(),
        OccurrenceId = WorkerTestBindings.OccurrenceId,
        ScriptPath = Path.Combine(Path.GetTempPath(), "etlsql-at-synthetic", "job.etlsql"),
        ScriptBytes = ScriptBytes,
        EnvelopePath = tenant is null ? null : Path.Combine(Path.GetTempPath(), "etlsql-at-synthetic", "caller.tok"),
        EnvelopeBytes = tenant is null ? null : Encoding.UTF8.GetBytes("synthetic-envelope"),
        IdentityKey = tenant is null ? null : "synthetic-run-key",
    };

    /// <summary>Parent configuration whose tenant sessions live under <see cref="SyntheticRoot"/>.</summary>
    private static IConfiguration ParentConfiguration(params (string Key, string? Value)[] extra)
    {
        var values = new Dictionary<string, string?>
        {
            ["Session:Root"] = Path.Combine(Path.GetTempPath(), "etlsql-at-synthetic-legacy"),
            ["Session:TenantRoot"] = SyntheticRoot(),
        };
        foreach (var (key, value) in extra) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    /// <summary>
    /// A context whose <paramref name="layer"/> sets <paramref name="key"/>. Only the factory builds the policy layer,
    /// from an enrolled parent's projected view (PA P5 c3): a caller's own policy layer is refused, so the policy case
    /// carries the value in the parent's policy instead.
    /// </summary>
    private static WorkerIssuanceContext ContextWithLayerValue(WorkerSettingSources layer, string key, string value)
    {
        if (layer != WorkerSettingSources.Policy) return Context(layers: [Layer(layer, (key, value))]);
        Assert.Equal(WorkerAssignmentRefusals.PolicyUnsupported, Assert.Throws<WorkerAssignmentRefusedException>(() =>
            WorkerAssignmentFactory.Create(Route(), Context(layers: [Layer(layer, (key, value))]), Now)).Reason);
        var parent = new EffectiveEnterprisePolicy(true, true, "Live", "synthetic-v1", "synthetic source", Now.AddHours(-1), Now.AddDays(1),
            Now.AddHours(-1), Document: null, new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [key] = value })
        {
            PolicyHash = new string('a', 64),
        };
        return Context(policy: parent);
    }

    private static WorkerIssuanceContext Context(
        IReadOnlyList<WorkerConfigurationLayer>? layers = null,
        IReadOnlyDictionary<string, string?>? parentValues = null,
        EffectiveEnterprisePolicy? policy = null,
        IConfiguration? parentConfiguration = null) => new()
        {
            Policy = policy ?? EffectiveEnterprisePolicy.Standalone,
            ServiceRequiresToolUseGrants = true,
            ParentConfiguration = parentConfiguration ?? ParentConfiguration(),
            Layers = layers ?? [],
            ParentValues = parentValues,
        };

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, "true", true)]
    [InlineData(false, "false", false)]
    [InlineData(false, null, false)]
    [InlineData(true, "false", true)]
    public void RequireUseGrants_IsDerivedFromParentAuthorityOnly(bool service, string? parentConfig, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(parentConfig is null
            ? []
            : new Dictionary<string, string?> { [WorkerAssignmentFactory.RequireUseGrantsPath] = parentConfig }).Build();
        Assert.Equal(expected, WorkerAssignmentFactory.DeriveRequireUseGrants(service, configuration));
    }

    public static TheoryData<WorkerSettingSources, string> LoweringLayers()
    {
        var data = new TheoryData<WorkerSettingSources, string>();
        foreach (var layer in new[]
                 {
                     WorkerSettingSources.Defaults, WorkerSettingSources.Registry, WorkerSettingSources.Operator,
                     WorkerSettingSources.InstalledSecrets, WorkerSettingSources.Environment, WorkerSettingSources.Override,
                     WorkerSettingSources.Policy,
                 })
        {
            data.Add(layer, WorkerAssignmentFactory.RequireUseGrantsPath);
            data.Add(layer, "Governance__Tools__RequireUseGrants");
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(LoweringLayers))]
    public void RequireUseGrants_NoWorkerLayerCanLowerIt(WorkerSettingSources layer, string key)
    {
        var context = ContextWithLayerValue(layer, key, "false");
        if (key.Contains("__", StringComparison.Ordinal))
        {
            // The alternate spelling is refused outright: the assignment fails closed, never lowers.
            Assert.Equal(WorkerAssignmentRefusals.ConfigurationRefused, Assert.Throws<WorkerAssignmentRefusedException>(() =>
                WorkerAssignmentFactory.Create(Route(), context, Now)).Reason);
            return;
        }
        var assignment = WorkerAssignmentFactory.Create(Route(), context, Now);
        Assert.Equal("true", WorkerContractConfiguration.Build(assignment.Configuration)[WorkerAssignmentFactory.RequireUseGrantsPath]);

        // And it survives the transport and the worker's own revalidation unchanged.
        var read = WorkerAssignmentReader.Read(WorkerAssignmentWriter.Serialize(assignment), Now.AddSeconds(1));
        Assert.Equal("true", WorkerContractConfiguration.Build(read.Configuration)[WorkerAssignmentFactory.RequireUseGrantsPath]);
    }

    [Theory]
    [InlineData("Governance:Tools:RequireUseGrants")]
    [InlineData("governance:tools:requireusegrants")]
    [InlineData("Governance__Tools__RequireUseGrants")]
    [InlineData("Session:Root")]
    [InlineData("session:root")]
    [InlineData("Session__Root")]
    [InlineData("Governance:Connections:LegacyAdmission")]
    [InlineData("governance:connections:legacyadmission")]
    [InlineData("Governance__Connections__LegacyAdmission")]
    public void Factory_RefusesACallerSuppliedParentDerivedValue(string path)
    {
        var context = Context(parentValues: new Dictionary<string, string?> { [path] = Path.Combine(Path.GetTempPath(), "other") });
        Assert.Equal(WorkerAssignmentRefusals.ParentValueReserved, Assert.Throws<WorkerAssignmentRefusedException>(() =>
            WorkerAssignmentFactory.Create(Route(SyntheticTenant), context, Now)).Reason);
    }

    [Fact]
    public void Factory_CarriesTheRunsLegacyCatalogAdmission_DecidedForItsPartition()
    {
        var parent = ParentConfiguration(
            ("Governance:Connections:LegacyUnrestricted", "Listed"),
            ("Governance:Connections:LegacyUnrestrictedGrants:0:Alias", "wh_tenant"),
            ("Governance:Connections:LegacyUnrestrictedGrants:0:Scope", SyntheticTenant),
            ("Governance:Connections:LegacyUnrestrictedGrants:1:Alias", "wh_host"),
            ("Governance:Connections:LegacyUnrestrictedGrants:1:Scope", "_unscoped"));
        var tenant = WorkerAssignmentFactory.Create(Route(SyntheticTenant), Context(parentConfiguration: parent), Now);
        var host = WorkerAssignmentFactory.Create(Route(), Context(parentConfiguration: parent), Now);
        Assert.Equal("listed:wh_tenant", WorkerContractConfiguration.Build(tenant.Configuration)["Governance:Connections:LegacyAdmission"]);
        Assert.Equal("listed:wh_host", WorkerContractConfiguration.Build(host.Configuration)["Governance:Connections:LegacyAdmission"]);

        // Unset: nothing is admitted, and the decision survives transport and revalidation.
        var unset = WorkerAssignmentFactory.Create(Route(SyntheticTenant), Context(), Now);
        var read = WorkerAssignmentReader.Read(WorkerAssignmentWriter.Serialize(unset), Now.AddSeconds(1));
        Assert.Equal("deny", WorkerContractConfiguration.Build(read.Configuration)["Governance:Connections:LegacyAdmission"]);
    }

    [Theory]
    [InlineData(WorkerSettingSources.Operator)]
    [InlineData(WorkerSettingSources.Environment)]
    [InlineData(WorkerSettingSources.Override)]
    [InlineData(WorkerSettingSources.Policy)]
    public void LegacyCatalogAdmission_NoWorkerLayerCanRaiseIt(WorkerSettingSources layer)
    {
        var context = ContextWithLayerValue(layer, "Governance:Connections:LegacyAdmission", "all");
        var assignment = WorkerAssignmentFactory.Create(Route(), context, Now);
        Assert.Equal("deny", WorkerContractConfiguration.Build(assignment.Configuration)["Governance:Connections:LegacyAdmission"]);
    }

    [Fact]
    public void Factory_TenantRouteGetsTenantKindAndItsOwnSessionRoot()
    {
        var assignment = WorkerAssignmentFactory.Create(Route(SyntheticTenant), Context(), Now);
        Assert.Equal(WorkerAssignmentKind.TenantJob, assignment.Configuration.AssignmentKind);
        Assert.Equal(Path.Combine(SyntheticRoot(), SyntheticTenant), WorkerContractConfiguration.Build(assignment.Configuration)["Session:Root"]);
        Assert.Equal(SyntheticTenant, assignment.TenantId);
        Assert.Equal(SyntheticTenant, assignment.TenantPartition);
        Assert.False(assignment.ExplicitlyUnscoped);
    }

    [Fact]
    public void Factory_UnscopedRouteIsDeclaredUnscoped()
    {
        var assignment = WorkerAssignmentFactory.Create(Route(), Context(), Now);
        Assert.Equal(WorkerAssignmentKind.HostJob, assignment.Configuration.AssignmentKind);
        Assert.Null(assignment.TenantId);
        Assert.True(assignment.ExplicitlyUnscoped);
    }

    // An enrolled policy is carried as a frozen worker view (PA P5 c3); one in a state no view can carry is refused.
    [Fact]
    public void Factory_RefusesAnEnrolledPolicyItCannotCarry()
    {
        var enrolled = EffectiveEnterprisePolicy.Standalone with { IsEnrolled = true, IsAvailable = true, Status = "Active" };
        Assert.Equal(WorkerAssignmentRefusals.PolicyUnsupported, Assert.Throws<WorkerAssignmentRefusedException>(() =>
            WorkerAssignmentFactory.Create(Route(), Context(policy: enrolled), Now)).Reason);
    }

    [Fact]
    public void Factory_RefusesAScopedRouteWithoutAnEnvelope()
    {
        var route = Route(SyntheticTenant) with { EnvelopePath = null };
        Assert.Equal(WorkerAssignmentRefusals.IdentityRequired, Assert.Throws<WorkerAssignmentRefusedException>(() =>
            WorkerAssignmentFactory.Create(route, Context(), Now)).Reason);
    }

    [Fact]
    public void Factory_RefusesAScopeThatDisagreesWithTheIdentity()
    {
        // Replaces "a projection for another kind": the factory now projects for the route itself, so
        // the remaining way to mismatch is a declared scope that is not the identity's tenant.
        var unscopedTenant = Route(SyntheticTenant) with { Scope = WorkerRouteScope.Unscoped };
        var otherTenant = Route(SyntheticTenant) with { Scope = WorkerRouteScope.ForTenant("tenant-synthetic-b") };
        var tenantWithoutIdentity = Route() with { Scope = WorkerRouteScope.ForTenant(SyntheticTenant) };
        foreach (var route in new[] { unscopedTenant, otherTenant, tenantWithoutIdentity })
        {
            Assert.Equal(WorkerAssignmentRefusals.ScopeMismatch, Assert.Throws<WorkerAssignmentRefusedException>(() =>
                WorkerAssignmentFactory.Create(route, Context(), Now)).Reason);
        }
    }

    [Theory]
    [InlineData("Security:AllowedHosts", "example.com")]
    [InlineData("Security:PathProtectionMode", "uNrEsTrIcTeD")]
    [InlineData("Security:PathProtectionMode", "0")]
    [InlineData("Security:DeniedEgressRanges:0", "invalid")]
    [InlineData("Security:EgressFenceExemptions:0", "invalid/path")]
    public void Factory_RefusesARefusedProjection(string path, string value)
    {
        var context = Context(layers: [Layer(WorkerSettingSources.Operator, (path, value))]);
        Assert.Equal(WorkerAssignmentRefusals.ConfigurationRefused, Assert.Throws<WorkerAssignmentRefusedException>(() =>
            WorkerAssignmentFactory.Create(Route(), context, Now)).Reason);
    }

    [Fact]
    public void Factory_RefusesDuplicateVariablesAfterNormalization()
    {
        var route = Route() with { Variables = new Dictionary<string, string> { ["region"] = "a", ["@region"] = "b" } };
        Assert.Equal(WorkerAssignmentRefusals.VariableInvalid, Assert.Throws<WorkerAssignmentRefusedException>(() =>
            WorkerAssignmentFactory.Create(route, Context(), Now)).Reason);
    }
}
