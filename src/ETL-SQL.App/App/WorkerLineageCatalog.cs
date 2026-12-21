using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.App;

/// <summary>The lineage catalog, kept and read by the run's parent for the tenant and job it admitted the run for.</summary>
internal sealed class WorkerLineageCatalog(WorkerParentChannel channel) : ILineageCatalogStore
{
    /// <summary>
    /// Saves in as many requests as the rows need, so a failure can leave the earlier ones saved. The job, script and time
    /// given here are not sent: the parent uses its own.
    /// </summary>
    public async Task SaveLineageAsync(IEnumerable<LineageEntry> entries, string? jobName, string? scriptPath, DateTime runAt)
    {
        var rows = new List<LineageRow>();
        var size = 0;
        foreach (var entry in entries)
        {
            var row = LineageRow.From(entry);
            var bytes = Encoding.UTF8.GetByteCount(WorkerServiceJson.Write(row).GetRawText());
            if (bytes > LineageServiceContract.MaximumSavedRowBytes)
                throw new ExecutionException($"The lineage of '{entry.TargetTable}' is too large to save.");
            if (rows.Count > 0 && size + bytes > LineageServiceContract.SaveBytes)
            {
                await SaveAsync(rows).ConfigureAwait(false);
                rows = [];
                size = 0;
            }
            rows.Add(row);
            size += bytes;
        }
        if (rows.Count > 0) await SaveAsync(rows).ConfigureAwait(false);
    }

    public Task<IEnumerable<LineageHistoryEntry>> GetHistoryForTableAsync(string tableName, int limit = 100) =>
        AllAsync<LineageHistoryEntry>(LineageServiceContract.ForTable, new(tableName, null, null, limit, 0));

    public Task<IEnumerable<LineageHistoryEntry>> GetHistoryForTagAsync(string tagKey, string? tagValue = null, int limit = 100) =>
        AllAsync<LineageHistoryEntry>(LineageServiceContract.ForTag, new(tagKey, tagValue, null, limit, 0));

    public Task<IEnumerable<LineageHistoryEntry>> GetHistoryForJobAsync(string jobName, int limit = 100) =>
        AllAsync<LineageHistoryEntry>(LineageServiceContract.ForJob, new(jobName, null, null, limit, 0));

    // The store keeps this read within the same bounds, rather than refusing.
    public Task<IEnumerable<LineageHistoryEntry>> GetRecentLineageAsync(int limit = 1000) =>
        AllAsync<LineageHistoryEntry>(LineageServiceContract.Recent,
            new(null, null, null, Math.Clamp(limit, 1, LineageServiceContract.MaximumRows), 0));

    public Task<IEnumerable<LineageMissingMetadataEntry>> GetMissingMetadataAsync(IReadOnlyCollection<string> requiredTags, int limit = 100) =>
        AllAsync<LineageMissingMetadataEntry>(LineageServiceContract.MissingMetadata, new(null, null, [.. requiredTags], limit, 0));

    // No statement reads these.
    public Task<IEnumerable<LineageHistoryEntry>> GetHistoryForSourceAsync(string sourceName, int limit = 100) =>
        throw new WorkerStoreUnavailableException(typeof(ILineageCatalogStore), nameof(GetHistoryForSourceAsync));

    public Task<IEnumerable<LineageHistoryEntry>> GetHistoryForSourceFileAsync(string sourceFile, int limit = 100) =>
        throw new WorkerStoreUnavailableException(typeof(ILineageCatalogStore), nameof(GetHistoryForSourceFileAsync));

    private async Task SaveAsync(IReadOnlyList<LineageRow> rows)
    {
        var saved = await AskAsync<LineageSaved>(LineageServiceContract.Save, new LineageSaveRequest(rows)).ConfigureAwait(false);
        if (saved.Rows != rows.Count) throw new ExecutionException("The run's parent did not save all of the lineage.");
    }

    private async Task<IEnumerable<T>> AllAsync<T>(string operation, LineageReadRequest request)
    {
        if (request.Limit is < 0 or > LineageServiceContract.MaximumRows)
            throw new ExecutionException($"A hosted run can read from 0 to {LineageServiceContract.MaximumRows} rows of lineage at a time.");
        return await channel.AllAsync<T>(typeof(ILineageCatalogStore), "lineage", operation, skip => request with { Skip = skip }).ConfigureAwait(false);
    }

    private Task<T> AskAsync<T>(string operation, object request) where T : class =>
        channel.AskAsync<T>(typeof(ILineageCatalogStore), "lineage", operation, request);
}
