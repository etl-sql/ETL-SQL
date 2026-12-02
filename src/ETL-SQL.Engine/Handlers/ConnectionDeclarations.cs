using System.Runtime.CompilerServices;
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
    private static readonly ConditionalWeakTable<IDataSource, string> DeclaredTargets = new();

    /// <summary>Records the target <paramref name="dataSource"/> was declared with; empty when built from options.</summary>
    public static void Record(IDataSource dataSource, string declaredTarget)
        => DeclaredTargets.AddOrUpdate(dataSource, declaredTarget);

    /// <summary>
    /// The target to rebuild <paramref name="dataSource"/> from. A connection opened some other
    /// way has no record: a database connection then reuses its resolved connection string, and
    /// anything else its path.
    /// </summary>
    public static string TargetOf(IDataSource dataSource)
    {
        if (DeclaredTargets.TryGetValue(dataSource, out var declared)) return declared;
        return dataSource is IDatabaseSource database && !string.IsNullOrEmpty(database.ConnectionString)
            ? database.ConnectionString
            : dataSource.Path;
    }
}
