using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace ETL_SQL.Portal.Services;

/// <summary>The Portal database could not be read when the Portal started. Nothing in it was changed.</summary>
internal sealed class PortalCatalogUnreadableException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// The first read of the SQLite catalog when the Portal starts (#319). While Windows still holds the <c>-shm</c> file of a
/// Portal that was killed, every open fails with a disk I/O error, although nothing is damaged. So that error is waited out
/// for a short time.
/// </summary>
internal static class PortalCatalogOpening
{
    private const int SqliteIoError = 10;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(250);

    /// <param name="read">Reads the catalog and changes nothing, because it can run more than once.</param>
    public static async Task<T> ReadAsync<T>(Func<Task<T>> read, ILogger logger, TimeSpan? limit = null)
    {
        var waited = Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await read();
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteIoError)
            {
                if (waited.Elapsed >= (limit ?? Limit))
                    throw new PortalCatalogUnreadableException(
                        $"The Portal database could not be read for {waited.Elapsed.TotalSeconds:0} seconds (SQLite error {ex.SqliteExtendedErrorCode}: {ex.Message}). "
                        + "Nothing was changed, and this does not mean that the database is damaged. Another process probably still uses its files, "
                        + "such as a Portal that did not stop, a backup or a virus scanner. Stop that process, check the disk, and start the Portal again. "
                        + "Restore a backup only if the error stays.", ex);
                if (attempt == 1)
                    logger.LogWarning("The Portal database can't be read yet (SQLite error {Code}). Another process may still use its files. Trying again for {Seconds} seconds.",
                        ex.SqliteExtendedErrorCode, (limit ?? Limit).TotalSeconds);
                await Task.Delay(Pause);
            }
        }
    }
}
