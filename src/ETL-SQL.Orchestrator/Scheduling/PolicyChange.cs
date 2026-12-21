using System.Globalization;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Orchestrator.Scheduling;

internal readonly record struct PolicyChange(DateTimeOffset ObservedAt, bool FailClosed, bool Revoked, bool FailedClosed)
{
    internal bool BlocksRegistration(EffectiveEnterprisePolicy view) =>
        Revoked || FailedClosed || Expired(view, ObservedAt) || (view.IsEnrolled && !view.IsAvailable && FailClosed);

    internal bool IsCritical(EffectiveEnterprisePolicy prior, EffectiveEnterprisePolicy next)
    {
        if (BlocksRegistration(next) || Expired(prior, ObservedAt)) return true;
        if (prior.IsEnrolled && !next.IsEnrolled) return true;
        if (!next.IsAvailable) return false;
        var before = Group(prior);
        var after = Group(next);
        foreach (var key in before.Keys.Union(after.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var oldValues = before.GetValueOrDefault(key) ?? [];
            var newValues = after.GetValueOrDefault(key) ?? [];
            if (Narrows(key, oldValues, newValues)) return true;
        }
        return false;
    }

    internal static bool Expired(EffectiveEnterprisePolicy policy, DateTimeOffset now) =>
        policy.ExpiresAtUtc <= now || policy.OfflineDeadlineUtc <= now;

    private static Dictionary<string, string[]> Group(EffectiveEnterprisePolicy view) =>
        view.ConfigurationValues.Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
            .GroupBy(pair => WorkerPolicyProjector.BaseKey(pair.Key), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(pair =>
                group.Key.Equals("Security:EnterpriseApprovedRoots", StringComparison.OrdinalIgnoreCase)
                    ? pair.Value! : pair.Value!.Trim()).ToArray(),
                StringComparer.OrdinalIgnoreCase);

    private static bool Narrows(string key, string[] before, string[] after)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var oldValue = before.FirstOrDefault();
        var newValue = after.FirstOrDefault();
        switch (key.ToUpperInvariant())
        {
            case "SECURITY:DENIEDEGRESSRANGES":
                return after.Except(before, comparer).Any();
            case "SECURITY:ALLOWEDENVVARS":
                return !after.Contains("*") && before.Except(after, comparer).Any();
            case "SECURITY:ENTERPRISEAPPROVEDROOTS":
                // FileSystemPolicyAuthorizer applies no additional root restriction for an empty list.
                return after.Length != 0 && (before.Length == 0 ||
                    before.Except(after, OperatingSystem.IsWindows() ? comparer : StringComparer.Ordinal).Any());
            case "SECURITY:EGRESSFENCEEXEMPTIONS":
            case "SECURITY:ALLOWEDDOCKERIMAGES":
                return before.Except(after, StringComparer.Ordinal).Any();
            case "SECURITY:ALLOWEDWRITEEXTENSIONS":
                before = before.Select(value => value.TrimStart('.')).ToArray();
                after = after.Select(value => value.TrimStart('.')).ToArray();
                goto case "CONNECTORS:ALLOWEDTYPES";
            case "CONNECTORS:ALLOWEDTYPES":
            case "SECURITY:ALLOWEDHOSTS":
            case "SECURITY:ALLOWEDSCHEMES":
            case "SECURITY:ALLOWEDPORTS":
            case "SECURITY:ALLOWEDEXECUTIONMODES":
                return after.Length != 0 && (before.Length == 0 || before.Except(after, comparer).Any());
            case "SECURITY:PATHPROTECTIONMODE":
                return Protection(newValue) > Protection(oldValue);
            case "SECURITY:REMOTEEXECUTIONMODE":
                // The two enabled modes admit different hosts. Neither is a proven superset.
                return !comparer.Equals(oldValue, newValue) && !comparer.Equals(oldValue, "Disabled");
            case "ENGINE:ALLOWPLAINTEXTSECRETS":
                return Enabled(oldValue) && !Enabled(newValue);
            case "SECURITY:REQUIREWHATIFFORDESTRUCTIVESTATEMENTS":
            case "SECURITY:REQUIRETRANSACTIONFORMUTATIONS":
            case "SECURITY:REQUIRESPILLENCRYPTION":
            case "SECURITY:FORBIDLEGACYCRYPTO":
            case "SECURITY:REQUIREPGPINTEGRITY":
            case "ENGINE:NOSAVESENSITIVE":
            case "ENGINE:NOSAVECONNECTION":
            case "ENGINE:CONNECTIONENCRYPTION":
            case "AUDIT:REMOTEDELIVERYREQUIRED":
                return Enabled(newValue) && !Enabled(oldValue);
            case "SECRETS:PROVIDER":
                // A frozen worker can still resolve names against the previous provider.
                return !comparer.Equals(oldValue, newValue);
            default:
                if (!WorkerPolicyProjector.IncludedKeys.ContainsKey(key))
                    return !before.SequenceEqual(after, StringComparer.Ordinal);
                return newValue != null && (oldValue == null || Number(newValue) < Number(oldValue));
        }
    }

    private static bool Enabled(string? value) => value != null && bool.Parse(value);
    private static long Number(string value) => long.Parse(value, CultureInfo.InvariantCulture);
    private static int Protection(string? value) => value?.ToUpperInvariant() switch
    {
        "UNRESTRICTED" => 0,
        null or "RESTRICTED" => 1,
        "DEFINED" => 2,
        _ => throw new InvalidOperationException("Unknown path protection mode.")
    };
}
