using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;

/// <summary>
/// The target each connection was declared with, as the script wrote it — before environment
/// placeholders, secret references, path resolution or a connection string built from options.
/// <c>CREATE OR ALTER CONNECTION</c>, an interactive re-run of <c>CREATE CONNECTION</c>, and
/// <c>ALTER CONNECTION</c> start from it. <see cref="IDataSource.Path"/> could not stand in: the
/// database connectors report a label there (<c>SQLITE</c>, <c>POSTGRES</c>), which became the
/// connection string of the rebuilt connection.
/// </summary>
internal static class ConnectionDeclarations
{
    private sealed record Declaration(string Target, IReadOnlySet<string> Opened, IReadOnlyList<Statement>? BuiltBy, string? LineageName);

    private static readonly ConditionalWeakTable<IDataSource, Declaration> Declarations = new();

    /// <summary>
    /// Records the target <paramref name="dataSource"/> was declared with (empty when built from options), the
    /// settings that were <paramref name="opened"/> from protected values, and the statement that built it from
    /// <paramref name="previous"/>. Without a <paramref name="lineageName"/>, the name of the previous one stays.
    /// </summary>
    public static void Record(
        IDataSource dataSource, string declaredTarget, IReadOnlySet<string> opened, Statement statement, IDataSource? previous, string? lineageName)
    {
        IReadOnlyList<Statement>? earlier = previous is null ? [] : Find(previous)?.BuiltBy;
        Declarations.AddOrUpdate(dataSource, new(declaredTarget, opened, earlier is null ? null : [.. earlier, statement],
            lineageName ?? (previous is null ? null : LineageNameOf(previous))));
    }

    private static readonly ConditionalWeakTable<IDataSource, object> FromCatalog = new();

    /// <summary>
    /// Marks a connection that a <c>SHARED:</c> entry supplied, so no script can change it. The mark is on the
    /// connection and not on its name, because a parallel branch can drop or take the name at any moment.
    /// </summary>
    public static void MarkShared(IDataSource dataSource) => FromCatalog.AddOrUpdate(dataSource, FromCatalog);

    public static bool IsShared(IDataSource? dataSource) => dataSource != null && FromCatalog.TryGetValue(dataSource, out _);

    /// <summary>For a connection that was built again under the same name, because its file or folder moved.</summary>
    public static void CarryOver(IDataSource dataSource, IDataSource previous)
    {
        KeepLineageName(dataSource, LineageNameOf(previous));
        if (IsShared(previous)) MarkShared(dataSource);
    }

    /// <summary>The name that lineage shows for the connection, or null.</summary>
    public static string? LineageNameOf(IDataSource dataSource) => Find(dataSource)?.LineageName;

    /// <summary>Gives a data source that no statement declared the lineage name of the connection it stands for.</summary>
    public static void KeepLineageName(IDataSource dataSource, string? lineageName)
    {
        if (lineageName != null)
            Declarations.AddOrUpdate(dataSource, new(TargetOf(dataSource), new HashSet<string>(), null, lineageName));
    }

    /// <summary>Takes the lineage name out of the options, because it is for the engine and no connector knows it.</summary>
    public static string? TakeLineageName(IDictionary<string, string>? options)
    {
        if (options is null || !options.TryGetValue(LineageName.Option, out var value)) return null;
        options.Remove(LineageName.Option);
        return LineageName.Validate(value);
    }

    /// <summary>
    /// What to warn about the lineage name of a connection, or null. The server is compared only if the script
    /// itself says it openly: for a protected or shared one, the warning would confirm a guess. A
    /// <paramref name="target"/> that was built from the options is left out, because a protected option can be in it.
    /// </summary>
    public static string? LineageNameWarning(
        string alias, string? lineageName, IDataSource? previous, IReadOnlySet<string> opened, bool isShared, string? type, string? target, IReadOnlyDictionary<string, string>? options)
    {
        bool isOpen = !isShared && opened.All(ProtectionBoundary.IsCredentialOption) && (previous is null || Find(previous)?.BuiltBy is not null);
        var openOptions = options?.Where(o => !ProtectionBoundary.IsCredentialOption(o.Key));
        return LineageName.WarningFor(alias, lineageName ?? (previous is null ? null : LineageNameOf(previous)), isOpen ? LineageName.ServersIn(type, target, openOptions) : []);
    }

    private static Declaration? Find(IDataSource dataSource) =>
        Declarations.TryGetValue(dataSource, out var declaration) ? declaration : null;

    /// <summary>The settings that were opened from protected values, in a set a new declaration can add to.</summary>
    public static HashSet<string> OpenedIn(IDataSource? dataSource) =>
        new(dataSource is null ? [] : Find(dataSource)?.Opened ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Adds every setting that changed when its secret references were resolved.</summary>
    public static void NoteResolved(
        ISet<string> opened, string? declaredTarget, string? target, IReadOnlyDictionary<string, string>? declared, IReadOnlyDictionary<string, string>? options)
    {
        if (!string.Equals(declaredTarget, target, StringComparison.Ordinal)) opened.Add(ProtectionBoundary.TargetSetting);
        foreach (var (name, value) in options ?? new Dictionary<string, string>())
            if (declared is null || !declared.TryGetValue(name, out var before) || before != value) opened.Add(name);
    }

    /// <summary>
    /// The positions in <paramref name="script"/> of the top-level statements that built the connection, or null
    /// when running them once more, in order, would not build it again.
    /// </summary>
    public static List<int>? BuiltBy(IDataSource dataSource, Script? script)
    {
        if (script is null || Find(dataSource)?.BuiltBy is not { Count: > 0 } statements) return null;
        var positions = statements.Select(s => script.Statements.FindIndex(t => ReferenceEquals(t, s))).ToList();
        return positions[0] >= 0 && positions.Zip(positions.Skip(1)).All(p => p.First < p.Second) ? positions : null;
    }

    /// <summary>
    /// The target to rebuild <paramref name="dataSource"/> from. A connection opened some other
    /// way has no record: a database connection then reuses its resolved connection string, and
    /// anything else its path.
    /// </summary>
    public static string TargetOf(IDataSource dataSource)
    {
        if (Find(dataSource) is { } declaration) return declaration.Target;
        return dataSource is IDatabaseSource database && !string.IsNullOrEmpty(database.ConnectionString)
            ? database.ConnectionString
            : dataSource.Path;
    }
}
