using ETL_SQL.Core.Spill;

namespace ETL_SQL.Portal.Tests;

/// <summary>A Portal that crashed while it read an encrypted file left the decrypted copy; the next start removes it (#539).</summary>
public sealed class PrivateWorkFolderStartupTests
{
    [Fact]
    public async Task PortalStart_RemovesTheFolderOfACrashedRun()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "etlsql-work-portal" + Guid.NewGuid().ToString("N"))).FullName;
        var content = Path.Combine(folder, "content");
        await File.WriteAllTextAsync(content, "transient plaintext");
        await File.WriteAllTextAsync(SpillRootOwnership.MarkerPath(content), $"{Environment.MachineName}\n{int.MaxValue}\n0");

        await using var factory = new HostedPortalFactory();
        using var client = factory.CreateClient();

        Assert.False(Directory.Exists(folder));
    }
}
