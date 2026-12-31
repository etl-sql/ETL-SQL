using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Core.Data;

/// <summary>
/// What the caller's rights were checked against before a publish. The store checks it again in the
/// transaction that adds the version, so two first publishers can't both become the owner.
/// </summary>
/// <param name="BundleId">The existing bundle the caller may publish to, or null when there was none.</param>
/// <param name="Owner">Who owns the bundle if this publish creates it. Ignored for an existing bundle.</param>
public sealed record BundlePublishAuthority(string? BundleId, string? Owner)
{
    /// <summary>
    /// For an installation without users, where nobody's rights are checked. A bundle created this way
    /// has no owner.
    /// </summary>
    public static BundlePublishAuthority Unchecked { get; } = new(null, null) { IsChecked = false };

    public bool IsChecked { get; private init; } = true;

    public static BundlePublishAuthority New(string? owner) => new(null, owner);
}

/// <summary>The bundle isn't the one the caller's rights were checked for, so nothing was published.</summary>
public sealed class BundleOwnershipChangedException(string bundleName)
    : InvalidOperationException(
        $"Bundle '{bundleName}' was created or changed by someone else while this version was being published. Nothing was published. Try again.");

public enum BundlePublishRefusal
{
    NotAllowed,
    UnknownGroup,
    OtherOwner
}

/// <summary>Either the authority to publish, or why the caller may not.</summary>
public sealed record BundlePublishDecision(
    BundlePublishAuthority? Authority, BundlePublishRefusal? Refusal = null, string? Message = null);

/// <summary>
/// Who may publish a version of a bundle. The API and the <c>PUBLISH BUNDLE</c> statement both decide
/// here. The caller must already be allowed to publish at all.
/// </summary>
public static class BundlePublishRights
{
    public static async Task<BundlePublishDecision> DecideAsync(
        string bundleName,
        OrchestratorObjectOwnership? existing,
        string callerKey,
        IReadOnlyCollection<PrincipalGroup> callerGroups,
        string? ownerGroup,
        Func<OrchestratorObjectOwnership, Task<bool>> canManage)
    {
        if (existing is not null && !await canManage(existing).ConfigureAwait(false))
            return new(null, BundlePublishRefusal.NotAllowed, existing.Owner is null
                ? $"Bundle '{bundleName}' has no owner, so only an administrator can publish to it. An administrator can also name an owner."
                : $"You can't publish to bundle '{bundleName}'. Only its owner, someone with the MANAGE right or an administrator can.");

        if (string.IsNullOrWhiteSpace(ownerGroup))
            return new(existing is null ? BundlePublishAuthority.New(callerKey) : new(existing.ObjectId, existing.Owner));

        var wanted = ownerGroup.Trim();
        var group = callerGroups.FirstOrDefault(g => g.Key.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            ?? callerGroups.FirstOrDefault(g => g.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        if (group is null)
            return new(null, BundlePublishRefusal.UnknownGroup,
                $"OWNER_GROUP '{wanted}' isn't a group you belong to. Only a member can make a group the owner of a new bundle.");

        var owner = $"group:{group.Key}";
        if (existing is null) return new(BundlePublishAuthority.New(owner));
        return owner.Equals(existing.Owner, StringComparison.OrdinalIgnoreCase)
            ? new(new BundlePublishAuthority(existing.ObjectId, existing.Owner))
            : new(null, BundlePublishRefusal.OtherOwner,
                $"Bundle '{bundleName}' already exists and group '{wanted}' isn't its owner. Leave out OWNER_GROUP, or ask an administrator to change the owner.");
    }
}
