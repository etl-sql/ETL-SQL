using ETL_SQL.Core.Common;

namespace ETL_SQL.Core.Governance;

/// <summary>
/// Thrown when a script-controlled path names a reserved host environment variable. The security
/// event is emitted where the denial is raised, so the engine's generic denial path does not repeat it.
/// </summary>
public sealed class ReservedEnvironmentNameDeniedException(string message)
    : ETL_SQL.Services.SecurityException(message), ISecurityEventEmittedException;

/// <summary>
/// Host environment variables that no script-controlled read may resolve, whatever the
/// <c>Security:AllowedEnvVars</c> list, wildcard or caller role says. Internal consumers that need
/// one read it by constant name and never return it to the script.
/// </summary>
public static class ReservedEnvironmentNames
{
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        EncryptionOptions.PortalAtRestKeyEnvVar,
    };

    /// <summary>
    /// True when <paramref name="name"/> is reserved. The comparison ignores case on every OS, because
    /// a case-only variant is the same variable on Windows and an evasion attempt elsewhere.
    /// </summary>
    public static bool IsReserved(string? name) =>
        !string.IsNullOrWhiteSpace(name) && Names.Contains(name.Trim());

    /// <summary>
    /// Denies a script-controlled read of a reserved name: emits one <c>OperationDenied</c> event and
    /// throws. The message names the variable and never carries its value.
    /// </summary>
    public static void Deny(string name, string path)
    {
        SecurityEventRuntime.Emit(SecurityEventContract.Create(
            SecurityEventSeverity.Error,
            SecurityEventType.OperationDenied,
            ProcessActor.Current,
            ProcessActor.Current,
            "ENVIRONMENT_VARIABLE",
            SecurityEventDecision.Denied,
            $"RESERVED_ENVIRONMENT_NAME_DENIED: Path={path}") with
        {
            HostName = Environment.MachineName
        });

        throw new ReservedEnvironmentNameDeniedException(
            $"Access to environment variable '{name.Trim()}' is denied: it is reserved for internal use and cannot be read by scripts.");
    }

    /// <summary>Throws through <see cref="Deny"/> when <paramref name="name"/> is reserved.</summary>
    public static void EnsureNotReserved(string? name, string path)
    {
        if (IsReserved(name)) Deny(name!, path);
    }
}
