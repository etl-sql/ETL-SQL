using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ETL_SQL.Core;

namespace ETL_SQL.Core.Data;

public enum DatasetAccessLevel { Private, Public }
public enum DatasetPermission
{
    Viewer = 0,
    Refresh = 1,
    Editor = 2,
    Owner = 3
}

public sealed record DatasetPublishTarget(
    int FolderId,
    string FolderPath,
    int OwnerUserId);

public class DatasetMetadata
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public int? FolderId { get; set; }
    public int? CreatedBy { get; set; }
    public string ParquetFilePath { get; set; } = "";
    public string? AtRestKeyVersion { get; set; }
    /// <summary>Legacy in-memory key path. Managed registries must leave this null.</summary>
    public string? AtRestDecryptionKey { get; set; }
    public int? OwningReportId { get; set; }
    public string SourceQuery { get; set; } = "";
    public DatasetAccessLevel AccessLevel { get; set; } = DatasetAccessLevel.Private;
    public DatasetEncryptionMode EncryptionMode { get; set; } = DatasetEncryptionMode.MachineBound;
    public DateTime? LastRefresh { get; set; }
    public string? Ttl { get; set; }
    public TimeSpan? CachedTtl { get; set; } // Parsed from Ttl at registration; avoids repeated string parsing
    public string? RefreshInterval { get; set; }
    public long RowCount { get; set; }
    public string? ColumnSchema { get; set; } // JSON
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The catalog version this metadata was read at. A registry that tracks versions sets it in
    /// <see cref="IDatasetRegistry.Lookup"/> and refuses a write based on an older one. Null skips the check.
    /// </summary>
    public long? Version { get; set; }
}

public interface IDatasetRegistry
{
    /// <summary>
    /// Inserts or updates the dataset (keyed by tenant and <see cref="DatasetMetadata.Name"/>)
    /// and returns its stable database Id. The returned Id is used to derive the on-disk
    /// Parquet filename via <see cref="NewDatasetFilePath"/>. A registry that tracks versions also
    /// sets <see cref="DatasetMetadata.Id"/> and <see cref="DatasetMetadata.Version"/> on the argument,
    /// and throws <see cref="DatasetChangedException"/> when the dataset changed since it was read.
    /// </summary>
    Task<int> RegisterOrUpdate(DatasetMetadata metadata);
    Task<DatasetMetadata?> Lookup(string name, string callerPermissions = "");
    Task<bool> Exists(string name);

    /// <summary>
    /// True if the caller may edit the named dataset (admin, the owner, or an Editor/Owner
    /// dataset grant). False if the dataset does not exist or the caller lacks write access.
    /// Used to gate CREATE OR ALTER DATASET.
    /// </summary>
    Task<bool> CanEditAsync(string name, string callerPermissions);

    /// <summary>
    /// True if the caller may refresh the named dataset (admin, the owner, or a
    /// Refresh/Editor/Owner dataset grant). Registries that do not support the distinct
    /// Refresh permission retain the legacy editor check.
    /// </summary>
    Task<bool> CanRefreshAsync(string name, string callerPermissions);
    Task SetStale(string name);
    Task<IEnumerable<DatasetMetadata>> ListAll(string callerPermissions);
    Task Delete(string name);

    /// <summary>
    /// Removes the row a failed CREATE or PUBLISH allocated, only while it still has no data. The name
    /// may belong to another run's finished dataset by then, which must stay.
    /// </summary>
    Task DeleteUnfinishedAsync(int datasetId, string name) => Delete(name);

    /// <summary>
    /// Registers the durable scheduler trigger that causes the portal to re-run the owning report.
    /// Registries without a report host may ignore this operation.
    /// </summary>
    Task RegisterRefreshJobAsync(
        int reportId,
        string orchestratorJobName,
        string refreshInterval);

    /// <summary>
    /// Resolves and authorizes a PUBLISH DATASET destination before any dataset row is allocated.
    /// Returns null when the folder is missing or the caller lacks publish/manage permission.
    /// </summary>
    Task<DatasetPublishTarget?> AuthorizePublishAsync(
        string targetFolderPath,
        string callerPermissions);

    /// <summary>
    /// Records a sanitized publish result. Implementations must not include transport credentials.
    /// </summary>
    Task AuditPublishAsync(
        int? userId,
        string datasetName,
        string targetFolderPath,
        bool succeeded,
        string? failureReason = null);

    /// <summary>
    /// Computes the absolute Parquet file path for a dataset within the registry's
    /// configured storage root. Deterministic: same inputs always produce the same path.
    /// The filename is based on the stable <paramref name="datasetId"/> so moving (or
    /// renaming) a dataset never rewrites its file; <paramref name="name"/> is only a
    /// human-readable prefix.
    /// </summary>
    string BuildDatasetFilePath(int datasetId, string name);

    /// <summary>
    /// The path for the next version of a dataset's data. A registry that shares datasets returns a
    /// path that was never used before, so a write never changes a file someone else may be reading
    /// and the catalog row is the only thing that decides which version is current.
    /// </summary>
    string NewDatasetFilePath(int datasetId, string name) => BuildDatasetFilePath(datasetId, name);
}
