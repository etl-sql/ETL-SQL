using System;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine.Jobs;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Governance.CredentialAdmission;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>The parent's own services that answer its hosted workers.</summary>
    internal sealed record HostedServices(
        RelationalJobHistoryStore Store, IJobManager? Scheduler, IConnectionCatalogProvider? Catalog, ISecretProvider? Secrets, IConfiguration? Configuration);

    /// <summary>Everything one hosted run may ask its parent. Each run gets its own, for the one identity it was admitted for.</summary>
    internal static class HostedServiceOperations
    {
        /// <param name="identity">From <see cref="HostedJobIdentity"/>.</param>
        public static ServiceOperationRegistry For(HostedServices host, ExecutionIdentity identity, ServedRun run, string attemptId)
        {
            ArgumentNullException.ThrowIfNull(identity);
            var store = host.Store;
            var partition = string.IsNullOrWhiteSpace(identity.TenantId) ? WorkerSessionRoots.UnscopedTenantPartition : identity.TenantId;
            var bundles = BundleServiceOperations.For(store, store, identity, out var pin);
            // A job never falls back to "anyone may": the authorizer is asked for an identity, and that identity is known.
            var jobs = new JobLifecycleServices(store, store, new OrchestratorObjectAuthorizer(store), store, host.Scheduler)
            {
                Pin = pin,
                Audit = (action, target, reason) => SecurityEventRuntime.Emit(SecurityEventContract.Create(
                    SecurityEventSeverity.Information, SecurityEventType.CatalogMutation, identity.RealUser, identity.EffectiveUser,
                    target, SecurityEventDecision.Allowed, $"{action}: {reason}") with
                {
                    HostName = Environment.MachineName,
                    TenantId = identity.TenantId,
                    CorrelationId = attemptId
                })
            };
            return new ServiceOperationRegistry(
            [
                .. JobServiceOperations.For(jobs, identity),
                .. bundles,
                .. LineageServiceOperations.For(store, identity, run),
                .. RunRecordServiceOperations.For(store, identity, run),
                // Decided for every request, because the operator's declaration can lapse during a run.
                .. ConnectionServiceOperations.For(host.Catalog, host.Secrets, identity,
                    () => LegacyCatalogAdmissionPolicy.Decide(host.Configuration, partition, DateTimeOffset.UtcNow).Admission),
            ]);
        }
    }
}
