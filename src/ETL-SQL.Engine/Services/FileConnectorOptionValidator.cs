using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// #181 (decision D-6): a file connector rejects a connection option it does not honor, instead of
/// ignoring it. A misspelt <c>HEADDER</c> or an invented <c>ALLOW_MISSING</c> used to be accepted
/// silently, so the script ran with a behavior its author did not ask for.
/// <para>
/// The accepted set is what the connector advertises, plus the options its data source reads
/// without advertising them, plus the shared encryption options every file connector honors.
/// Other connector families are not checked here.
/// </para>
/// </summary>
internal static class FileConnectorOptionValidator
{
    // Options a data source reads that its connector does not advertise.
    private static readonly Dictionary<string, string[]> ReadButNotAdvertised = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FLATFILE"] = ["SKIP_ERROR", "TEMPLATE", "EXPECTED_HASH", "WAIT_FOR_LOCK", "LOCK_TIMEOUT_SEC"],
        ["JSON"] = [],
        ["PARQUET"] = [],
        ["XML"] = [],
        ["EXCEL"] = ["STRICT_SCHEMA", "TEMPLATE"],
        ["AVRO"] = [],
    };

    /// <summary>True for the connectors whose options are checked here.</summary>
    public static bool IsFileConnector(IConnector connector) =>
        connector.Name is { } name && ReadButNotAdvertised.ContainsKey(name);

    /// <summary>Throws when <paramref name="optionNames"/> names an option the file connector does not honor.</summary>
    public static void Validate(IConnector connector, IEnumerable<string> optionNames)
    {
        if (connector.Name is not { } name || !ReadButNotAdvertised.TryGetValue(name, out var extra)) return;

        var accepted = new HashSet<string>(connector.GetSupportedOptions().Keys, StringComparer.OrdinalIgnoreCase);
        accepted.UnionWith(EncryptionOptions.OptionNames);
        accepted.UnionWith(extra);

        // COMPAT_BREAK: 0.24 — an option the file connector does not honor used to be ignored.
        var unknown = optionNames.Where(name => !accepted.Contains(name)).ToList();
        if (unknown.Count == 0) return;

        throw new ExecutionException(
            $"Option{(unknown.Count == 1 ? "" : "s")} {string.Join(", ", unknown.Select(n => $"'{n}'"))} " +
            $"{(unknown.Count == 1 ? "is" : "are")} not supported by {connector.Name} connections. " +
            $"Supported options: {string.Join(", ", accepted.Order(StringComparer.OrdinalIgnoreCase))}.");
    }
}
