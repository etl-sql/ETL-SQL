namespace ETL_SQL.Data;

/// <summary>
/// Optional: what a database connector can promise about running ETL-SQL expressions natively.
/// A connector that does not implement this interface keeps today's routing; no claim is made for
/// it either way.
/// </summary>
public interface IPushdownSemanticsCapability
{
    /// <summary>
    /// <c>true</c> when the source evaluates exact-decimal values, numeric comparisons and numeric
    /// aggregates the way ETL-SQL does. <c>false</c> (SQLite) puts the connection under the minimal
    /// execution profile (GitHub #188): the engine evaluates every query and sends it no compiled SQL.
    /// </summary>
    bool PreservesExactDecimal { get; }
}
