using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Engine.Jobs;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ETL_SQL.App;

/// <summary>
/// A hosted job worker's services carry no orchestration store (the design contract). Every
/// store-backed service the engine knows is replaced by a refusal that throws on use, and the parent-only services
/// that would construct a store are removed. Nothing can construct a store, and nothing can fall back to the default
/// SQLite orchestration database. The job's state comes from the assignment instead. Features that still need the
/// parent's records or control (host metrics, ending a run, schedules and notifications) refuse here. Job changes, job and
/// run records, bundle reads, lineage, shared connections and secrets are requests to the parent (<see cref="ParentServices"/>).
/// </summary>
internal static class WorkerStorelessServices
{
    /// <summary>Store-backed services the engine resolves; each is a refusal in a worker.</summary>
    internal static readonly Type[] RefusedServices =
    [
        typeof(ITenantJobEvidenceStore), typeof(IJobCatalogStore),
        typeof(IOrchestratorAuthorizationStore), typeof(IOrchestratorObjectAuthorizer),
        typeof(ITenantLineageCatalogStore),
        typeof(INodeRegistryStore), typeof(IWriteEpochStore), typeof(IClusterLockStore), typeof(IHostMetricsStore),
        typeof(ISharedTenantLifecycleStore), typeof(ISandboxAdmissionLedger), typeof(ITenantMeteringLedger),
        typeof(IJobManager),
    ];

    /// <summary>Services that send requests to the parent, and the only implementation each may have in a worker.</summary>
    internal static readonly (Type Service, Type Implementation)[] ParentServices =
    [
        (typeof(IJobLifecycle), typeof(WorkerJobLifecycle)),
        (typeof(IBundleStore), typeof(WorkerBundleStore)), (typeof(ITenantBundleStore), typeof(WorkerBundleStore)),
        (typeof(ILineageCatalogStore), typeof(WorkerLineageCatalog)),
        (typeof(IJobMetricsProvider), typeof(WorkerJobMetrics)),
        // Also when the configuration names a provider: a worker has no credential store to read.
        (typeof(IConnectionCatalogProvider), typeof(WorkerConnectionCatalog)), (typeof(ISecretProvider), typeof(WorkerSecretProvider)),
    ];

    /// <summary>The store itself, its factory, and parent-only services built on it; none is registered in a worker.</summary>
    internal static readonly Type[] RemovedServices =
    [
        typeof(RelationalJobHistoryStore), typeof(IOrchestratorStoreFactory), typeof(SchedulerService),
        typeof(JobThrottle), typeof(NotificationDispatchService), typeof(TenantMeteringDelivery),
        typeof(SqliteMeteringOutbox), typeof(MeteringOutboxOptions),
    ];

    /// <summary>
    /// Makes <paramref name="services"/> store-less and registers the assignment's job state, if it carries one, then
    /// asserts the result.
    /// </summary>
    internal static void Apply(IServiceCollection services, WorkerJobState? state)
    {
        ArgumentNullException.ThrowIfNull(services);
        foreach (var type in RemovedServices)
            services.RemoveAll(type);
        foreach (var type in RefusedServices)
        {
            services.RemoveAll(type);
            services.AddSingleton(type, WorkerStoreRefusal.Create(type));
        }
        services.RemoveAll<IAssignedJobState>();
        if (state is not null)
            services.AddSingleton<IAssignedJobState>(new AssignmentJobStateView(state));
        // These ask the parent. They refuse until it has offered its service channel.
        services.AddSingleton<WorkerParentChannel>();
        foreach (var (service, implementation) in ParentServices)
        {
            services.RemoveAll(service);
            services.AddSingleton(service, implementation);
        }
        services.RemoveAll<IJobHistoryStore>();
        services.AddSingleton<IJobHistoryStore>(p => WorkerJobRecords.Create(p.GetRequiredService<WorkerParentChannel>()));
        Assert(services);
    }

    /// <summary>
    /// The startup assertion: no registration can produce an orchestration store, its dialect or its factory, and each
    /// store-backed service is exactly its refusal.
    /// </summary>
    internal static void Assert(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (RemovedServices.Contains(descriptor.ServiceType))
                throw new InvalidOperationException($"A hosted worker registers {descriptor.ServiceType.Name}.");
            var implementation = descriptor.IsKeyedService ? descriptor.KeyedImplementationType : descriptor.ImplementationType;
            var instance = descriptor.IsKeyedService ? descriptor.KeyedImplementationInstance : descriptor.ImplementationInstance;
            foreach (var candidate in new[] { implementation, instance?.GetType() })
            {
                if (candidate is not null && IsOrchestrationStoreType(candidate))
                    throw new InvalidOperationException($"A hosted worker registers the orchestration store type {candidate.Name}.");
            }
        }
        foreach (var type in RefusedServices)
        {
            var registered = services.Where(d => d.ServiceType == type).ToList();
            if (registered.Count != 1 || registered[0].ImplementationInstance is not WorkerStoreRefusal)
                throw new InvalidOperationException($"A hosted worker's {type.Name} is not its refusal.");
        }
        if (services.Count(d => d.ServiceType == typeof(IJobHistoryStore)) != 1)
            throw new InvalidOperationException("A hosted worker's job records are not its parent's.");
        foreach (var (service, implementation) in ParentServices)
        {
            if (services.Where(d => d.ServiceType == service).Select(d => d.ImplementationType).ToArray() is not [{ } only] || only != implementation)
                throw new InvalidOperationException($"A hosted worker's {service.Name} does not ask its parent.");
        }
    }

    internal static bool IsOrchestrationStoreType(Type type) =>
        typeof(RelationalJobHistoryStore).IsAssignableFrom(type)
        || typeof(IOrchestratorStoreDialect).IsAssignableFrom(type)
        || typeof(IOrchestratorStoreFactory).IsAssignableFrom(type)
        || typeof(RelationalSandboxAdmissionLedger).IsAssignableFrom(type)
        || typeof(RelationalTenantMeteringLedger).IsAssignableFrom(type);
}

/// <summary>
/// The job and run records that statements read, through the run's parent. The parent answers for the tenant it admitted
/// the run for, so a tenant given here is not sent. Every other member refuses.
/// </summary>
public class WorkerJobRecords : WorkerStoreRefusal
{
    private WorkerParentChannel _channel = null!;

    internal static IJobHistoryStore Create(WorkerParentChannel channel)
    {
        var proxy = (IJobHistoryStore)Create(typeof(IJobHistoryStore), typeof(WorkerJobRecords));
        var records = (WorkerJobRecords)(object)proxy;
        records._channel = channel;
        records.Service = typeof(IJobHistoryStore);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => (targetMethod?.Name, args) switch
    {
        (nameof(IJobHistoryStore.GetAllJobsAsync), []) => JobsAsync(),
        (nameof(IJobHistoryStore.GetJobAsync), [_, string name]) => JobAsync(name),
        (nameof(IJobHistoryStore.GetHistoryAsync), [JobId { IsAssigned: false }, int limit]) => HistoryAsync(null, limit),
        (nameof(IJobHistoryStore.GetHistoryForNameAsync), [_, string name, int limit]) => HistoryAsync(name, limit),
        (nameof(IJobHistoryStore.GetStatementMetricsAsync), [int limit]) => ListAsync<JobStatementMetric>(RunRecordServiceContract.Statements, null, limit),
        (nameof(IJobHistoryStore.GetDataQualityStatusesAsync), [int limit]) => ListAsync<JobDataQualityStatus>(RunRecordServiceContract.QualityStatuses, null, limit),
        (nameof(IJobHistoryStore.GetDataQualityFailuresAsync), [int limit]) => ListAsync<JobDataQualityFailure>(RunRecordServiceContract.QualityFailures, null, limit),
        (nameof(IJobHistoryStore.GetJobStatesAsync), [JobId job, int limit]) => ListAsync<JobStateEntry>(RunRecordServiceContract.States, job.IsAssigned ? job.Value : null, limit),
        _ => base.Invoke(targetMethod, args),
    };

    private async Task<IEnumerable<JobDefinition>> JobsAsync() =>
        (await ListAsync<JobRow>(RunRecordServiceContract.Jobs, null, RunRecordServiceContract.MaximumRows).ConfigureAwait(false)).Select(j => j.ToDefinition());

    private async Task<JobDefinition?> JobAsync(string name) =>
        (await _channel.AskAsync<JobAnswer>(typeof(IJobHistoryStore), "job record", RunRecordServiceContract.Job,
            new RecordReadRequest(name, 1, 0)).ConfigureAwait(false)).Found?.ToDefinition();

    private async Task<IEnumerable<JobHistoryEntry>> HistoryAsync(string? job, int limit) =>
        await ListAsync<JobHistoryEntry>(RunRecordServiceContract.History, job, limit).ConfigureAwait(false);

    // The store keeps every one of these reads within the same bounds, rather than refusing.
    private async Task<IReadOnlyList<T>> ListAsync<T>(string operation, string? job, int limit) =>
        await _channel.AllAsync<T>(typeof(IJobHistoryStore), "job record", operation,
            skip => new RecordReadRequest(job, Math.Clamp(limit, 1, RunRecordServiceContract.MaximumRows), skip)).ConfigureAwait(false);
}

/// <summary>A store-backed service in a hosted worker: constructing a consumer succeeds, every use refuses.</summary>
public class WorkerStoreRefusal : DispatchProxy
{
    private protected Type Service { get; set; } = typeof(object);

    internal static object Create(Type service)
    {
        var proxy = Create(service, typeof(WorkerStoreRefusal));
        ((WorkerStoreRefusal)proxy).Service = service;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        throw new WorkerStoreUnavailableException(Service, targetMethod?.Name);
}

/// <summary>A hosted job worker used a feature that needs the orchestration store; the worker has none.</summary>
public sealed class WorkerStoreUnavailableException(Type service, string? member)
    : InvalidOperationException(
        $"{service.Name}.{member} is not available in a hosted job worker: the worker has no orchestration store.")
{
    public Type Service { get; } = service;
}
