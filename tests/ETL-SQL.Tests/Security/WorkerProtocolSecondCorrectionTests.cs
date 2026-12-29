using System;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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
using Xunit.Abstractions;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Permanent regressions for the second AT correction (AT-C2..AT-C5). Each case keeps the failing
/// input of the baseline reproduction against c2eda1a31 and asserts the secure outcome; the
/// positive controls show that what the parent legitimately produces is still admitted.
/// </summary>
[Collection(WorkerProcessProtocolCollection.Name)]
public sealed partial class WorkerProtocolSecondCorrectionTests : IDisposable
{
    private const string Canary = "CANARYsecondCorrection7Q";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-atc2-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _held = [];
    private readonly ITestOutputHelper _output;

    public WorkerProtocolSecondCorrectionTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        foreach (var held in _held) held.Dispose();
        foreach (var marker in Directory.EnumerateFiles(_dir, "*.pid*", SearchOption.AllDirectories))
        {
            if (!int.TryParse(File.ReadAllText(marker), out var pid)) continue;
            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _output.WriteLine($"cleanup: process {pid} already gone");
            }
        }
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _output.WriteLine($"cleanup: temporary directory kept ({ex.GetType().Name})");
        }
    }

    private static string Bin => AppContext.BaseDirectory;
    private static string ProbeApphost => OperatingSystem.IsWindows() ? "etl-sql-worker-channel-probe.exe" : "etl-sql-worker-channel-probe";

    private T Hold<T>(T item) where T : IDisposable
    {
        _held.Add(item);
        return item;
    }

    // ── fixtures ────────────────────────────────────────────────────────────────────────────────

    private static (string Path, byte[] Bytes) WriteScript(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "job.etlsql");
        var bytes = Encoding.UTF8.GetBytes("SELECT 1 AS Val;\n");
        File.WriteAllBytes(path, bytes);
        return (path, bytes);
    }

    private WorkerIssuanceContext Context() => new()
    {
        Policy = EffectiveEnterprisePolicy.Standalone,
        ServiceRequiresToolUseGrants = true,
        ParentConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Session:Root"] = Path.Combine(_dir, "sessions"),
            ["Session:TenantRoot"] = Path.Combine(_dir, "tenant-sessions"),
        }).Build(),
        Layers = [],
    };

    private static WorkerRoute Route(string scriptPath, byte[] bytes, string? jobName = "synthetic-job", bool adHoc = false,
        string? tenant = null, string? envelopePath = null, string? key = null) => new()
        {
            Scope = tenant is null ? WorkerRouteScope.Unscoped : WorkerRouteScope.ForTenant(tenant),
            Identity = tenant is null ? null : new ExecutionIdentity { EffectiveUser = "synthetic-user", RealUser = "synthetic-user", IsAdmin = false, TenantId = tenant },
            JobName = jobName,
            AdHoc = adHoc,
            AttemptId = Guid.NewGuid(),
            OccurrenceId = WorkerTestBindings.OccurrenceId,
            ScriptPath = scriptPath,
            ScriptBytes = bytes,
            EnvelopePath = envelopePath,
            EnvelopeBytes = WorkerTestBindings.EnvelopeBytesAt(envelopePath),
            IdentityKey = key,
        };

    private WorkerAssignment Issue(WorkerRoute route) => WorkerAssignmentFactory.Create(route, Context(), DateTimeOffset.UtcNow);

    private WorkerAssignment HostAssignment(string runDirectory, byte[]? workspacePolicy = null)
    {
        var (path, bytes) = WriteScript(runDirectory);
        return Issue(Route(path, bytes) with { WorkspacePolicyBytes = workspacePolicy });
    }

    /// <summary>A scoped assignment whose envelope was issued for <paramref name="envelopeJob"/>.</summary>
    private WorkerAssignment TenantAssignment(string runDirectory, string? jobName, string? envelopeJob, bool adHoc = false)
    {
        var (path, bytes) = WriteScript(runDirectory);
        var key = ProcessCallerIdentityEnvelope.CreateRunKey();
        var identity = new ExecutionIdentity { EffectiveUser = "synthetic-user", RealUser = "synthetic-user", IsAdmin = false, TenantId = "tenant-synthetic-a" };
        var envelopePath = Path.Combine(runDirectory, "identity.envelope");
        File.WriteAllText(envelopePath, ProcessCallerIdentityEnvelope.Create(identity, envelopeJob, ProcessCallerIdentityEnvelope.ComputeScriptHash(bytes), key));
        return Issue(Route(path, bytes, jobName, adHoc, "tenant-synthetic-a", envelopePath, key));
    }

    // ── driving the real worker directly ────────────────────────────────────────────────────────

    private sealed record Drive(List<string> Frames, string Stdout, string Stderr, int? ExitCode, double Seconds, bool TimedOut,
        List<byte[]>? Bodies = null)
    {
        /// <summary>"accepted", a rejection code such as "W216", or "none".</summary>
        public string Outcome => Frames.Count > 1
            ? Frames[1].StartsWith("rejected:", StringComparison.Ordinal) ? Frames[1].Split(':')[1] : Frames[1]
            : "none";
    }

    private static byte[] Framed(byte[] body)
    {
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    /// <summary>
    /// Drives the real worker with <paramref name="body"/>. The launch marker is <paramref name="marker"/> when given,
    /// none at all with <paramref name="omitMarker"/>, and otherwise the parent's marker for the body's identifiers.
    /// </summary>
    private async Task<Drive> DriveWorkerAsync(byte[] body, TimeSpan bound, string? marker = null, bool omitMarker = false)
    {
        var psi = new ProcessStartInfo(Path.Combine(Bin, WorkerExecutableSelection.ApphostFileName))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _dir,
        };
        psi.ArgumentList.Add(WorkerProtocolConstants.WorkerCommand);
        psi.Environment.Remove(WorkerProtocolConstants.ProtocolMarkerEnvironmentName);
        if (!omitMarker)
            psi.Environment[WorkerProtocolConstants.ProtocolMarkerEnvironmentName] = marker ?? WorkerTestBindings.MarkerForBody(body);
        var clock = Stopwatch.StartNew();
        using var process = Process.Start(psi)!;
        var stderrTask = process.StandardError.ReadToEndAsync();
        var stdout = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(stdout);
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(Framed(body));
            await process.StandardInput.BaseStream.FlushAsync();
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            _output.WriteLine("the worker ended its input before the whole assignment was written");
        }
        var timedOut = !await SettlesWithin(copy, bound);
        if (timedOut)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { _output.WriteLine("worker already exited"); }
        }
        using (var wait = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            try { await process.WaitForExitAsync(wait.Token); }
            catch (OperationCanceledException) { _output.WriteLine("worker exit not observed"); }
        }
        clock.Stop();
        await SettlesWithin(copy, TimeSpan.FromSeconds(5));
        var stderr = await SettlesWithin(stderrTask, TimeSpan.FromSeconds(5)) && stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "(stderr not drained)";
        var bytes = stdout.ToArray();
        var frames = new List<string>();
        var bodies = new List<byte[]>();
        for (var at = 0; at + 4 <= bytes.Length;)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));
            if (at + 4 + length > bytes.Length) { frames.Add("TRUNCATED"); break; }
            using var document = JsonDocument.Parse(bytes.AsMemory(at + 4, length));
            var kind = document.RootElement.GetProperty("kind").GetString()!;
            frames.Add(kind == "rejected" ? "rejected:" + document.RootElement.GetProperty("code").GetString() : kind);
            bodies.Add(bytes.AsSpan(at + 4, length).ToArray());
            at += 4 + length;
        }
        var drive = new Drive(frames, Encoding.UTF8.GetString(bytes), stderr, process.HasExited ? process.ExitCode : null,
            clock.Elapsed.TotalSeconds, timedOut, bodies);
        _output.WriteLine($"worker: frames={string.Join(",", frames)} exit={drive.ExitCode} seconds={drive.Seconds:F1} timedOut={timedOut}");
        return drive;
    }

    /// <summary>A rejection that is bounded, fixed and value-free: hello, one rejected frame, exit 2, the fixed line only.</summary>
    private static void AssertFixedRejection(Drive drive, string code)
    {
        Assert.False(drive.TimedOut);
        Assert.Equal(["hello", "rejected:" + code], drive.Frames);
        Assert.Equal(2, drive.ExitCode);
        Assert.DoesNotContain(Canary, drive.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(Canary, drive.Stderr, StringComparison.Ordinal);
        Assert.All(drive.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            line => Assert.Matches(@"^ETL-SQL worker assignment rejected \(W2\d\d\)\.$", line));
    }

    private static JsonObject Json(WorkerAssignment assignment) => JsonNode.Parse(WorkerAssignmentWriter.Serialize(assignment))!.AsObject();

    private static byte[] Bytes(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString());

    // ── AT-C2: list provenance the projector cannot produce ─────────────────────────────────────

    private static WorkerSettingContract Entry(string path) => WorkerSettingCatalog.Entries[path];

    private static WorkerConfigurationProjection Project(IReadOnlyList<WorkerConfigurationLayer> layers,
        IReadOnlyDictionary<string, WorkerSettingRestriction>? restrictions = null) =>
        WorkerConfigurationProjector.Project(layers, new WorkerAssignmentInput
        {
            Kind = WorkerAssignmentKind.HostJob,
            ParentValues = new Dictionary<string, string?> { [WorkerAssignmentFactory.RequireUseGrantsPath] = "true" },
            Restrictions = restrictions ?? new Dictionary<string, WorkerSettingRestriction>(),
        }).GetProjectionOrThrow();

    private static WorkerConfigurationLayer Layer(WorkerSettingSources kind, params (string Key, string Value)[] values) =>
        WorkerConfigurationLayers.FromValues(kind, values.ToDictionary(v => v.Key, v => (string?)v.Value, StringComparer.OrdinalIgnoreCase));

    private static byte[] Transport(WorkerConfigurationProjection projection)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer)) WorkerConfigurationTransport.Write(writer, projection);
        return buffer.ToArray();
    }

    /// <summary>The worker's reading of a configuration, or its rejection code.</summary>
    private static WorkerRejectionCode? TransportRefusal(WorkerConfigurationProjection projection)
    {
        using var document = JsonDocument.Parse(Transport(projection));
        try
        {
            WorkerConfigurationTransport.Read(document.RootElement);
            return null;
        }
        catch (WorkerProtocolException ex)
        {
            return ex.Code;
        }
    }

    /// <summary>Replaces one setting and recomputes the digest, as a parent-side forger would.</summary>
    private static WorkerConfigurationProjection Forge(WorkerConfigurationProjection genuine, string path, string source,
        params WorkerListElement[] elements)
    {
        var settings = genuine.Settings.Values.ToDictionary(s => s.Path, s => s, StringComparer.Ordinal);
        var entry = Entry(path);
        settings[path] = new WorkerProjectedSetting(path, entry.Shape,
            elements.Length == 0 ? WorkerProjectedState.Empty : WorkerProjectedState.Values, null, [.. elements], source);
        var frozen = settings.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        var digest = WorkerConfigurationProjector.ComputeDigest(WorkerSettingCatalog.ContractVersion, genuine.AssignmentKind, frozen, WorkerSettingCatalog.Entries);
        return new WorkerConfigurationProjection(WorkerSettingCatalog.ContractVersion, genuine.AssignmentKind, frozen, [], digest);
    }

    private static WorkerListElement El(int index, string value, string source) => new(index, value, source);

    private const string AllowedEnvVars = "Security:AllowedEnvVars";
    private const string AllowedHosts = "Security:AllowedHosts";
    private const string DeniedRanges = "Security:DeniedEgressRanges";
    private static readonly string Operator = nameof(WorkerSettingSources.Operator);
    private static readonly string Policy = nameof(WorkerSettingSources.Policy);
    private static readonly string Defaults = nameof(WorkerSettingSources.Defaults);
    private const string Assigned = WorkerProjectionSources.Assignment;

    public static TheoryData<string> ImpossibleListProvenance() =>
    [
        "allow-list suffix with a gap",
        "deny-list suffix not directly after the highest layer element",
        "deny-list suffix on no layer element not starting at zero",
        "layer list claiming a lower winner than one of its elements",
        "layer list winner below an element from the highest layer",
        "assignment element repeating another assignment element",
        "assignment element repeating a layer element",
    ];

    [Theory]
    [MemberData(nameof(ImpossibleListProvenance))]
    public void ATC2_ImpossibleListProvenanceIsRefusedWithARecomputedDigest(string label)
    {
        var forged = label switch
        {
            "allow-list suffix with a gap" => Forge(Project([], new Dictionary<string, WorkerSettingRestriction>
            {
                [AllowedHosts] = new(Values: ["a.example.com", "b.example.com"]),
            }), AllowedHosts, Assigned, El(0, "a.example.com", Assigned), El(2, "b.example.com", Assigned)),
            "deny-list suffix not directly after the highest layer element" => Forge(Project([Layer(WorkerSettingSources.Operator, (DeniedRanges + ":0", "10.0.0.0/8"))]),
                DeniedRanges, Assigned, El(0, "10.0.0.0/8", Operator), El(3, "192.168.0.0/16", Assigned)),
            "deny-list suffix on no layer element not starting at zero" => Forge(Project([]),
                DeniedRanges, Assigned, El(2, "192.168.0.0/16", Assigned)),
            "layer list claiming a lower winner than one of its elements" => Forge(Project([
                    Layer(WorkerSettingSources.Operator, (AllowedEnvVars + ":0", "HOME")),
                    Layer(WorkerSettingSources.Policy, (AllowedEnvVars + ":1", "PATH"))]),
                AllowedEnvVars, Operator, El(0, "HOME", Operator), El(1, "PATH", Policy)),
            "layer list winner below an element from the highest layer" => Forge(Project([
                    Layer(WorkerSettingSources.Defaults, (AllowedEnvVars + ":0", "HOME")),
                    Layer(WorkerSettingSources.Operator, (AllowedEnvVars + ":1", "PATH"))]),
                AllowedEnvVars, Defaults, El(0, "HOME", Defaults), El(1, "PATH", Operator)),
            "assignment element repeating another assignment element" => Forge(Project([]),
                DeniedRanges, Assigned, El(0, "192.168.0.0/16", Assigned), El(1, "192.168.0.0/16", Assigned)),
            "assignment element repeating a layer element" => Forge(Project([Layer(WorkerSettingSources.Operator, (DeniedRanges + ":0", "10.0.0.0/8"))]),
                DeniedRanges, Assigned, El(0, "10.0.0.0/8", Operator), El(1, "10.0.0.0/8", Assigned)),
            _ => throw new ArgumentOutOfRangeException(nameof(label)),
        };
        Assert.Equal(WorkerRejectionCode.Configuration, TransportRefusal(forged));
    }

    /// <summary>Legitimate shapes next to each refusal: sparse, merged, empty, narrowed with gaps before the suffix.</summary>
    [Fact]
    public void ATC2_PositiveControl_GenuineListShapesAreAccepted()
    {
        var cases = new Dictionary<string, WorkerConfigurationProjection>
        {
            ["sparse layer indices"] = Project([Layer(WorkerSettingSources.Operator, (AllowedEnvVars + ":0", "HOME"), (AllowedEnvVars + ":7", "PATH"))]),
            ["merged layers, highest winning"] = Project([
                Layer(WorkerSettingSources.Defaults, (AllowedEnvVars + ":0", "HOME"), (AllowedEnvVars + ":4", "TMP")),
                Layer(WorkerSettingSources.Operator, (AllowedEnvVars + ":1", "USER")),
                Layer(WorkerSettingSources.Policy, (AllowedEnvVars + ":0", "PATH"))]),
            ["explicit empty above elements"] = Project([
                Layer(WorkerSettingSources.Operator, (AllowedEnvVars + ":0", "HOME")),
                Layer(WorkerSettingSources.Policy, (AllowedEnvVars, ""))]),
            ["narrowed allow-list dropping a higher element"] = Project([
                    Layer(WorkerSettingSources.Operator, (AllowedHosts + ":0", "*.example.com"), (AllowedHosts + ":5", "other.test"))],
                new Dictionary<string, WorkerSettingRestriction> { [AllowedHosts] = new(Values: ["a.example.com", "b.example.com"]) }),
            ["narrowed allow-list from absent"] = Project([],
                new Dictionary<string, WorkerSettingRestriction> { [AllowedHosts] = new(Values: ["a.example.com", "b.example.com"]) }),
            ["narrowed deny-list after sparse layer elements"] = Project([
                    Layer(WorkerSettingSources.Defaults, (DeniedRanges + ":2", "10.0.0.0/8")),
                    Layer(WorkerSettingSources.Operator, (DeniedRanges + ":9", "172.16.0.0/12"))],
                new Dictionary<string, WorkerSettingRestriction> { [DeniedRanges] = new(Values: ["192.168.0.0/16", "100.64.0.0/10"]) }),
            ["narrowed deny-list adding nothing new"] = Project([Layer(WorkerSettingSources.Operator, (DeniedRanges + ":0", "10.0.0.0/8"))],
                new Dictionary<string, WorkerSettingRestriction> { [DeniedRanges] = new(Values: ["10.0.0.0/8"]) }),
            ["narrowed deny-list on an explicit empty"] = Project([Layer(WorkerSettingSources.Operator, (DeniedRanges, ""))],
                new Dictionary<string, WorkerSettingRestriction> { [DeniedRanges] = new(Values: ["192.168.0.0/16"]) }),
        };
        foreach (var (label, projection) in cases)
            Assert.True(TransportRefusal(projection) is null, $"{label}: genuine projection refused");
    }

    /// <summary>
    /// Bounded systematic coverage: every list field, every pair of its eligible sources in each
    /// state (sparse elements, overlapping elements, explicit empty), with and without a restriction.
    /// Every genuine projection is accepted; each of its derived impossible variants is refused.
    /// </summary>
    [Fact]
    public void ATC2_SystematicListStatesAndSources()
    {
        var hostLists = WorkerSettingCatalog.Entries.Values
            .Where(e => e.Scope == WorkerSettingScope.Host && e.Shape == WorkerSettingShape.List).OrderBy(e => e.Path, StringComparer.Ordinal).ToList();
        var candidates = new[] { "HOME", "PATH", "10.0.0.0/8", "192.168.0.0/16", "a.example.com", "b.example.com", "*.example.com",
            OperatingSystem.IsWindows() ? @"C:\synthetic\zone" : "/synthetic/zone", OperatingSystem.IsWindows() ? @"C:\synthetic\other" : "/synthetic/other",
            ".csv", ".tmp", "registry.example/image:1", "registry.example/image:2", "alpha", "beta", "1", "2" };
        var states = new (string Name, (int Index, int Value)[] Elements, bool Empty)[]
        {
            ("sparse", [(0, 0), (6, 1)], false),
            ("overlap", [(0, 1), (3, 0)], false),
            ("empty", [], true),
        };
        int genuine = 0, forged = 0;
        var problems = new List<string>();
        foreach (var entry in hostLists)
        {
            var valid = candidates.Where(v => WorkerConfigurationProjector.IsValidValue(entry, v)).Distinct().ToList();
            if (valid.Count < 2) { problems.Add($"{entry.Path}: fewer than two synthetic values"); continue; }
            var kinds = Enum.GetValues<WorkerSettingSources>().Where(k => k != WorkerSettingSources.None && (k & (k - 1)) == 0 && entry.Sources.HasFlag(k)).ToList();
            var restrictable = entry.UnionGroup is null && entry.Role is WorkerSecurityRole.AllowList or WorkerSecurityRole.DenyList;
            foreach (var (low, high) in kinds.SelectMany((a, i) => kinds.Skip(i + 1).Select(b => (a, b))).Append((kinds[0], kinds[0])))
            {
                foreach (var lowState in states)
                    foreach (var highState in states)
                        foreach (var restricted in restrictable ? new[] { false, true } : [false])
                        {
                            var layers = new List<WorkerConfigurationLayer>();
                            foreach (var (kind, state) in low == high ? new[] { (low, highState) } : new[] { (low, lowState), (high, highState) })
                            {
                                layers.Add(state.Empty
                                    ? Layer(kind, (entry.Path, ""))
                                    : Layer(kind, [.. state.Elements.Select(e => (entry.Path + ":" + e.Index, valid[e.Value]))]));
                            }
                            var restrictions = restricted
                                ? new Dictionary<string, WorkerSettingRestriction> { [entry.Path] = new(Values: [valid[0], valid[^1]]) }
                                : null;
                            var result = WorkerConfigurationProjector.Project(layers, new WorkerAssignmentInput
                            {
                                Kind = WorkerAssignmentKind.HostJob,
                                ParentValues = new Dictionary<string, string?> { [WorkerAssignmentFactory.RequireUseGrantsPath] = "true" },
                                Restrictions = restrictions ?? new Dictionary<string, WorkerSettingRestriction>(),
                            });
                            if (result.IsRefused) continue;
                            var projection = result.Projection!;
                            genuine++;
                            var label = $"{entry.Path} {low}:{lowState.Name} {high}:{highState.Name} restricted={restricted}";
                            if (TransportRefusal(projection) is { } code) problems.Add($"genuine refused ({code}): {label}");
                            foreach (var (variant, forgery) in ImpossibleVariants(entry, projection.Settings[entry.Path], kinds))
                            {
                                forged++;
                                if (TransportRefusal(Forge(projection, entry.Path, forgery.Source, [.. forgery.Elements])) != WorkerRejectionCode.Configuration)
                                    problems.Add($"forgery accepted ({variant}): {label}");
                            }
                        }
            }
        }
        _output.WriteLine($"systematic: lists={hostLists.Count} genuine={genuine} forged={forged} problems={problems.Count}");
        foreach (var problem in problems.Take(40)) _output.WriteLine(problem);
        Assert.True(genuine > 100, "too few genuine projections");
        Assert.True(forged > 50, "too few forgeries");
        Assert.Empty(problems);
    }

    private sealed record Variant(string Source, IReadOnlyList<WorkerListElement> Elements);

    /// <summary>Single changes to a genuine list that no projector input could produce.</summary>
    private static IEnumerable<(string Name, Variant Forgery)> ImpossibleVariants(
        WorkerSettingContract entry, WorkerProjectedSetting setting, IReadOnlyList<WorkerSettingSources> kinds)
    {
        if (setting.State != WorkerProjectedState.Values) yield break;
        var elements = setting.Elements.ToList();
        if (setting.Source == Assigned)
        {
            var own = elements.Where(e => e.Source == Assigned).ToList();
            if (own.Count == 0) yield break;
            // A gap inside the appended suffix.
            if (own.Count >= 2)
                yield return ("suffix gap", new(Assigned, [.. elements.Select(e => e == own[^1] ? e with { Index = e.Index + 1 } : e)]));
            // A deny-list suffix that does not start right after the highest layer element (or at zero).
            if (entry.Role == WorkerSecurityRole.DenyList)
                yield return ("deny suffix shifted", new(Assigned, [.. elements.Select(e => e.Source == Assigned ? e with { Index = e.Index + 1 } : e)]));
            // An appended element repeating one already present.
            yield return ("repeated value", new(Assigned, [.. elements, new(own[^1].Index + 1, elements[0].Value, Assigned)]));
            yield break;
        }
        // A layer list whose declared winner is below the source of one of its elements.
        var winner = Enum.Parse<WorkerSettingSources>(setting.Source);
        foreach (var lower in kinds.Where(k => k < winner))
            yield return ($"winner lowered to {lower}", new(lower.ToString(), elements));
    }

    /// <summary>
    /// The projector never emits a list the worker would refuse: layers that merge one list out of the
    /// host's precedence order are refused, while out-of-order layers for different fields still project.
    /// </summary>
    [Fact]
    public void ATC2_TheProjectorNeverEmitsAListOutsideTheHostPrecedenceOrder()
    {
        Assert.Throws<InvalidOperationException>(() => Project([
            Layer(WorkerSettingSources.Policy, (AllowedEnvVars + ":0", "PATH")),
            Layer(WorkerSettingSources.Operator, (AllowedEnvVars + ":1", "HOME"))]));
        Assert.True(TransportRefusal(Project([
            Layer(WorkerSettingSources.Policy, (AllowedEnvVars + ":0", "PATH")),
            Layer(WorkerSettingSources.Operator, (DeniedRanges + ":0", "10.0.0.0/8"))])) is null);
        // The same layers in order, and a repeated kind, project.
        Assert.Equal(Policy, Project([
            Layer(WorkerSettingSources.Operator, (AllowedEnvVars + ":1", "HOME")),
            Layer(WorkerSettingSources.Policy, (AllowedEnvVars + ":0", "PATH"))]).Settings[AllowedEnvVars].Source);
        Assert.Equal(Operator, Project([
            Layer(WorkerSettingSources.Operator, (AllowedEnvVars + ":1", "HOME")),
            Layer(WorkerSettingSources.Operator, (AllowedEnvVars + ":0", "PATH"))]).Settings[AllowedEnvVars].Source);
    }

    // ── AT-C3: the assignment's job identity ────────────────────────────────────────────────────

    public static TheoryData<string> InvalidJobNames() => ["", " ", "   ", "\t", "\u00A0", "\u2003", " synthetic-job", "synthetic-job ", "synthetic\u0007job"];

    [Theory]
    [MemberData(nameof(InvalidJobNames))]
    public void ATC3_TheReaderRefusesAnInvalidJobName(string jobName)
    {
        var json = Json(HostAssignment(Path.Combine(_dir, "run")));
        json["attempt"]!["jobName"] = jobName;
        var ex = Assert.Throws<WorkerProtocolException>(() => WorkerAssignmentReader.Read(Bytes(json), DateTimeOffset.UtcNow));
        Assert.Equal(WorkerRejectionCode.Identity, ex.Code);
    }

    [Theory]
    [MemberData(nameof(InvalidJobNames))]
    public void ATC3_IssuanceRefusesAnInvalidJobName(string jobName)
    {
        var (path, bytes) = WriteScript(Path.Combine(_dir, "run"));
        Assert.Throws<WorkerAssignmentRefusedException>(() => Issue(Route(path, bytes, jobName)));
    }

    [Fact]
    public void ATC3_IssuanceRefusesASavedJobWithoutAName()
    {
        var (path, bytes) = WriteScript(Path.Combine(_dir, "run"));
        Assert.Throws<WorkerAssignmentRefusedException>(() => Issue(Route(path, bytes, jobName: null, adHoc: false)));
    }

    [Fact]
    public void ATC3_PositiveControl_AValidJobNameAndAJoblessRunAreIssuedAndRead()
    {
        var (path, bytes) = WriteScript(Path.Combine(_dir, "run"));
        var named = Issue(Route(path, bytes, "synthetic job-1"));
        Assert.Equal("synthetic job-1", WorkerAssignmentReader.Read(WorkerAssignmentWriter.Serialize(named), DateTimeOffset.UtcNow).JobName);
        var jobless = Issue(Route(path, bytes, jobName: null, adHoc: true));
        Assert.Null(WorkerAssignmentReader.Read(WorkerAssignmentWriter.Serialize(jobless), DateTimeOffset.UtcNow).JobName);
    }

    /// <summary>The whitespace job name skipped both envelope job checks: an envelope for any job was admitted.</summary>
    [Fact]
    public async Task ATC3_AWhitespaceJobNameDoesNotBypassTheEnvelopeJobBinding()
    {
        var run = Path.Combine(_dir, "c3-ws");
        var json = Json(TenantAssignment(run, "synthetic-job", envelopeJob: "other-job"));
        json["attempt"]!["jobName"] = "   ";
        AssertFixedRejection(await DriveWorkerAsync(Bytes(json), Bound), "W209");
    }

    [Fact]
    public async Task ATC3_AnEnvelopeForAnotherJobIsRefused()
    {
        var run = Path.Combine(_dir, "c3-other");
        var assignment = TenantAssignment(run, "synthetic-job", envelopeJob: "other-job");
        AssertFixedRejection(await DriveWorkerAsync(WorkerAssignmentWriter.Serialize(assignment), Bound), "W209");
    }

    [Fact]
    public async Task ATC3_AJoblessAssignmentRefusesAnEnvelopeForAJob()
    {
        var run = Path.Combine(_dir, "c3-jobless");
        var assignment = TenantAssignment(run, jobName: null, envelopeJob: "synthetic-job", adHoc: true);
        AssertFixedRejection(await DriveWorkerAsync(WorkerAssignmentWriter.Serialize(assignment), Bound), "W209");
    }

    [Fact]
    public async Task ATC3_PositiveControl_MatchingNamedAndJoblessEnvelopesAreAccepted()
    {
        var named = await DriveWorkerAsync(WorkerAssignmentWriter.Serialize(TenantAssignment(Path.Combine(_dir, "c3-ok"), "synthetic-job", "synthetic-job")), Bound);
        Assert.Equal("accepted", named.Outcome);
        var jobless = await DriveWorkerAsync(WorkerAssignmentWriter.Serialize(TenantAssignment(Path.Combine(_dir, "c3-ok-jobless"), null, null, adHoc: true)), Bound);
        Assert.Equal("accepted", jobless.Outcome);
    }

    private static string Hash(string text) => ProcessCallerIdentityEnvelope.ComputeScriptHash(Encoding.UTF8.GetBytes(text));

    private static string Envelope(string? job, string key) =>
        ProcessCallerIdentityEnvelope.Create(new ExecutionIdentity { EffectiveUser = "synthetic-user", RealUser = "synthetic-user", IsAdmin = false },
            job, Hash("SELECT 1;"), key);

    /// <summary>The worker's exact binding: both branches always apply, nothing is trimmed.</summary>
    [Theory]
    [InlineData("synthetic-job", "other-job")]
    [InlineData("synthetic-job", null)]
    [InlineData(null, "synthetic-job")]
    [InlineData("   ", null)]
    [InlineData("   ", "other-job")]
    [InlineData(" synthetic-job", "synthetic-job")]
    [InlineData("", null)]
    public void ATC3_TheExactEnvelopeBindingRefusesAnyOtherJob(string? expected, string? issuedFor)
    {
        var key = ProcessCallerIdentityEnvelope.CreateRunKey();
        Assert.Throws<UnauthorizedAccessException>(() => ProcessCallerIdentityEnvelope.ValidateAndConsume(
            Envelope(issuedFor, key), key, Hash("SELECT 1;"), expected, replayGuard: new(), exactJobBinding: true));
    }

    /// <summary>
    /// Envelope issuance trims and blanks job names, so padded or blank names never match; a name that
    /// survives trimming but is not a valid job name (a control character) is refused by the binding's
    /// own check even when the envelope carries the same name.
    /// </summary>
    [Fact]
    public void ATC3_TheExactEnvelopeBindingRefusesAnInvalidJobNameEvenWhenItMatches()
    {
        const string invalid = "synthetic\u0007job";
        var key = ProcessCallerIdentityEnvelope.CreateRunKey();
        Assert.Throws<UnauthorizedAccessException>(() => ProcessCallerIdentityEnvelope.ValidateAndConsume(
            Envelope(invalid, key), key, Hash("SELECT 1;"), invalid, replayGuard: new(), exactJobBinding: true));
    }

    [Theory]
    [InlineData("synthetic-job")]
    [InlineData(null)]
    public void ATC3_PositiveControl_TheExactEnvelopeBindingAcceptsTheIssuedJob(string? job)
    {
        var key = ProcessCallerIdentityEnvelope.CreateRunKey();
        Assert.Equal("synthetic-user", ProcessCallerIdentityEnvelope.ValidateAndConsume(
            Envelope(job, key), key, Hash("SELECT 1;"), job, replayGuard: new(), exactJobBinding: true).EffectiveUser);
    }

    /// <summary>R1 keeps its comparison: a blank expectation is skipped and the expectation is trimmed.</summary>
    [Fact]
    public void ATC3_TheR1BindingIsUnchanged()
    {
        var key = ProcessCallerIdentityEnvelope.CreateRunKey();
        Assert.Equal("synthetic-user", ProcessCallerIdentityEnvelope.ValidateAndConsume(
            Envelope("synthetic-job", key), key, Hash("SELECT 1;"), " synthetic-job ", replayGuard: new()).EffectiveUser);
        Assert.Equal("synthetic-user", ProcessCallerIdentityEnvelope.ValidateAndConsume(
            Envelope("synthetic-job", key), key, Hash("SELECT 1;"), null, replayGuard: new()).EffectiveUser);
    }

    // ── AT-C4: staged-file provenance and malformed workspace policy ────────────────────────────

    private const string ValidPolicy = "{\"schemaVersion\":\"1.0\",\"requiredTags\":[]}";

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int LinkUnix(string existing, string link);

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MkFifo(string path, uint mode);

    private static void HardLink(string existing, string link) =>
        Assert.True(OperatingSystem.IsWindows() ? CreateHardLinkW(link, existing, IntPtr.Zero) : LinkUnix(existing, link) == 0, "hard link not created");

    /// <summary>
    /// Stages the run directory, then issues. With <paramref name="bindPolicy"/> the parent binds the policy bytes it
    /// staged (v3, the design contract); refusal cases leave it unbound because the worker refuses the policy itself first.
    /// </summary>
    private async Task<Drive> RunWithPolicy(string name, Action<string> stage, bool bindPolicy = false)
    {
        var run = Path.Combine(_dir, name, "staging", "run");
        Directory.CreateDirectory(run);
        stage(run);
        var policyPath = Path.Combine(run, WorkspacePolicyLoader.FileName);
        var assignment = HostAssignment(run, bindPolicy && File.Exists(policyPath) ? File.ReadAllBytes(policyPath) : null);
        return await DriveWorkerAsync(WorkerAssignmentWriter.Serialize(assignment), Bound);
    }

    [Fact]
    public async Task ATC4_AHardLinkedPolicyIsRefused()
    {
        var outside = Path.Combine(_dir, "outside-policy.json");
        File.WriteAllText(outside, ValidPolicy);
        AssertFixedRejection(await RunWithPolicy("c4-link", run => HardLink(outside, Path.Combine(run, WorkspacePolicyLoader.FileName))), "W216");
    }

    [Fact]
    public async Task ATC4_AHardLinkedScriptIsRefused()
    {
        var run = Path.Combine(_dir, "c4-script", "run");
        var assignment = HostAssignment(run);
        var script = Path.Combine(run, "job.etlsql");
        HardLink(script, Path.Combine(_dir, "c4-script", "elsewhere.etlsql"));
        AssertFixedRejection(await DriveWorkerAsync(WorkerAssignmentWriter.Serialize(assignment), Bound), "W210");
    }

    [Fact]
    public async Task ATC4_AFifoPolicyIsRefusedWithoutBlocking()
    {
        if (!OperatingSystem.IsLinux())
        {
            _output.WriteLine("not applicable: FIFOs in a directory are a Linux file type");
            return;
        }
        var drive = await RunWithPolicy("c4-fifo", run => Assert.Equal(0, MkFifo(Path.Combine(run, WorkspacePolicyLoader.FileName), Convert.ToUInt32("600", 8))));
        AssertFixedRejection(drive, "W216");
        Assert.True(drive.Seconds < 30, $"took {drive.Seconds:F1}s");
    }

    public static TheoryData<string> MalformedPolicies() =>
    [
        "{\"schemaVersion\":\"1.0\",\"requiredTags\":null}",
        "{\"schemaVersion\":\"1.0\",\"protectedDataPatterns\":null}",
        "{\"schemaVersion\":\"1.0\",\"qualityThresholds\":null}",
        "{\"schemaVersion\":\"1.0\",\"qualityThresholds\":{\"warning\":null}}",
        "{\"schemaVersion\":\"1.0\",\"qualityThresholds\":{\"failure\":null}}",
        "{\"schemaVersion\":\"1.0\",\"stewardshipWeights\":null}",
        "{\"schemaVersion\":\"1.0\",\"requiredTags\":[null]}",
        "{\"schemaVersion\":\"1.0\",\"requiredTags\":[{\"tag\":\"@" + Canary + "\",\"scopes\":null}]}",
        "{\"schemaVersion\":\"1.0\",\"requiredTags\":[{\"tag\":\"@" + Canary + "\",\"scopes\":[\"job\"],\"exclude\":null}]}",
        "{\"schemaVersion\":\"1.0\",\"protectedDataPatterns\":[null]}",
        "{\"schemaVersion\":\"1.0\",\"protectedDataPatterns\":[{\"name\":\"" + Canary + "\",\"regex\":null,\"classification\":\"pii\",\"scopes\":[\"job\"]}]}",
        "{\"schemaVersion\":null}",
        "{\"schemaVersion\":\"1.0\",\"$schema\":\"" + Canary + "\",\"requiredTags\":[{\"tag\":\"" + Canary + "\",\"scopes\":[\"" + Canary + "\"]}]}",
    ];

    [Theory]
    [MemberData(nameof(MalformedPolicies))]
    public async Task ATC4_AMalformedPolicyIsAFixedValueFreeRejection(string policy)
    {
        AssertFixedRejection(await RunWithPolicy("c4-malformed", run => File.WriteAllText(Path.Combine(run, WorkspacePolicyLoader.FileName), policy)), "W216");
    }

    /// <summary>The CLI's own parse of the same content: a diagnostic, never an exception.</summary>
    [Theory]
    [MemberData(nameof(MalformedPolicies))]
    public void ATC4_ParsingAMalformedPolicyGivesDiagnosticsWithoutThrowing(string policy)
    {
        var result = WorkspacePolicyLoader.Parse(Path.Combine(_dir, WorkspacePolicyLoader.FileName), policy);
        Assert.False(result.IsValid);
        Assert.NotEmpty(result.Diagnostics);
    }

    /// <summary>Only the run directory's own regular, singly linked file is read.</summary>
    [Fact]
    public async Task ATC4_TheStagedFileReaderRefusesWhatTheParentDidNotStage()
    {
        var run = Path.Combine(_dir, "c4-reader");
        Directory.CreateDirectory(run);
        var staged = Path.Combine(run, "staged.bin");
        File.WriteAllText(staged, "staged");
        Assert.Equal("staged", Encoding.UTF8.GetString(WorkerRunDirectory.ReadOnce(staged, 1024)));

        // Each read is bounded: a reader that blocks (a FIFO opened for reading waits for a writer)
        // is a failure to report, not a hang. A blocked FIFO read is released by opening its write end.
        var refused = new List<string>();
        async Task Refuses(string label, string path)
        {
            var read = Task.Factory.StartNew(() => WorkerRunDirectory.ReadOnce(path, 1024), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                await read.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                refused.Add(label + ": the read blocked");
                using (File.OpenHandle(path, FileMode.Open, FileAccess.Write))
                {
                    _output.WriteLine($"{label}: released the blocked reader");
                }
                return;
            }
            catch (Exception ex)
            {
                // Classified below from the task itself.
                _output.WriteLine($"{label}: {ex.GetType().Name}");
            }
            if (read.IsCompletedSuccessfully)
                refused.Add(label + ": read");
            else if (read.Exception?.InnerException is IOException)
                _output.WriteLine($"{label}: refused");
            else
                refused.Add(label + ": " + read.Exception?.InnerException?.GetType().Name);
        }
        Directory.CreateDirectory(Path.Combine(run, "a-directory"));
        await Refuses("directory", Path.Combine(run, "a-directory"));
        await Refuses("missing", Path.Combine(run, "missing.bin"));
        HardLink(staged, Path.Combine(_dir, "elsewhere.bin"));
        await Refuses("hard link (this name)", staged);
        await Refuses("hard link (other name)", Path.Combine(_dir, "elsewhere.bin"));
        if (!OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(_dir, "outside.bin"), "outside");
            File.CreateSymbolicLink(Path.Combine(run, "link.bin"), Path.Combine(_dir, "outside.bin"));
            await Refuses("symbolic link", Path.Combine(run, "link.bin"));
            Directory.CreateSymbolicLink(Path.Combine(_dir, "linked-run"), run);
            File.WriteAllText(Path.Combine(run, "via-link.bin"), "x");
            await Refuses("directory reached through a link", Path.Combine(_dir, "linked-run", "via-link.bin"));
            Assert.Equal(0, MkFifo(Path.Combine(run, "fifo.bin"), Convert.ToUInt32("600", 8)));
            await Refuses("fifo", Path.Combine(run, "fifo.bin"));
        }
        Assert.Empty(refused);
    }

    [Fact]
    public void ATC4_AConsumedStagedFileIsRemoved()
    {
        var run = Path.Combine(_dir, "c4-consume");
        Directory.CreateDirectory(run);
        var staged = Path.Combine(run, "identity.envelope");
        File.WriteAllText(staged, "envelope");
        Assert.Equal("envelope", Encoding.UTF8.GetString(WorkerRunDirectory.ReadOnce(staged, 1024, consume: true)));
        Assert.False(File.Exists(staged));
    }

    [Fact]
    public async Task ATC4_PositiveControl_ASinglyLinkedPolicyAndNoPolicyAreAccepted()
    {
        Assert.Equal("accepted", (await RunWithPolicy("c4-ok", run => File.WriteAllText(Path.Combine(run, WorkspacePolicyLoader.FileName), ValidPolicy), bindPolicy: true)).Outcome);
        Assert.Equal("accepted", (await RunWithPolicy("c4-none", _ => { })).Outcome);
    }

    // ── AT-C5: end-to-end deadlines and diagnostic release ──────────────────────────────────────

    /// <summary>
    /// A gate that blocks its caller synchronously, before returning a task, until the test releases it
    /// (or a safety cap passes), then answers. <see cref="Answered"/> completes when the gate's own
    /// thread has answered, so a test can show what the launcher reported before that and release
    /// the thread before it ends.
    /// </summary>
    private sealed class BlockingGate(bool answer, bool released = false) : IWorkerDeliveryGate, IDisposable
    {
        private static readonly TimeSpan Cap = TimeSpan.FromMinutes(2);
        private readonly ManualResetEventSlim _release = new(released);
        private readonly TaskCompletionSource _answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool? SawCancellation { get; private set; }
        public Task Answered => _answered.Task;
        public bool HasAnswered => _answered.Task.IsCompleted;

        private int _entered;

        public void Release() => _release.Set();

        public Task<bool> TryEnterDeliveryPossibleAsync(WorkerAttemptBinding binding, CancellationToken cancellationToken)
        {
            Interlocked.Exchange(ref _entered, 1);
            var releasedInTime = _release.Wait(Cap);
            SawCancellation = cancellationToken.IsCancellationRequested;
            _answered.TrySetResult();
            return releasedInTime ? Task.FromResult(answer) : throw new TimeoutException("the test never released the gate");
        }

        public void Dispose()
        {
            // Release the gate's thread and see it end, so no test leaves it running.
            _release.Set();
            if (Volatile.Read(ref _entered) == 1 && !_answered.Task.Wait(TimeSpan.FromSeconds(30)))
                throw new InvalidOperationException("the gate's thread did not end after release");
            _release.Dispose();
        }
    }

    /// <summary>True when <paramref name="task"/> ends (in any state) within <paramref name="bound"/>.</summary>
    private static async Task<bool> SettlesWithin(Task task, TimeSpan bound)
    {
        try
        {
            await task.WaitAsync(bound);
        }
        catch (TimeoutException)
        {
            return task.IsCompleted;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // An ended copy or read that failed has still ended; its content is what the assertions use.
            return true;
        }
        return true;
    }

    private ColdWorkerLaunchRequest FakeRequest(string behavior, string run, TimeSpan gateTimeout, Dictionary<string, string>? extra = null)
    {
        var probe = Hold(WorkerExecutableSelection.Resolve(Bin, ProbeApphost, "etl-sql-worker-channel-probe.dll"));
        var environment = new Dictionary<string, string>
        {
            ["ETLSQL_FAKE_WORKER"] = behavior,
            ["ETLSQL_FAKE_BUILD"] = probe.Build,
            ["ETLSQL_FAKE_TEST_PID"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["ETLSQL_FAKE_MARKER"] = Path.Combine(_dir, "fake.pid"),
        };
        foreach (var (name, value) in extra ?? []) environment[name] = value;
        return new()
        {
            Executable = probe,
            Assignment = HostAssignment(Path.Combine(_dir, run)),
            ExpectedBuild = probe.Build,
            StartupTimeout = TimeSpan.FromSeconds(30),
            AcceptanceTimeout = TimeSpan.FromSeconds(30),
            ResultTimeout = TimeSpan.FromSeconds(30),
            DeliveryTimeout = TimeSpan.FromSeconds(5),
            GateTimeout = gateTimeout,
            ExitTimeout = TimeSpan.FromSeconds(5),
            TerminationTimeout = TimeSpan.FromSeconds(10),
            DiagnosticsDrainTimeout = TimeSpan.FromSeconds(2),
            AdditionalEnvironment = environment,
        };
    }

    [Fact]
    public async Task ATC5_AGateThatBlocksSynchronouslyIsBoundedByTheGateTimeout()
    {
        using var gate = new BlockingGate(answer: false);
        var clock = Stopwatch.StartNew();
        var outcome = await ColdWorkerLauncher.RunAsync(FakeRequest("complete", "c5-timeout", TimeSpan.FromSeconds(2)), gate).WaitAsync(Bound);
        clock.Stop();
        _output.WriteLine($"observed: {outcome.Observation} {outcome.Reason} in {clock.Elapsed.TotalSeconds:F1}s");
        Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.DeliveryGateTimeout, outcome.Reason);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12), $"returned after {clock.Elapsed.TotalSeconds:F1}s"); // flaky-time-bound-ok: the gate timeout is 2 s, so a passing run returns in about 2 s; a hang is cut off by WaitAsync(Bound)
    }

    [Fact]
    public async Task ATC5_CancellationEndsTheWaitForAGateThatBlocksSynchronously()
    {
        using var gate = new BlockingGate(answer: true);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var clock = Stopwatch.StartNew();
        var outcome = await ColdWorkerLauncher.RunAsync(FakeRequest("complete", "c5-cancel", TimeSpan.FromSeconds(60)), gate, cancel.Token).WaitAsync(Bound);
        clock.Stop();
        _output.WriteLine($"observed: {outcome.Observation} {outcome.Reason} cancelled={outcome.Cancelled} in {clock.Elapsed.TotalSeconds:F1}s");
        Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation);
        Assert.True(outcome.Cancelled);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12), $"returned after {clock.Elapsed.TotalSeconds:F1}s"); // flaky-time-bound-ok: cancellation fires at 2 s against a 60 s budget, so only a cancellation that is ignored comes near the bound
    }

    /// <summary>A gate answering yes after the launcher gave up authorizes nothing: the attempt stays not delivered.</summary>
    [Fact]
    public async Task ATC5_ALateGateApprovalAuthorizesNoDelivery()
    {
        using var gate = new BlockingGate(answer: true);
        var outcome = await ColdWorkerLauncher.RunAsync(FakeRequest("complete", "c5-late", TimeSpan.FromSeconds(1)), gate).WaitAsync(Bound);
        _output.WriteLine($"observed: {outcome.Observation} {outcome.Reason} gate-answered-before-return={gate.HasAnswered}");
        // The launcher reported before the gate answered at all.
        Assert.False(gate.HasAnswered);
        Assert.Equal(ColdWorkerObservation.NotDelivered, outcome.Observation);
        Assert.Equal(ColdWorkerReasons.DeliveryGateTimeout, outcome.Reason);
        // The late "yes" arrives, and the gate was told the launcher had stopped waiting.
        gate.Release();
        await gate.Answered.WaitAsync(Bound);
        Assert.True(gate.SawCancellation);
    }

    /// <summary>
    /// A descendant that keeps the diagnostic stream open and writing: after the drain bound the
    /// launcher must release its end of that stream, which the descendant sees as a failed write.
    /// </summary>
    [Fact]
    public async Task ATC5_TheDiagnosticStreamIsReleasedAfterTheDrainBound()
    {
        var released = Path.Combine(_dir, "descendant-released");
        var clock = Stopwatch.StartNew();
        using var gate = new BlockingGate(true, released: true);
        var outcome = await ColdWorkerLauncher.RunAsync(FakeRequest("stderr-held-writing", "c5-stderr", TimeSpan.FromSeconds(5),
            new Dictionary<string, string> { ["ETLSQL_FAKE_RELEASE_MARKER"] = released }), gate).WaitAsync(Bound);
        var returned = clock.Elapsed;
        _output.WriteLine($"observed: {outcome.Observation} stderr-complete={outcome.StandardErrorComplete} returned={returned.TotalSeconds:F1}s");
        Assert.Equal(ColdWorkerObservation.Completed, outcome.Observation);
        Assert.False(outcome.StandardErrorComplete);
        Assert.True(outcome.DiagnosticsReleased);
        Assert.True(returned < TimeSpan.FromSeconds(20), $"returned after {returned.TotalSeconds:F1}s"); // flaky-time-bound-ok: the drain bound is 5 s; a launcher that keeps the stream waits for the descendant, which writes for 5 minutes
        // The descendant exits as soon as a write fails; it is bound to the test process otherwise.
        Assert.True(File.Exists(released + ".pid"), "the descendant never started");
        var pid = int.Parse(File.ReadAllText(released + ".pid"), System.Globalization.CultureInfo.InvariantCulture);
        Process? descendant = null;
        try
        {
            descendant = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            _output.WriteLine("the descendant had already exited");
        }
        using (descendant)
        {
            if (descendant is not null && !await SettlesWithin(descendant.WaitForExitAsync(), TimeSpan.FromSeconds(10)))
            {
                descendant.Kill();
                Assert.Fail("the launcher still holds the diagnostic stream 10 s after returning");
            }
        }
        Assert.True(File.Exists(released), "the descendant ended without seeing its diagnostic stream released");
    }

    [Fact]
    public async Task ATC5_PositiveControl_APromptGateDeliversAndCompletes()
    {
        using var gate = new BlockingGate(true, released: true);
        var outcome = await ColdWorkerLauncher.RunAsync(FakeRequest("complete", "c5-ok", TimeSpan.FromSeconds(5)), gate).WaitAsync(Bound);
        Assert.Equal(ColdWorkerObservation.Completed, outcome.Observation);
        Assert.True(outcome.StandardErrorComplete);
        Assert.True(outcome.DiagnosticsReleased);
    }
}
