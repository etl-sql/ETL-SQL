using Xunit;

namespace ETL_SQL.Tests;

/// <summary>A fact about the macOS file system. Elsewhere it shows as skipped.</summary>
public sealed class MacFactAttribute : FactAttribute
{
    public MacFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
            Skip = "Needs macOS.";
    }
}
