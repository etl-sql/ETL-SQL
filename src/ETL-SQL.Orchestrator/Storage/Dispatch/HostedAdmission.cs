using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

/// <summary>A script admission binds for a hosted run: the canonical name the run resolves it to, and its text.</summary>
internal sealed record ResolvedInclude(string CanonicalName, string Text);

/// <summary>How a hosted attempt left <see cref="HostedAdmission"/>.</summary>
internal enum HostedAdmissionStatus
{
    /// <summary>The authorized delegate ran once, with the grant.</summary>
    Ran,

    /// <summary>The script is not the one the attempt was admitted with; nothing was asked of the store.</summary>
    ScriptMismatch,

    /// <summary>The script can reach a route unsupported for DD execution; the attempt was closed as undelivered.</summary>
    UnsupportedRoute,

    /// <summary>The store gave no acknowledged single-use AUTH; nothing ran.</summary>
    NotAuthorized,
}

/// <summary>
/// The result of <see cref="HostedAdmission.RunAsync{T}"/>. <paramref name="Authorization"/> is the T3-R1 outcome when
/// one was asked for; <paramref name="Closure"/> is the T4 outcome after an E-6 refusal.
/// </summary>
internal sealed record HostedAdmissionResult<T>(
    HostedAdmissionStatus Status,
    T? Value,
    IReadOnlyList<RouteRefusal> Refusals,
    DispatchOutcome<AuthorizationGrant>? Authorization = null,
    DispatchOutcome<TerminalRecord>? Closure = null);

/// <summary>
/// durable dispatch c3, the design contract C-I1: the one admission boundary of a hosted attempt. It owns the executor invocation. In order:
/// the script must be the exact one the attempt is bound to; the script must not reach a route unsupported for DD
/// execution, or the attempt is closed as conclusively undelivered (T4); and the store must acknowledge
/// the single-use T3-R1 AUTH. Only then does the authorized delegate run, once, with the grant. Every
/// execution-specific effect (staging, script write, process handoff, connector open, gateway submission) belongs
/// inside that delegate. Dormant: it lives inside the durable dispatch dormancy perimeter, and no executor calls it yet (durable dispatch c4).
/// </summary>
/// <param name="resolveIncluded">
/// Resolves a literal RUN SCRIPT target, given the canonical name of the script that includes it (null for the bound
/// script itself), to the canonical name and text the run will use, or null when it cannot. Record 46a B-2. Without
/// one, every include is refused. A resolver that names a script differently from the run only makes the run fail
/// closed at use (B-3).
/// </param>
internal sealed class HostedAdmission(
    DispatchAuthorityStore store, DispatchNode node, Func<string, string?> connectorTypeOf,
    Func<string, string?, ResolvedInclude?>? resolveIncluded = null)
{
    /// <summary>The deepest chain of includes admission binds; deeper ones are refused.</summary>
    public const int MaxIncludeDepth = 8;

    /// <summary>
    /// Record 42 TTE-2: whether the admitted script can have no effect, judged against the same catalog as the
    /// route check. A script that includes another is never effect-free.
    /// </summary>
    public bool IsEffectFree(string scriptText) => NoEffectClassifier.IsEffectFree(scriptText, connectorTypeOf);

    /// <summary>
    /// The binding an attempt of this script is admitted under: its length and the digest composed
    /// from the script and the manifest of the scripts it includes, as this admission's resolver resolves them. A run
    /// admitted under it passes the binding check only with the same script and the same included texts.
    /// </summary>
    public ScriptBinding BindingOf(ReadOnlyMemory<byte> script, string executorKind)
    {
        var (manifest, _) = Bind(Encoding.UTF8.GetString(script.Span));
        return new(ArtifactBinding.ComposeDigest(script.Span, manifest), script.Length, executorKind);
    }

    /// <summary>The most distinct inclusions (script and caller context) one admission walks; past it, refused.</summary>
    public const int MaxIncludeVisits = 256;

    /// <summary>
    /// The most characters of included script text one snapshot captures; past it, refused. A one-shot child receives
    /// the snapshot on stdin, whose payload is capped at <see cref="ETL_SQL.Core.Governance.WorkerRunInputs.MaximumChars"/>,
    /// and JSON may escape a character as six, so the cap leaves that room.
    /// </summary>
    public const int MaxSnapshotChars = ETL_SQL.Core.Governance.WorkerProtocol.WorkerAssignmentReader.MaximumIncludeChars;

    /// <summary>The T4 reason recorded when E-6 refuses an attempt.</summary>
    public const string UnsupportedRouteReason = "UNSUPPORTED_ROUTE";

    /// <summary>
    /// What an attempt of this script is admitted under, the included texts it may run, and whether a hosted run supports
    /// it. All three come from one reading of the included scripts, so the run gets the texts that were authorized.
    /// </summary>
    public (ScriptBinding Binding, ArtifactBinding Includes, bool Supported) Capture(ReadOnlyMemory<byte> script, string executorKind)
    {
        var (manifest, refusals) = Bind(Encoding.UTF8.GetString(script.Span));
        return (new(ArtifactBinding.ComposeDigest(script.Span, manifest), script.Length, executorKind), manifest, refusals.Count == 0);
    }

    /// <summary>For an executor that runs the script in this process, where the attached manifest is enforced.</summary>
    public Task<HostedAdmissionResult<T>> RunAsync<T>(
        string attemptId,
        ScriptBinding binding,
        ReadOnlyMemory<byte> script,
        ExecutorProducer executor,
        Func<AuthorizationGrant, CancellationToken, Task<T>> authorized,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorized);
        return RunAsync(attemptId, binding, script, executor, (grant, _, ct) => authorized(grant, ct),
            enforcesManifest: true, cancellationToken);
    }

    /// <summary>
    /// The authorized delegate receives the admitted manifest. <paramref name="enforcesManifest"/> states that wherever
    /// the script runs verifies each included script against that manifest before it runs: in this
    /// process, where it is attached, or in a child that is handed it. When false, any include is refused before AUTH,
    /// because nothing would verify the included script the executor reads.
    /// </summary>
    public async Task<HostedAdmissionResult<T>> RunAsync<T>(
        string attemptId,
        ScriptBinding binding,
        ReadOnlyMemory<byte> script,
        ExecutorProducer executor,
        Func<AuthorizationGrant, ArtifactBinding, CancellationToken, Task<T>> authorized,
        bool enforcesManifest,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(attemptId);
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(authorized);

        // B-2: the included scripts are read and bound before the store is asked anything, so the binding check
        // covers them: an attempt whose script or any included script differs from the admitted one touches nothing.
        var scriptText = Encoding.UTF8.GetString(script.Span);
        var (manifest, refusals) = Bind(scriptText);
        if (!Matches(binding, script.Span, manifest))
            return new(HostedAdmissionStatus.ScriptMismatch, default, []);

        // B-3 holds only where the manifest is enforced. An executor that does not enforce it (a sandbox) would read
        // each included script itself, unverified, so there an include is refused.
        if (!enforcesManifest && manifest.Artifacts.Count > 0)
            refusals = [.. refusals, .. EffectRouteClassifier.Analyze(scriptText, connectorTypeOf).Includes
                .Select(include => new RouteRefusal(UnsupportedRoute.IncludedScript, include.Line, "RUN SCRIPT"))];

        if (refusals.Count > 0)
        {
            // Not retryable: the same script refuses the same way on every attempt.
            var closure = await store.CloseUndeliveredAsync(attemptId, UnsupportedRouteReason, retryable: false, cancellationToken)
                .ConfigureAwait(false);
            return new(HostedAdmissionStatus.UnsupportedRoute, default, refusals, Closure: closure);
        }

        var authorization = await store.AuthorizeR1Async(attemptId, executor, node, cancellationToken).ConfigureAwait(false);
        // Only an acknowledged outcome is a grant. A replay is a record for reconciliation, and a withheld,
        // unknown, refused or rolled-back outcome grants nothing.
        if (authorization is not { Kind: DispatchOutcomeKind.Acknowledged, Value: { } grant })
            return new(HostedAdmissionStatus.NotAuthorized, default, [], authorization);

        // B-3: the run executes the included texts captured here and verifies each against the manifest. The snapshot
        // is attached in this process and handed to the executor, which carries it to wherever the script runs.
        T value;
        using (ArtifactBinding.Attach(manifest))
            value = await authorized(grant, manifest, cancellationToken).ConfigureAwait(false);
        return new(HostedAdmissionStatus.Ran, value, [], authorization);
    }

    /// <summary>
    /// Classifies the script and, transitively, every script it includes by a literal target, and returns the
    /// manifest of included scripts. A refusal inside an included script is reported on the line of the top-level
    /// RUN SCRIPT that reaches it.
    /// </summary>
    private (ArtifactBinding Manifest, IReadOnlyList<RouteRefusal> Refusals) Bind(string scriptText)
    {
        var bound = new Dictionary<string, (BoundArtifact Artifact, ScriptAnalysis Analysis)>(StringComparer.Ordinal);
        var visits = new HashSet<string>(StringComparer.Ordinal);
        var refusals = new List<RouteRefusal>();
        var analysis = EffectRouteClassifier.Analyze(scriptText, connectorTypeOf);
        refusals.AddRange(analysis.Refusals);
        foreach (var include in analysis.Includes)
            BindIncluded(include.Target, includedFrom: null, include.Line, depth: 1, analysis.ProceduresDefined, bound, visits, refusals);
        // The snapshot carries every included text; one too large to hand to a child is refused, never truncated.
        if (bound.Values.Sum(entry => (long)entry.Artifact.Text!.Length) > MaxSnapshotChars)
            refusals.AddRange(analysis.Includes.Select(include => new RouteRefusal(UnsupportedRoute.UnresolvedDependency, include.Line, "RUN SCRIPT")));
        return (new ArtifactBinding(bound.Values.Select(entry => entry.Artifact)), refusals.Distinct().OrderBy(r => r.Line).ThenBy(r => r.Route).ToArray());
    }

    private void BindIncluded(
        string target, string? includedFrom, int line, int depth, IReadOnlySet<string> callerProcedures,
        Dictionary<string, (BoundArtifact Artifact, ScriptAnalysis Analysis)> bound, HashSet<string> visits, List<RouteRefusal> refusals)
    {
        if (depth > MaxIncludeDepth || resolveIncluded?.Invoke(target, includedFrom) is not { } included)
        {
            refusals.Add(new(UnsupportedRoute.UnresolvedDependency, line, "RUN SCRIPT"));
            return;
        }

        // A script reached more than once is bound once, but each inclusion is checked in its own caller's context.
        var digest = ArtifactBinding.DigestOf(included.Text);
        if (bound.TryGetValue(included.CanonicalName, out var earlier))
        {
            if (!string.Equals(earlier.Artifact.Sha256, digest, StringComparison.Ordinal))
            {
                // The host returned different text for the same script within one admission: nothing is bound.
                refusals.Add(new(UnsupportedRoute.UnresolvedDependency, line, "RUN SCRIPT"));
                return;
            }
        }
        else
        {
            // The captured text is what the run executes (the execution snapshot), so it is the text classified here.
            earlier = (new(included.CanonicalName, digest, included.Text), EffectRouteClassifier.Analyze(included.Text, connectorTypeOf));
            bound[included.CanonicalName] = earlier;
        }

        // An inclusion already walked at the same depth in the same caller context adds nothing, and a graph that fans
        // out past the visit cap is refused rather than walked.
        if (!visits.Add(VisitKey(included.CanonicalName, depth, callerProcedures))) return;
        if (visits.Count > MaxIncludeVisits)
        {
            refusals.Add(new(UnsupportedRoute.UnresolvedDependency, line, "RUN SCRIPT"));
            return;
        }

        var analysis = earlier.Analysis;
        refusals.AddRange(analysis.Refusals.Select(refusal => refusal with { Line = line }));
        // The including script was classified on the procedures it defines. An include that drops a procedure, or
        // redefines one the including script defines, changes what an admitted call runs: refused, fail closed.
        foreach (var name in analysis.ProceduresDropped.Concat(analysis.ProceduresDefined.Where(callerProcedures.Contains)))
            refusals.Add(new(UnsupportedRoute.UnresolvedProcedure, line, name));
        var visible = new HashSet<string>(callerProcedures, StringComparer.OrdinalIgnoreCase);
        visible.UnionWith(analysis.ProceduresDefined);
        foreach (var nested in analysis.Includes)
            BindIncluded(nested.Target, included.CanonicalName, line, depth + 1, visible, bound, visits, refusals);
    }

    /// <summary>
    /// An unambiguous key for one inclusion: every part is length-prefixed, and procedure names compare as the
    /// procedure check does (case-insensitive), so two different contexts never share a key.
    /// </summary>
    internal static string VisitKey(string canonicalName, int depth, IReadOnlySet<string> callerProcedures)
    {
        var key = new StringBuilder();
        void Part(string value) => key.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        Part(canonicalName);
        Part(depth.ToString(CultureInfo.InvariantCulture));
        foreach (var name in callerProcedures.Select(n => n.ToUpperInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            Part(name);
        return key.ToString();
    }

    private static bool Matches(ScriptBinding binding, ReadOnlySpan<byte> script, ArtifactBinding manifest) =>
        script.Length == binding.Length
        && string.Equals(ArtifactBinding.ComposeDigest(script, manifest), binding.Sha256, StringComparison.OrdinalIgnoreCase);
}
