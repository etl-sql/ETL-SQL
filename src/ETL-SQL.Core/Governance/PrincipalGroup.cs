namespace ETL_SQL.Core.Governance;

/// <summary>
/// A group a caller belongs to. Rights are stored against <paramref name="Key"/>, which stays the same
/// when the group is renamed. <paramref name="Name"/> is what a person writes in a script.
/// </summary>
public sealed record PrincipalGroup(string Key, string Name);
