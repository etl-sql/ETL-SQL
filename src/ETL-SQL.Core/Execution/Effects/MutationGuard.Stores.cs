using System.Threading.Tasks;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Core.Execution.Effects;

/// <summary>
/// Durable stores that script statements change outside a data source: the dataset
/// registry (CREATE, REFRESH and PUBLISH DATASET) and the job store (CREATE, ALTER, DROP,
/// ENABLE and DISABLE JOB, and portal subscriptions). Each is a database the engine writes
/// synchronously, so a change is a <see cref="EffectKind.DatabaseStatement"/>. Engine code
/// reaches their mutating members only through these wrappers; the source sweep enforces it.
/// </summary>
public static partial class MutationGuard
{
    public static Task<int> RegisterDatasetAsync(IDatasetRegistry registry, DatasetMetadata metadata) =>
        s_register.Value is null
            ? registry.RegisterOrUpdate(metadata)
            : StoreAsync(registry, () => registry.RegisterOrUpdate(metadata));

    public static Task DeleteDatasetAsync(IDatasetRegistry registry, string name) =>
        s_register.Value is null
            ? registry.Delete(name)
            : RunAsync(EffectKind.DatabaseStatement, registry, () => registry.Delete(name));

    public static Task DeleteUnfinishedDatasetAsync(IDatasetRegistry registry, int datasetId, string name) =>
        s_register.Value is null
            ? registry.DeleteUnfinishedAsync(datasetId, name)
            : RunAsync(EffectKind.DatabaseStatement, registry, () => registry.DeleteUnfinishedAsync(datasetId, name));

    public static Task SaveJobAsync(IJobHistoryStore store, JobDefinition job) =>
        s_register.Value is null
            ? store.SaveJobAsync(job)
            : RunAsync(EffectKind.DatabaseStatement, store, () => store.SaveJobAsync(job));

    public static Task DeleteJobAsync(IJobHistoryStore store, JobId jobId) =>
        s_register.Value is null
            ? store.DeleteJobAsync(jobId)
            : RunAsync(EffectKind.DatabaseStatement, store, () => store.DeleteJobAsync(jobId));

    /// <summary>A change a hosted worker asks its parent to make in a store the parent holds.</summary>
    public static Task ParentOperationAsync(object channel, System.Func<Task> send) =>
        s_register.Value is null ? send() : RunAsync(EffectKind.DatabaseStatement, channel, send);

    private static async Task<T> StoreAsync<T>(object store, System.Func<Task<T>> send)
    {
        T result = default!;
        await RunAsync(EffectKind.DatabaseStatement, store, async () => result = await send().ConfigureAwait(false)).ConfigureAwait(false);
        return result;
    }
}
