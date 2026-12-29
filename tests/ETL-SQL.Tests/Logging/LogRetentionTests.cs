using ETL_SQL.Common;
using Xunit;

namespace ETL_SQL.Tests.Logging;

/// <summary>Log retention keeps purging old files when one of them cannot be deleted.</summary>
public sealed class LogRetentionTests
{
    [Fact]
    public void ALockedOldLogDoesNotStopThePurgeOfTheOthers()
    {
        var directory = Path.Combine(Path.GetTempPath(), "etlsql_retention_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var locked = Path.Combine(directory, "a-locked.log");
        var stale = Path.Combine(directory, "b-stale.log");
        File.WriteAllText(locked, "old");
        File.WriteAllText(stale, "old");
        var old = DateTime.Now.AddDays(-10);
        File.SetLastWriteTime(locked, old);
        File.SetLastWriteTime(stale, old);
        using var logger = new LoggerService();
        try
        {
            using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
                logger.InitializeAppLogger(directory, retentionDays: 1);

            // The locked file is listed first; before the fix its failure ended the purge here.
            Assert.False(File.Exists(stale));
        }
        finally
        {
            logger.Dispose();
            TryRemove(directory);
        }
    }

    // The new app log may still be closing; a leftover temp directory is harmless.
    private static bool TryRemove(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
