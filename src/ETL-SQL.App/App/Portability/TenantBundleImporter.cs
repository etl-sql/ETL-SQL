using System.Text;
using System.Text.Json;
using ETL_SQL.Core.Portability;
using ETL_SQL.Orchestrator.Storage;

namespace ETL_SQL.App.Portability;

/// <summary>One planned change at the target, in the Portal's existing detection vocabulary.</summary>
public sealed record PortalPlanEntry(string Kind, string Name, string Action);

/// <summary>
/// What happens when the target already has an object the bundle also carries.
/// </summary>
/// <remarks>
/// Only two values, and that is a consequence of how the Portal half is applied rather than an
/// oversight. The bundle's Portal payload is a declarative script executed by the engine as a whole,
/// so there is no seam at which one colliding object could be skipped or renamed while the rest of
/// the script proceeds. §5.2's <c>skip</c> and <c>rename</c> need per-object application — a
/// server-side import endpoint — and offering them here would be a flag that cannot keep its promise.
/// </remarks>
public enum TenantImportCollisionPolicy
{
    /// <summary>Refuse the import if the target already holds anything the bundle carries.</summary>
    Fail,

    /// <summary>Run the script anyway and let its own statement semantics decide.</summary>
    Proceed
}

/// <summary>Applies the Portal half of a bundle. Implemented by executing the script via the engine.</summary>
public interface IPortalConfigurationTarget
{
    Task<IReadOnlyList<PortalPlanEntry>> PlanAsync(
        string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct);

    Task ApplyAsync(
        string script, IReadOnlyDictionary<string, string> bindings, CancellationToken ct);
}

/// <summary>Applies the Orchestrator half. Wraps <c>OrchestratorPromotionPackageService.ImportAsync</c>.</summary>
public interface IOrchestratorPackageTarget
{
    /// <summary>
    /// Returns a refusal message when this target must not receive <paramref name="package"/>, or
    /// null to proceed. Runs before any mutation, including on a dry run.
    /// </summary>
    Task<string?> CheckTargetAsync(OrchestratorPromotionPackageService.Package package, CancellationToken ct)
        => Task.FromResult<string?>(null);

    Task<int> ImportAsync(
        OrchestratorPromotionPackageService.Package package, bool leaveDisabled, CancellationToken ct);
}

public sealed record TenantImportOptions(
    IReadOnlyDictionary<string, string> Bindings,
    string? OperatorPublicKeyFile = null,
    // COMPAT_BREAK: 0.24. Import requires a verified operator signature unless the caller opts out.
    bool RequireSignature = true,
    string? RecipientPrivateKeyFile = null,
    string? RecipientPassphrase = null,
    TenantImportCollisionPolicy CollisionPolicy = TenantImportCollisionPolicy.Fail,
    bool DryRun = false,
    string? ExpectedBaseConsistencyPointDigest = null);

/// <summary>
/// The target's applied-bundle record (SA33) and the tenant key it is kept under: the target tenant,
/// or the empty string for an unbound single-tenant target.
/// </summary>
public sealed record TenantImportLineageTarget(ITenantImportLineageStore Store, string TargetTenant);

public sealed record TenantImportResult(
    TenantPortabilityExitCode ExitCode,
    bool Applied,
    IReadOnlyList<PortalPlanEntry> Plan,
    IReadOnlyList<TenantBundleFinding> Findings,
    int OrchestratorObjects,
    string? RefusalReason = null);

/// <summary>
/// Imports a tenant bundle into a target deployment (tenant-portability.md §11).
/// </summary>
/// <remarks>
/// Two rules shape the whole flow. Nothing mutates until preflight passes, so a bundle that is
/// inauthentic, tampered with, or missing target bindings cannot half-apply. And everything that
/// executes work — jobs, schedules, subscriptions, service accounts — arrives disabled, because an
/// import that starts running the tenant's pipelines against a half-bound environment is worse than
/// one that requires a deliberate activation.
/// </remarks>
public static class TenantBundleImporter
{
    public static async Task<TenantImportResult> ImportAsync(
        string bundleRoot,
        TenantImportOptions options,
        IPortalConfigurationTarget portal,
        IOrchestratorPackageTarget? orchestrator = null,
        CancellationToken ct = default,
        TenantImportLineageTarget? lineage = null,
        TenantChunkedContentImport? chunkedContent = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(portal);

        var preflight = await TenantPortabilityInspector.PreflightAsync(
            bundleRoot, options.OperatorPublicKeyFile, options.RequireSignature,
            [.. options.Bindings.Keys], ct).ConfigureAwait(false);

        if (!preflight.CanProceed)
        {
            return new TenantImportResult(preflight.ExitCode, Applied: false, [], preflight.Findings, 0,
                preflight.ExitCode == TenantPortabilityExitCode.BindingsRequired
                    ? "The target has not supplied every binding the bundle requires: " +
                      string.Join(", ", preflight.RequiredBindings.Select(b => b.LogicalId))
                    : "The bundle did not pass validation; nothing was applied.");
        }

        var manifest = preflight.Manifest!;
        var isDelta = manifest.ExportMode is TenantBundleExportMode.IncrementalDelta
            or TenantBundleExportMode.FinalCutoverDelta;
        TenantAppliedPoint? claim = null;
        var resumes = false;
        if (lineage is null)
        {
            // No durable record: the operator-supplied base is the only check available.
            if (isDelta && !string.Equals(manifest.BaseConsistencyPointDigest,
                    options.ExpectedBaseConsistencyPointDigest, StringComparison.OrdinalIgnoreCase))
                return Refused(preflight,
                    "The delta does not continue from the target's certified consistency point. " +
                    "Refusing an out-of-order, replayed, or mixed-source delta before mutation.");
        }
        else
        {
            var head = await lineage.Store.ReadHeadAsync(lineage.TargetTenant, ct).ConfigureAwait(false);
            var digest = manifest.DeclaredConsistencyPoint?.Digest;
            var recorded = !string.IsNullOrWhiteSpace(digest)
                && await lineage.Store.ContainsAsync(lineage.TargetTenant, digest, ct).ConfigureAwait(false);
            var decision = TenantImportLineageRules.Check(manifest, head, recorded);
            if (decision.Refusal is not null)
                return Refused(preflight, decision.Refusal);

            // An operator-supplied base is still honoured, as an extra assertion over the record.
            if (isDelta && !string.IsNullOrWhiteSpace(options.ExpectedBaseConsistencyPointDigest)
                && !decision.Resumes
                && !string.Equals(head?.ConsistencyDigest, options.ExpectedBaseConsistencyPointDigest,
                    StringComparison.OrdinalIgnoreCase))
                return Refused(preflight,
                    $"--base-consistency-point does not match the target's last applied consistency point " +
                    $"'{head?.ConsistencyDigest}'. Nothing was applied.");

            resumes = decision.Resumes;
            if (decision.Resumes)
                claim = head;
            else if (decision.Record)
                claim = new TenantAppliedPoint(
                    lineage.TargetTenant,
                    (head?.Sequence ?? 0) + 1,
                    manifest.BundleId,
                    manifest.TenantExportIdentity,
                    manifest.ExportMode,
                    isDelta ? manifest.BaseConsistencyPointDigest?.ToLowerInvariant() : null,
                    digest!.ToLowerInvariant(),
                    manifest.ExportMode == TenantBundleExportMode.FinalCutoverDelta,
                    TenantAppliedPointState.Applying,
                    DateTimeOffset.UtcNow);
        }
        var script = Encoding.UTF8.GetString(await ReadComponentAsync(
            bundleRoot, manifest, "catalog:portal-configuration", options, ct).ConfigureAwait(false));

        var plan = await portal.PlanAsync(script, options.Bindings, ct).ConfigureAwait(false);
        var collisions = plan
            .Where(p => string.Equals(p.Action, "Collision", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (collisions.Length > 0 && options.CollisionPolicy == TenantImportCollisionPolicy.Fail)
        {
            return new TenantImportResult(TenantPortabilityExitCode.BundleInvalid, Applied: false,
                plan, preflight.Findings, 0,
                $"The target already holds {collisions.Length} object(s) this bundle carries: " +
                string.Join(", ", collisions.Select(c => $"{c.Kind} '{c.Name}'")) +
                ". Re-run with an explicit collision policy, or resolve them at the target first.");
        }

        OrchestratorPromotionPackageService.Package? package = null;
        var packageComponent = manifest.Components
            .FirstOrDefault(c => c.LogicalId == "catalog:orchestrator-promotion");
        if (packageComponent is not null && orchestrator is not null)
        {
            var json = Encoding.UTF8.GetString(await ReadComponentAsync(
                bundleRoot, manifest, packageComponent.LogicalId, options, ct).ConfigureAwait(false));
            package = JsonSerializer.Deserialize<OrchestratorPromotionPackageService.Package>(json)
                ?? throw new TenantBundleCompositionException(
                    "The bundle's Orchestrator promotion payload did not deserialize.");

            // Checked before anything mutates, and on a dry run, so a refusal never leaves the
            // Portal half applied without its Orchestrator half.
            var refusal = await orchestrator.CheckTargetAsync(package, ct).ConfigureAwait(false);
            if (refusal is not null)
                return new TenantImportResult(TenantPortabilityExitCode.BundleInvalid, Applied: false,
                    plan, preflight.Findings, 0, refusal);
        }

        // SA34: large content is reassembled and every stored and plaintext chunk hash verified into
        // local staging before anything is written, so a tampered, missing or reordered chunk refuses
        // the whole bundle with nothing applied. A dry run verifies too.
        StagedChunkedContent? staged = null;
        if (manifest.ChunkedContent is { Count: > 0 } chunked)
        {
            if (chunkedContent is null)
                return new TenantImportResult(TenantPortabilityExitCode.BundleInvalid, Applied: false, plan,
                    preflight.Findings, 0,
                    $"The bundle carries {chunked.Count} chunked content item(s), but no chunk store was supplied " +
                    "to read them from. Nothing was applied.");
            var (verified, refusal) = await StagedChunkedContent.StageAsync(manifest, chunkedContent, ct)
                .ConfigureAwait(false);
            if (refusal is not null)
                return new TenantImportResult(TenantPortabilityExitCode.BundleInvalid, Applied: false, plan,
                    preflight.Findings, 0, refusal);
            staged = verified;
        }
        await using var stagedScope = staged;

        if (options.DryRun)
        {
            return new TenantImportResult(TenantPortabilityExitCode.Ok, Applied: false, plan,
                preflight.Findings, 0, "Dry run: the plan above was computed and nothing was applied.");
        }

        // Claimed before mutation: a concurrent import of the same tenant loses here, not halfway in.
        if (claim is not null && !resumes
            && !await lineage!.Store.TryReserveAsync(claim, ct).ConfigureAwait(false))
            return new TenantImportResult(TenantPortabilityExitCode.BundleInvalid, Applied: false, plan,
                preflight.Findings, 0,
                "Another import recorded a bundle for this tenant first. Nothing was applied; re-check the " +
                "tenant's applied bundles and import the next one in order.");

        // A failure below leaves the claim in the Applying state on purpose: the target may be partly
        // changed, so only a re-run of this same bundle may continue, never a different one on top.
        var orchestratorObjects = 0;
        // Content first: the Portal and Orchestrator halves may reference it.
        if (staged is not null)
            await staged.WriteAsync(chunkedContent!.Target, ct).ConfigureAwait(false);
        await portal.ApplyAsync(script, options.Bindings, ct).ConfigureAwait(false);
        if (package is not null)
        {
            // leaveDisabled is not configurable. An import that starts executing the tenant's
            // pipelines against a freshly bound environment is the failure mode this guards.
            orchestratorObjects = await orchestrator!
                .ImportAsync(package, leaveDisabled: true, ct).ConfigureAwait(false);
        }

        if (claim is not null)
            await lineage!.Store.MarkAppliedAsync(claim.TargetTenant, claim.Sequence, ct).ConfigureAwait(false);

        return new TenantImportResult(TenantPortabilityExitCode.Ok, Applied: true, plan,
            preflight.Findings, orchestratorObjects);
    }

    private static TenantImportResult Refused(TenantPortabilityPreflight preflight, string reason) =>
        new(TenantPortabilityExitCode.BundleInvalid, Applied: false, [], preflight.Findings, 0, reason);

    /// <summary>
    /// Reads a component, decrypting when the bundle is encrypted and verifying the plaintext against
    /// the hash the manifest recorded before encryption. The stored-bytes hash was already checked by
    /// validation; this is the other half, and it is what catches a payload that decrypts to
    /// something other than what was exported.
    /// </summary>
    private static async Task<byte[]> ReadComponentAsync(
        string bundleRoot, TenantBundleManifest manifest, string logicalId,
        TenantImportOptions options, CancellationToken ct)
    {
        var component = manifest.Components.FirstOrDefault(c => c.LogicalId == logicalId)
            ?? throw new TenantBundleCompositionException(
                $"The bundle does not contain '{logicalId}'.");

        var stored = await File.ReadAllBytesAsync(
            Path.Combine(bundleRoot, component.Path), ct).ConfigureAwait(false);

        if (manifest.Encryption?.Encrypted != true) return stored;

        if (string.IsNullOrWhiteSpace(options.RecipientPrivateKeyFile))
        {
            throw new TenantBundleCompositionException(
                "This bundle is encrypted to a tenant recipient key, but no private key was supplied. " +
                "Only the tenant can decrypt it — by design.");
        }

        var plaintext = await TenantBundleCrypto.DecryptAsync(
            stored, options.RecipientPrivateKeyFile!, options.RecipientPassphrase, ct).ConfigureAwait(false);

        if (component.PlaintextSha256 is { } expected)
        {
            var actual = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(plaintext)).ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new TenantBundleCompositionException(
                    $"'{logicalId}' decrypted to content that does not match the plaintext hash " +
                    "recorded at export. Refusing to import it.");
            }
        }

        return plaintext;
    }
}
