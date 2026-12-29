using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>The job and script a parent started a run for, as it knows them. A script that belongs to no job has no job name.</summary>
    internal sealed record ServedRun(string? JobName, string ScriptPath);

    /// <summary>
    /// Saves and reads lineage for a hosted worker, in the tenant of the identity its parent admitted the run for. One
    /// instance serves one run, whose operations come one at a time.
    /// </summary>
    internal sealed class LineageServiceOperations
    {
        // Where the store keeps the lineage of runs without a tenant. Its reads that take no tenant return every tenant's.
        private const string HostPartition = "portal-host";

        private readonly ITenantLineageCatalogStore _catalog;
        private readonly TenantContext _tenant;
        private readonly ServedRun _run;
        private DateTime? _savedAt;

        private readonly PagedRead _pages = new(LineageServiceContract.RequestInvalid, LineageServiceContract.RowTooLarge);

        private LineageServiceOperations(ITenantLineageCatalogStore catalog, ExecutionIdentity? identity, ServedRun run)
        {
            _catalog = catalog;
            _run = run;
            _tenant = string.IsNullOrWhiteSpace(identity?.TenantId)
                ? TenantContext.FromHostConfiguration(HostPartition) : TenantContext.FromVerifiedCredential(identity.TenantId);
        }

        public static IReadOnlyList<IServiceOperation> For(ITenantLineageCatalogStore catalog, ExecutionIdentity? identity, ServedRun run)
        {
            var lineage = new LineageServiceOperations(catalog, identity, run);
            return
            [
                new IdentityServiceOperation<LineageSaveRequest>(LineageServiceContract.Save, keepsResult: true, identity,
                    LineageServiceContract.RequestInvalid, IsValid, (request, _, _) => lineage.SaveAsync(request)),
                Read(LineageServiceContract.ForTable, r => IsNamed(r) && r.Value is null,
                    r => catalog.GetHistoryForTableAsync(lineage._tenant, r.Name!, r.Limit)),
                Read(LineageServiceContract.ForTag, IsNamed,
                    r => catalog.GetHistoryForTagAsync(lineage._tenant, r.Name!, r.Value, r.Limit)),
                Read(LineageServiceContract.ForJob, r => IsNamed(r) && r.Value is null,
                    r => catalog.GetHistoryForJobAsync(lineage._tenant, r.Name!, r.Limit)),
                Read(LineageServiceContract.Recent, r => r is { Name: null, Value: null, RequiredTags: null },
                    r => catalog.GetRecentLineageAsync(lineage._tenant, r.Limit)),
                Read(LineageServiceContract.MissingMetadata,
                    r => r is { Name: null, Value: null, RequiredTags: { } tags } && tags.All(t => !string.IsNullOrWhiteSpace(t)),
                    r => catalog.GetMissingMetadataAsync(lineage._tenant, r.RequiredTags!, r.Limit)),
            ];

            // Read answers are not kept in the operation record: they can be large, and nothing depends on them afterwards.
            IServiceOperation Read<T>(string name, Func<LineageReadRequest, bool> isValid, Func<LineageReadRequest, Task<IEnumerable<T>>> read) =>
                new IdentityServiceOperation<LineageReadRequest>(name, keepsResult: false, identity, LineageServiceContract.RequestInvalid,
                    r => r.Limit is >= 0 and <= LineageServiceContract.MaximumRows && r.Skip >= 0 && isValid(r),
                    (request, _, _) => lineage._pages.AnswerAsync(name, request, request.Skip, () => read(request)));
        }

        private static bool IsNamed(LineageReadRequest request) => !string.IsNullOrWhiteSpace(request.Name) && request.RequiredTags is null;

        private static bool IsValid(LineageSaveRequest request) => request.Rows.Count > 0 && request.Rows.All(row =>
            row is not null && row.SourceTables.All(s => s is not null) && row.SourceColumns.All(s => s is not null)
            && row.Tags.Values.All(v => v is not null) && row.FunctionsApplied?.Any(f => f is null) != true);

        private async Task<ServiceOperationAnswer> SaveAsync(LineageSaveRequest request)
        {
            // One time for the whole run, however many requests its lineage takes.
            var at = _savedAt ??= DateTime.UtcNow;
            await _catalog.SaveLineageAsync(_tenant, request.Rows.Select(r => r.ToEntry()), _run.JobName, _run.ScriptPath, at).ConfigureAwait(false);
            return ServiceOperationAnswer.Succeeded(WorkerServiceJson.Write(new LineageSaved(request.Rows.Count)).GetRawText());
        }
    }
}
