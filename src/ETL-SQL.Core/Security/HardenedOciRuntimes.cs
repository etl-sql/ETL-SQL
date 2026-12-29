namespace ETL_SQL.Core.Security;

/// <summary>
/// The OCI runtimes that may carry Hardened or Dedicated isolation evidence: gVisor and Kata. An
/// ordinary shared-kernel runtime such as <c>runc</c> never qualifies, whatever it is configured as.
/// The sandbox provider and container tools both check against this one list.
/// </summary>
public static class HardenedOciRuntimes
{
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "runsc", "io.containerd.runsc.v1", "io.containerd.runsc.v2",
        "kata", "kata-qemu", "io.containerd.kata.v2"
    };

    /// <summary>The allowlisted runtime names, for diagnostics.</summary>
    public static IReadOnlyCollection<string> Names => Allowed;

    /// <summary>True when <paramref name="runtime"/> is an allowlisted gVisor or Kata runtime name.</summary>
    public static bool IsAllowed(string? runtime) =>
        !string.IsNullOrWhiteSpace(runtime) && Allowed.Contains(runtime.Trim());
}
