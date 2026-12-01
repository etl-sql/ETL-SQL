namespace ETL_SQL.Core.Portability;

/// <summary>Whether an import that claimed a lineage slot finished applying.</summary>
public enum TenantAppliedPointState
{
    /// <summary>Claimed before mutation; the import has not finished.</summary>
    Applying,

    /// <summary>The bundle was applied in full.</summary>
    Applied
}

/// <summary>
/// One bundle the target applied for a tenant (SA33). <see cref="TargetTenant"/> is the target's own
/// tenant key, or the empty string for an unbound single-tenant target.
/// </summary>
public sealed record TenantAppliedPoint(
    string TargetTenant,
    long Sequence,
    string BundleId,
    string SourceTenant,
    TenantBundleExportMode ExportMode,
    string? BaseDigest,
    string ConsistencyDigest,
    bool IsFinal,
    TenantAppliedPointState State,
    DateTimeOffset RecordedAtUtc);

/// <summary>
/// The target's durable record of applied tenant bundles (SA33). Import checks a delta against it
/// instead of trusting an operator-supplied base, so replayed, out-of-order, mixed-source and
/// post-final deltas are refused before anything changes.
/// </summary>
public interface ITenantImportLineageStore
{
    /// <summary>The highest-sequence entry for the tenant, or null when nothing was recorded.</summary>
    Task<TenantAppliedPoint?> ReadHeadAsync(string targetTenant, CancellationToken cancellationToken = default);

    /// <summary>True when the tenant's record already holds this consistency digest.</summary>
    Task<bool> ContainsAsync(string targetTenant, string consistencyDigest, CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims <paramref name="next"/>'s sequence in state <see cref="TenantAppliedPointState.Applying"/>.
    /// Returns false when another import took that sequence or recorded the same digest first.
    /// </summary>
    Task<bool> TryReserveAsync(TenantAppliedPoint next, CancellationToken cancellationToken = default);

    /// <summary>Marks a claimed entry applied.</summary>
    Task MarkAppliedAsync(string targetTenant, long sequence, CancellationToken cancellationToken = default);
}

/// <summary>What the lineage record says about importing one bundle.</summary>
/// <param name="Refusal">Why the import must not proceed, or null.</param>
/// <param name="Record">True when the bundle declares a verifiable consistency point and is recorded.</param>
/// <param name="Resumes">True when the bundle finishes an interrupted import of itself.</param>
public sealed record TenantImportLineageDecision(string? Refusal, bool Record, bool Resumes);

/// <summary>The SA33 rules, kept pure so every refusal can be tested without a database.</summary>
public static class TenantImportLineageRules
{
    public static TenantImportLineageDecision Check(
        TenantBundleManifest manifest, TenantAppliedPoint? head, bool digestAlreadyRecorded)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var isDelta = manifest.ExportMode is TenantBundleExportMode.IncrementalDelta
            or TenantBundleExportMode.FinalCutoverDelta;
        var declared = manifest.DeclaredConsistencyPoint;

        // Every bundle's own point is checked first, so no branch below (resume included) can skip it.
        var verified = declared is not null && !string.IsNullOrWhiteSpace(declared.Digest)
            && TenantExportConsistencyCoordinator.Verify(declared);
        if (verified && !string.Equals(declared!.TenantId, manifest.TenantExportIdentity, StringComparison.Ordinal))
            return Refuse("The bundle's consistency point belongs to another tenant than the bundle. " +
                "Refusing a mixed-source bundle before mutation.");

        if (head?.State == TenantAppliedPointState.Applying)
        {
            // Only the very bundle that claimed the slot may finish it: same id, point, mode, base and source.
            return verified
                && string.Equals(head.BundleId, manifest.BundleId, StringComparison.Ordinal)
                && string.Equals(head.ConsistencyDigest, declared!.Digest, StringComparison.OrdinalIgnoreCase)
                && head.ExportMode == manifest.ExportMode
                && string.Equals(head.SourceTenant, manifest.TenantExportIdentity, StringComparison.Ordinal)
                && string.Equals(head.BaseDigest, isDelta ? manifest.BaseConsistencyPointDigest : null,
                    StringComparison.OrdinalIgnoreCase)
                ? new(null, Record: true, Resumes: true)
                : Refuse($"An earlier import of bundle '{head.BundleId}' into this tenant did not finish. " +
                    "Re-run that bundle to complete it before importing another.");
        }

        if (head?.IsFinal == true)
            return Refuse("This tenant already applied its final cutover delta; the target owns it now. " +
                "Refusing a post-final bundle before mutation.");

        if (!verified)
        {
            // A configuration-only or v1 bundle has no point to anchor deltas on; it imports as before.
            return isDelta
                ? Refuse("The delta has no valid resulting consistency point.")
                : new(null, Record: false, Resumes: false);
        }

        if (digestAlreadyRecorded)
            return Refuse($"This tenant already applied consistency point '{declared!.Digest}'. " +
                "Refusing a replayed bundle before mutation.");

        if (!isDelta)
            return new(null, Record: true, Resumes: false);

        if (head is null)
            return Refuse("This tenant has no applied base bundle for the delta to continue from. " +
                "Import the base export first.");

        if (!string.Equals(head.SourceTenant, manifest.TenantExportIdentity, StringComparison.Ordinal))
            return Refuse($"The delta comes from tenant '{manifest.TenantExportIdentity}', but this tenant's " +
                $"applied bundles come from '{head.SourceTenant}'. Refusing a mixed-source delta before mutation.");

        if (!string.Equals(manifest.BaseConsistencyPointDigest, head.ConsistencyDigest, StringComparison.OrdinalIgnoreCase))
            return Refuse("The delta does not continue from the target's last applied consistency point " +
                $"'{head.ConsistencyDigest}'. Refusing an out-of-order, replayed, or mixed-source delta before mutation.");

        return new(null, Record: true, Resumes: false);
    }

    private static TenantImportLineageDecision Refuse(string reason) => new(reason, Record: false, Resumes: false);
}
