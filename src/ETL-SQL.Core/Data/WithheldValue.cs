namespace ETL_SQL.Core.Data;

/// <summary>What a session store returns for a protected value that a checkpoint did not save.</summary>
public sealed class WithheldValue
{
    public static readonly WithheldValue Instance = new();

    private WithheldValue() { }
}
