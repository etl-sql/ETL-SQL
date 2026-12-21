using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Data;

/// <summary>
/// A data source backed by one local file. #181: reading such a source is an acquisition that can
/// fail, and a failure is an error, never a successful read of zero rows.
/// </summary>
public interface IFileBackedDataSource
{
    /// <summary>
    /// Fails, with a catchable <see cref="ExecutionException"/>, when the file cannot be read as a
    /// source: path policy first, then a missing file, a directory, or a file that cannot be opened.
    /// Statements that replace a destination call it before they touch the destination.
    /// </summary>
    void EnsureReadable();

    /// <summary>
    /// The exact column names <c>ReadBatches</c> will yield, so an unknown name fails before the
    /// statement runs. Required whenever the file has no rows, because then no row reaches the row
    /// evaluator to report the name (#181). An empty list means the file has no columns at all.
    /// Null means the file has rows (or is absent), and the row evaluator reports unknown names.
    /// </summary>
    Task<IReadOnlyList<string>?> GetReadSchemaAsync(CancellationToken cancellationToken);

    /// <summary>
    /// True when <c>WriteBatches(append: false)</c> builds the new file in a staging file and
    /// publishes it only after the last batch, producing the same file as truncating first and then
    /// appending. A statement that replaces the destination then needs no up-front truncate, and a
    /// failure while reading its source leaves the existing file as it was.
    /// </summary>
    bool ReplacesByStaging { get; }
}

/// <summary>The acquisition checks shared by the file connectors (#181).</summary>
public static class FileSourceAcquisition
{
    /// <summary>
    /// Fails when <paramref name="filePath"/> is a directory or does not exist. Messages name the
    /// file, not its resolved absolute path.
    /// </summary>
    public static void EnsureExists(string filePath)
    {
        // COMPAT_BREAK: 0.24 — a missing file or a directory used to read as zero rows.
        if (Directory.Exists(filePath))
            throw new ExecutionException($"'{DisplayName(filePath)}' is a directory, not a file.");
        if (!File.Exists(filePath))
            throw new ExecutionException($"File '{DisplayName(filePath)}' was not found.");
    }

    /// <summary>
    /// <see cref="EnsureExists"/>, then opens the file for reading and closes it again, so a file
    /// another process holds exclusively fails before any destination is touched.
    /// </summary>
    public static void EnsureOpenable(string filePath)
    {
        EnsureExists(filePath);
        try
        {
            using var probe = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (IOException ex)
        {
            throw new ExecutionException($"File '{DisplayName(filePath)}' could not be opened for reading: it is in use by another process.", ex);
        }
        catch (System.UnauthorizedAccessException ex)
        {
            throw new ExecutionException($"File '{DisplayName(filePath)}' could not be opened for reading: access is denied.", ex);
        }
    }

    /// <summary>
    /// The columns a file with no rows reads as, found by reading it through its own reader, so the
    /// answer is exactly what a query would see: a template, header file, footer schema or sheet
    /// header all apply. Null once the file yields a row (the row evaluator checks names against
    /// real rows) or when the file is absent (acquisition reports that). #181 review item 3.
    /// </summary>
    public static async Task<IReadOnlyList<string>?> EmptyFileReadSchemaAsync(
        IDataSource source, string filePath, CancellationToken cancellationToken)
    {
        if (!File.Exists(filePath)) return null;
        List<string>? columns = null;
        await foreach (var batch in source.ReadBatches(1).WithCancellation(cancellationToken))
        {
            if (batch.Rows.Count > 0) return null;
            if (columns is not { Count: > 0 }) columns = [.. batch.ColumnNames];
        }
        return columns ?? [];
    }

    private static string DisplayName(string filePath)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(filePath));
        return string.IsNullOrEmpty(name) ? filePath : name;
    }
}
