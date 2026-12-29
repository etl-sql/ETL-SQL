using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// The bundle reads a hosted worker may ask for, each from the tenant of the identity its parent admitted the run for.
    /// One instance serves one run, whose operations come one at a time.
    /// </summary>
    internal sealed class BundleServiceOperations
    {
        private readonly IBundleStore _bundles;
        private readonly ITenantBundleStore _tenantBundles;
        private readonly TenantContext? _tenant;
        private readonly Dictionary<string, BundleVersionInfo?> _latest = new(StringComparer.OrdinalIgnoreCase);

        // What the previous request read, so a file or a list that takes several requests is read from the store once.
        private ((string, int, string) Key, BundleFileInfo? File, byte[] Bytes)? _file;
        private ((string, int) Key, IReadOnlyList<BundleFileInfo> Files)? _files;

        private BundleServiceOperations(IBundleStore bundles, ITenantBundleStore tenantBundles, ExecutionIdentity? identity)
        {
            _bundles = bundles;
            _tenantBundles = tenantBundles;
            _tenant = string.IsNullOrWhiteSpace(identity?.TenantId) ? null : TenantContext.FromVerifiedCredential(identity.TenantId);
        }

        public static IReadOnlyList<IServiceOperation> For(
            IBundleStore bundles, ITenantBundleStore tenantBundles, ExecutionIdentity? identity) => For(bundles, tenantBundles, identity, out _);

        /// <param name="pin">Fills in the version of a bundle path that has none, with the one this run's own reads get.</param>
        public static IReadOnlyList<IServiceOperation> For(
            IBundleStore bundles, ITenantBundleStore tenantBundles, ExecutionIdentity? identity, out Func<string, Task<string>> pin)
        {
            var reads = new BundleServiceOperations(bundles, tenantBundles, identity);
            pin = reads.PinAsync;
            return
            [
                Read<BundleNameRequest>(BundleServiceContract.Latest, r => IsName(r.Bundle), reads.LatestAsync),
                Read<BundleVersionRequest>(BundleServiceContract.Version, r => IsName(r.Bundle), reads.VersionAsync),
                Read<BundlePageRequest>(BundleServiceContract.List, r => r is { Bundle: null, Version: null, Skip: >= 0 }, reads.ListAsync),
                Read<BundlePageRequest>(BundleServiceContract.Versions, r => IsName(r.Bundle) && r is { Version: null, Skip: >= 0 }, reads.VersionsAsync),
                Read<BundlePageRequest>(BundleServiceContract.Files, r => IsName(r.Bundle) && r is { Version: not null, Skip: >= 0 }, reads.FilesAsync),
                Read<BundlePageRequest>(BundleServiceContract.Dependencies, r => IsName(r.Bundle) && r is { Version: not null, Skip: >= 0 }, reads.DependenciesAsync),
                Read<BundleFileRequest>(BundleServiceContract.File, r => IsName(r.Bundle) && IsName(r.Path) && r.Offset >= 0, reads.FileAsync),
            ];

            // The answers are not kept in the operation record: they can be large, and nothing depends on them afterwards.
            IServiceOperation Read<T>(string name, Func<T, bool> isValid, Func<T, Task<ServiceOperationAnswer>> read) where T : class =>
                new IdentityServiceOperation<T>(name, keepsResult: false, identity, BundleServiceContract.RequestInvalid, isValid, (request, _, _) => read(request));
        }

        private static bool IsName(string? name) => !string.IsNullOrWhiteSpace(name);

        private async Task<ServiceOperationAnswer> LatestAsync(BundleNameRequest request) =>
            Answer(new BundleVersionAnswer(await LatestOfAsync(request.Bundle).ConfigureAwait(false)));

        private async Task<BundleVersionInfo?> LatestOfAsync(string bundle)
        {
            if (!_latest.TryGetValue(bundle, out var latest))
                _latest[bundle] = latest = await (_tenant is { } tenant
                    ? _tenantBundles.GetLatestVersionAsync(tenant, bundle) : _bundles.GetLatestVersionAsync(bundle)).ConfigureAwait(false);
            return latest;
        }

        private async Task<string> PinAsync(string path) =>
            BundleUri.TryParse(path, out var uri) && uri is { Version: null } && await LatestOfAsync(uri.BundleName).ConfigureAwait(false) is { } latest
                ? uri.ToPinnedString(latest.Version) : path;

        private async Task<ServiceOperationAnswer> VersionAsync(BundleVersionRequest request) =>
            Answer(new BundleVersionAnswer(await (_tenant is { } tenant
                ? _tenantBundles.GetVersionAsync(tenant, request.Bundle, request.Version)
                : _bundles.GetVersionAsync(request.Bundle, request.Version)).ConfigureAwait(false)));

        private async Task<ServiceOperationAnswer> ListAsync(BundlePageRequest request) =>
            Page(await (_tenant is { } tenant ? _tenantBundles.GetBundlesAsync(tenant) : _bundles.GetBundlesAsync()).ConfigureAwait(false), request.Skip);

        private async Task<ServiceOperationAnswer> VersionsAsync(BundlePageRequest request) =>
            Page(await (_tenant is { } tenant
                ? _tenantBundles.GetVersionsAsync(tenant, request.Bundle!) : _bundles.GetVersionsAsync(request.Bundle!)).ConfigureAwait(false), request.Skip);

        private async Task<ServiceOperationAnswer> DependenciesAsync(BundlePageRequest request) =>
            Page(await (_tenant is { } tenant
                ? _tenantBundles.GetDependenciesAsync(tenant, request.Bundle!, request.Version!.Value)
                : _bundles.GetDependenciesAsync(request.Bundle!, request.Version!.Value)).ConfigureAwait(false), request.Skip);

        private async Task<ServiceOperationAnswer> FileAsync(BundleFileRequest request)
        {
            var key = (request.Bundle, request.Version, request.Path);
            if (_file?.Key != key)
            {
                var file = await (_tenant is { } tenant
                    ? _tenantBundles.GetFileAsync(tenant, request.Bundle, request.Version, request.Path)
                    : _bundles.GetFileAsync(request.Bundle, request.Version, request.Path)).ConfigureAwait(false);
                _file = (key, file, Encoding.UTF8.GetBytes(file?.Content ?? ""));
            }
            var (_, found, bytes) = _file!.Value;
            if (found is null) return Answer(new BundleFileAnswer(null));
            if (bytes.Length > BundleServiceContract.MaximumFileBytes) return ServiceOperationAnswer.Failed(BundleServiceContract.FileTooLarge);
            return request.Offset <= bytes.Length
                ? Answer(new BundleFileAnswer(Piece(found, bytes, request.Offset)))
                : ServiceOperationAnswer.Failed(BundleServiceContract.RequestInvalid);
        }

        // Small files arrive whole, many to an answer. The reader asks for the rest of a large one.
        private async Task<ServiceOperationAnswer> FilesAsync(BundlePageRequest request)
        {
            var key = (request.Bundle!, request.Version!.Value);
            if (_files?.Key != key)
                _files = (key, (await (_tenant is { } tenant
                    ? _tenantBundles.GetFilesAsync(tenant, key.Item1, key.Item2)
                    : _bundles.GetFilesAsync(key.Item1, key.Item2)).ConfigureAwait(false)).ToList());

            var files = _files!.Value.Files;
            var rows = new List<BundleFilePiece>();
            var total = 0;
            foreach (var file in files.Skip(request.Skip).Take(BundleServiceContract.PageRows))
            {
                var bytes = Encoding.UTF8.GetBytes(file.Content);
                if (bytes.Length > BundleServiceContract.MaximumFileBytes) return ServiceOperationAnswer.Failed(BundleServiceContract.FileTooLarge);
                if (rows.Count > 0 && total + bytes.Length > BundleServiceContract.PieceBytes) break;
                rows.Add(Piece(file, bytes, 0));
                total += bytes.Length;
            }
            return Answer(new WorkerServicePage<BundleFilePiece>(rows, files.Count > request.Skip + rows.Count));
        }

        private static BundleFilePiece Piece(BundleFileInfo file, byte[] bytes, int offset) =>
            new(file with { Content = "" }, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
                bytes.AsSpan(offset, Math.Min(bytes.Length - offset, BundleServiceContract.PieceBytes)).ToArray());

        private static ServiceOperationAnswer Page<T>(IEnumerable<T> all, int skip)
        {
            var rows = all.Skip(skip).Take(BundleServiceContract.PageRows + 1).ToList();
            return Answer(new WorkerServicePage<T>(rows.Take(BundleServiceContract.PageRows).ToList(), rows.Count > BundleServiceContract.PageRows));
        }

        private static ServiceOperationAnswer Answer<T>(T answer) =>
            ServiceOperationAnswer.Succeeded(WorkerServiceJson.Write(answer).GetRawText());
    }
}
