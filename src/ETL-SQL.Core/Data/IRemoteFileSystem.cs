using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Data;

public static class ListingSchema
{
    public static readonly IReadOnlyList<string> Sheets = Array.AsReadOnly(new[] { "sheet_index", "sheet_name" });

    public static TableSchema Remote() => WithLegacyAliases(FileMetaData.StandardColumns);
    public static TableSchema Archive() => WithLegacyAliases(
        ["file_name", "full_path", "size", "compressed_size", "last_modified", "is_directory"]);
    public static TableSchema Worksheets() => WithLegacyAliases(Sheets);

    // COMPAT_BREAK: 0.25 — legacy names are lookup-only and scoped to generated listings.
    private static TableSchema WithLegacyAliases(IReadOnlyList<string> names)
    {
        var schema = new TableSchema(names);
        foreach (var name in names)
        {
            if (!name.Contains('_')) continue;
            var alias = name == "file_name" ? "Name" : name.Replace("_", "");
            schema.AddAlias(alias, schema.GetIndex(name));
        }
        return schema;
    }
}

public record FileMetaData
{
    public static readonly string[] StandardColumns =
    {
        "file_name", "full_path", "size", "last_modified", "is_directory",
        "creation_time", "permissions", "owner", "is_symlink"
    };

    public string Name { get; init; } = "";
    public string FullPath { get; init; } = "";
    public long Size { get; init; }
    public DateTime? LastModified { get; init; }
    public bool IsDirectory { get; init; }
    public DateTime? CreationTime { get; init; }
    public string? Permissions { get; init; }
    public string? Owner { get; init; }
    public bool? IsSymlink { get; init; }
}

public sealed record RemoteFileVerificationInfo(long Size, string? Md5Hex = null);

public interface IRemoteFileSystem : IAsyncDisposable
{
    IAsyncEnumerable<FileMetaData> ListFilesAsync(string path);
    Task UploadFileAsync(string localPath, string remotePath, bool overwrite = true);
    Task UploadFileAsync(string localPath, string remotePath, bool overwrite, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return UploadFileAsync(localPath, remotePath, overwrite);
    }
    Task DownloadFileAsync(string remotePath, string localPath, bool overwrite = true);
    Task DownloadFileAsync(string remotePath, string localPath, bool overwrite, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return DownloadFileAsync(remotePath, localPath, overwrite);
    }
    Task DeleteFileAsync(string remotePath);
    Task<bool> FileExistsAsync(string remotePath);
    Task<bool> DirectoryExistsAsync(string remotePath);
    Task RenameFileAsync(string remoteSource, string remoteDest, bool overwrite = true);
    Task CopyFileAsync(string remoteSource, string remoteDest, bool overwrite = true, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Server-side file copy is not supported on {GetType().Name}.");
    Task RenameDirectoryAsync(string remoteSource, string remoteDest, bool overwrite = true, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Remote directory rename/move is not supported on {GetType().Name}.");
    Task CreateDirectoryAsync(string remotePath);
    Task DeleteDirectoryAsync(string remotePath);
    Task<RemoteFileVerificationInfo?> GetFileVerificationInfoAsync(string remotePath, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Transfer verification metadata is not supported on {GetType().Name}.");
}
