using System.Collections.Generic;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Engine.Jobs;

/// <summary>
/// How a hosted worker uses shared connections and secrets without a catalog or a secret provider of its own. The parent
/// resolves both for the identity it admitted the run for.
/// </summary>
public static class ConnectionServiceContract
{
    public const string Connection = "connection.resolve";

    /// <summary>
    /// One secret value. A run gets only those that a shared connection it may use refers to; an administrator's run gets
    /// any, as a direct reference allows.
    /// </summary>
    public const string Secret = "connection.secret";

    public const string RequestInvalid = "CONNECTION_REQUEST_INVALID";
    public const string Denied = "CONNECTION_DENIED";

    /// <summary>The entry has no access list, and this host does not let the run use such entries.</summary>
    public const string NoAccessList = "CONNECTION_NO_ACCESS_LIST";
    public const string Unavailable = "CONNECTION_UNAVAILABLE";

    /// <summary>The host has no catalog.</summary>
    public const string NoCatalog = "CONNECTION_NO_CATALOG";
    public const string SecretDenied = "SECRET_DENIED";
    public const string SecretUnavailable = "SECRET_UNAVAILABLE";
}

public sealed record ConnectionRequest(string Alias);

/// <summary>
/// A shared connection as a script needs it: with references to its secrets, not their values, and without saying who else
/// may use it.
/// </summary>
public sealed record ConnectionRow(
    string ConnectorType, string? Target, IReadOnlyDictionary<string, string> Options, IReadOnlyCollection<string>? SensitiveFields,
    GatewayResourceBinding? Gateway)
{
    public static ConnectionRow From(SharedConnectionDefinition entry) =>
        new(entry.ConnectorType, entry.Target, entry.Options, entry.SensitiveFields, entry.Gateway);

    public SharedConnectionDefinition ToDefinition(string alias) =>
        new(alias, ConnectorType, Target, Options, Disabled: false, SensitiveFields, Gateway);
}

/// <summary>The entry, or null when there is none.</summary>
public sealed record ConnectionAnswer(ConnectionRow? Found);

public sealed record SecretRequest(string Name);

public sealed record SecretAnswer(string Value)
{
    /// <summary>Without the value.</summary>
    public override string ToString() => nameof(SecretAnswer);
}
