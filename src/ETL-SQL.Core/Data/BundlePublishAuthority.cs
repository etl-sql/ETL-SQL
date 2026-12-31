namespace ETL_SQL.Core.Data;

/// <summary>
/// What the caller's rights were checked against before a publish. The store checks it again in the
/// transaction that adds the version, so two first publishers can't both become the owner.
/// </summary>
/// <param name="BundleId">The existing bundle the caller may publish to, or null when there was none.</param>
/// <param name="Owner">Who owns the bundle if this publish creates it. Ignored for an existing bundle.</param>
public sealed record BundlePublishAuthority(string? BundleId, string? Owner)
{
    public static BundlePublishAuthority New(string? owner) => new(null, owner);
}

/// <summary>The bundle isn't the one the caller's rights were checked for, so nothing was published.</summary>
public sealed class BundleOwnershipChangedException(string bundleName)
    : InvalidOperationException(
        $"Bundle '{bundleName}' was created or changed by someone else while this version was being published. Nothing was published. Try again.");
