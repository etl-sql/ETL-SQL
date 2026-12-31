using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.App;

/// <summary>
/// Published bundles, read through the run's parent. The parent answers for the tenant it admitted the run for, so the
/// tenant the engine passes here is not sent. Anything that changes a bundle refuses.
/// </summary>
internal sealed class WorkerBundleStore(WorkerParentChannel channel) : IBundleStore, ITenantBundleStore
{
    public async Task<BundleVersionInfo?> GetLatestVersionAsync(string bundleName) =>
        (await AskAsync<BundleVersionAnswer>(BundleServiceContract.Latest, new BundleNameRequest(bundleName)).ConfigureAwait(false)).Found;

    public async Task<BundleVersionInfo?> GetVersionAsync(string bundleName, int version) =>
        (await AskAsync<BundleVersionAnswer>(BundleServiceContract.Version, new BundleVersionRequest(bundleName, version)).ConfigureAwait(false)).Found;

    public Task<IEnumerable<BundleVersionInfo>> GetBundlesAsync() =>
        AllAsync<BundleVersionInfo>(BundleServiceContract.List, null, null);

    public Task<IEnumerable<BundleVersionInfo>> GetVersionsAsync(string bundleName) =>
        AllAsync<BundleVersionInfo>(BundleServiceContract.Versions, bundleName, null);

    public Task<IEnumerable<BundleDependencyInfo>> GetDependenciesAsync(string bundleName, int version) =>
        AllAsync<BundleDependencyInfo>(BundleServiceContract.Dependencies, bundleName, version);

    public async Task<IEnumerable<BundleFileInfo>> GetFilesAsync(string bundleName, int version)
    {
        var files = new List<BundleFileInfo>();
        foreach (var first in await AllAsync<BundleFilePiece>(BundleServiceContract.Files, bundleName, version).ConfigureAwait(false))
            files.Add(await CompleteAsync(first).ConfigureAwait(false));
        return files;
    }

    public async Task<BundleFileInfo?> GetFileAsync(string bundleName, int version, string virtualPath)
    {
        var first = await PieceAsync(bundleName, version, virtualPath, 0).ConfigureAwait(false);
        return first is null ? null : await CompleteAsync(first).ConfigureAwait(false);
    }

    public Task<BundleVersionInfo?> GetLatestVersionAsync(TenantContext tenant, string bundleName) => GetLatestVersionAsync(bundleName);
    public Task<BundleVersionInfo?> GetVersionAsync(TenantContext tenant, string bundleName, int version) => GetVersionAsync(bundleName, version);
    public Task<IEnumerable<BundleVersionInfo>> GetBundlesAsync(TenantContext tenant) => GetBundlesAsync();
    public Task<IEnumerable<BundleVersionInfo>> GetVersionsAsync(TenantContext tenant, string bundleName) => GetVersionsAsync(bundleName);
    public Task<IEnumerable<BundleFileInfo>> GetFilesAsync(TenantContext tenant, string bundleName, int version) => GetFilesAsync(bundleName, version);
    public Task<BundleFileInfo?> GetFileAsync(TenantContext tenant, string bundleName, int version, string virtualPath) =>
        GetFileAsync(bundleName, version, virtualPath);
    public Task<IEnumerable<BundleDependencyInfo>> GetDependenciesAsync(TenantContext tenant, string bundleName, int version) =>
        GetDependenciesAsync(bundleName, version);

    public Task InitializeAsync() => throw Refused();
    public Task<BundleVersionInfo> PublishBundleAsync(BundlePublishRequest request, BundlePublishAuthority? authority = null) => throw Refused();
    public Task<BundleVersionInfo> PublishBundleAsync(
        TenantContext tenant, BundlePublishRequest request, BundlePublishAuthority? authority = null) => throw Refused();
    public Task<IReadOnlyList<BundleVersionInfo>> GetUnassignedDefaultBundlesAsync(CancellationToken cancellationToken = default) => throw Refused();
    public Task<int> ReassignDefaultBundlesAsync(
        TenantContext targetTenant, string? bundleName = null, bool includeUnbound = false, CancellationToken cancellationToken = default) => throw Refused();

    private static WorkerStoreUnavailableException Refused([System.Runtime.CompilerServices.CallerMemberName] string member = "") =>
        new(typeof(IBundleStore), member);

    private async Task<BundleFilePiece?> PieceAsync(string bundle, int version, string path, int offset) =>
        (await AskAsync<BundleFileAnswer>(BundleServiceContract.File, new BundleFileRequest(bundle, version, path, offset)).ConfigureAwait(false)).Found;

    /// <summary>Reads the rest of a file and checks that the pieces make the content the parent described.</summary>
    private async Task<BundleFileInfo> CompleteAsync(BundleFilePiece first)
    {
        var info = first.Info;
        if (first.Length is < 0 or > BundleServiceContract.MaximumFileBytes) throw Broken(info);
        using var content = new MemoryStream(first.Length);
        content.Write(first.Piece);
        while (content.Length < first.Length)
        {
            var next = await PieceAsync(info.BundleName, info.Version, info.VirtualPath, (int)content.Length).ConfigureAwait(false);
            if (next is null || next.Piece.Length == 0 || next.Sha256 != first.Sha256) throw Broken(info);
            content.Write(next.Piece);
        }
        var bytes = content.GetBuffer().AsSpan(0, (int)content.Length);
        if (bytes.Length != first.Length || Convert.ToHexString(SHA256.HashData(bytes)) != first.Sha256) throw Broken(info);
        return info with { Content = Encoding.UTF8.GetString(bytes) };
    }

    private static ExecutionException Broken(BundleFileInfo info) =>
        new($"'{info.VirtualPath}' in bundle '{info.BundleName}' version {info.Version} did not arrive completely.");

    private async Task<IEnumerable<T>> AllAsync<T>(string operation, string? bundle, int? version) =>
        await channel.AllAsync<T>(typeof(IBundleStore), "bundle", operation, skip => new BundlePageRequest(bundle, version, skip)).ConfigureAwait(false);

    private async Task<T> AskAsync<T>(string operation, object request) where T : class
    {
        try
        {
            return await channel.AskAsync<T>(typeof(IBundleStore), "bundle", operation, request).ConfigureAwait(false);
        }
        catch (ParentRefusedException ex) when (ex.Code == BundleServiceContract.FileTooLarge)
        {
            throw new ExecutionException(
                $"The bundle file is larger than {BundleServiceContract.MaximumFileBytes / (1024 * 1024)} MB, the most a hosted run can read.");
        }
    }
}
