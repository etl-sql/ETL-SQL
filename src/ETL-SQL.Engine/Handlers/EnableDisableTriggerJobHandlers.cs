using System;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Jobs;
using Microsoft.Extensions.DependencyInjection;


namespace ETL_SQL.Engine.Handlers;

internal static class JobRoutingHelper
{
    public static async Task<bool> RouteToRemoteIfSpecified(Statement stmt, string? atConn, IExecutionContext context)
    {
        if (atConn == null) return false;

        IDataSource? conn = null;
        // 1. Exact match
        if (context.Connections.TryGetValue(atConn, out conn)) { }
        // 2. Case-insensitive match
        else
        {
            conn = context.Connections.FirstOrDefault(c => c.Key.Equals(atConn, StringComparison.OrdinalIgnoreCase)).Value;
        }

        if (conn == null)
        {
            var available = string.Join(", ", context.Connections.Keys);
            throw new ExecutionException($"Connection '{atConn}' not found in current session. Registered connections: [{available}]");
        }

        if (conn is not IPortalAdminConnection adminConn)
            throw new ExecutionException($"Connection '{atConn}' (Type: {conn.ConnectorType}) does not support orchestrator operations.");

        await adminConn.ExecuteAdminStatementAsync(stmt, context, context.CancellationToken);
        return true;
    }
}

/// <summary>What the job statements share: which <see cref="IJobLifecycle"/> carries a request out, and how a refusal is reported.</summary>
internal static class JobStatementSupport
{
    /// <param name="parent">The run's parent, in a hosted worker; the local store is used when there is none.</param>
    public static async Task<JobLifecycleOutcome> RunAsync(
        IExecutionContext context, Statement statement, IJobLifecycle? parent, IJobHistoryStore store, IJobCatalogStore? catalog,
        IJobManager? scheduler, Func<IJobLifecycle, Task<JobLifecycleOutcome>> request)
    {
        try
        {
            return await request(parent ?? Local(context, store, catalog, scheduler));
        }
        catch (JobLifecycleException ex)
        {
            throw new ExecutionException(ex.Message, ex, null, statement.Line, statement.Column);
        }
    }

    public static void LogPinned(IExecutionContext context, string? requested, JobLifecycleOutcome outcome)
    {
        if (requested is not null && outcome.TargetPath != requested)
            context.Log($"Resolved {requested} to {outcome.TargetPath} for scheduled job stability.", ConsoleColor.Cyan);
    }

    private static StoreJobLifecycle Local(
        IExecutionContext context, IJobHistoryStore store, IJobCatalogStore? catalog, IJobManager? scheduler) =>
        new(new JobLifecycleServices(store, catalog ?? store as IJobCatalogStore,
            context.ServiceProvider.GetService<IOrchestratorObjectAuthorizer>(),
            context.ServiceProvider.GetService<IOrchestratorAuthorizationStore>(), scheduler)
        {
            Pin = path => PinBundlePathAsync(path, context),
            Audit = (action, target, reason) => CatalogStatementSupport.AuditMutation(context, action, target, reason)
        }, context.ExecutionIdentity);

    private static async Task<string> PinBundlePathAsync(string path, IExecutionContext context)
    {
        if (!BundleUri.TryParse(path, out var uri) || uri == null || uri.Version.HasValue)
            return path;

        var store = context.ServiceProvider.GetService<IBundleStore>();
        if (!BundleStoreAccessor.HasStore(store, context)) return path;
        var latest = await BundleStoreAccessor.GetLatestVersionAsync(store, context, uri.BundleName);
        return latest == null ? path : uri.ToPinnedString(latest.Version);
    }
}

/// <summary>
/// Handles ENABLE JOB statements.
/// </summary>
public class EnableJobStatementHandler(IJobHistoryStore store, IJobLifecycle? parent = null) : IStatementHandler
{
    public Type SupportedStatementType => typeof(EnableJobStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (EnableJobStatement)statement;
        if (await JobRoutingHelper.RouteToRemoteIfSpecified(stmt, stmt.At, context))
            return;

        await JobStatementSupport.RunAsync(context, stmt, parent, store, null, null, jobs =>
            jobs.SetEnabledAsync(new JobEnableRequest(stmt.Name, true), context.CancellationToken));
        context.Log($"Job '{stmt.Name}' enabled.", ConsoleColor.Green);
    }
}

/// <summary>
/// Handles DISABLE JOB statements.
/// </summary>
public class DisableJobStatementHandler(IJobHistoryStore store, IJobLifecycle? parent = null) : IStatementHandler
{
    public Type SupportedStatementType => typeof(DisableJobStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (DisableJobStatement)statement;
        if (await JobRoutingHelper.RouteToRemoteIfSpecified(stmt, stmt.At, context))
            return;

        await JobStatementSupport.RunAsync(context, stmt, parent, store, null, null, jobs =>
            jobs.SetEnabledAsync(new JobEnableRequest(stmt.Name, false), context.CancellationToken));
        context.Log($"Job '{stmt.Name}' disabled.", ConsoleColor.Yellow);
    }
}

/// <summary>
/// Handles TRIGGER JOB — enqueues execution through the attached <see cref="IJobManager"/>, or the run's parent in a
/// hosted worker, and fails closed when no scheduler is attached.
/// </summary>
public class TriggerJobStatementHandler(IJobHistoryStore store, IJobManager? jobManager = null, IJobLifecycle? parent = null)
    : IStatementHandler
{
    public Type SupportedStatementType => typeof(TriggerJobStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (TriggerJobStatement)statement;
        if (await JobRoutingHelper.RouteToRemoteIfSpecified(stmt, stmt.At, context))
            return;

        await JobStatementSupport.RunAsync(context, stmt, parent, store, null, jobManager, jobs =>
            jobs.TriggerAsync(new JobNameRequest(stmt.Name, context.IsWhatIf), context.CancellationToken));
        if (context.IsWhatIf)
            context.Log($"WHAT IF: Would trigger job '{stmt.Name}' for immediate execution.", ConsoleColor.Yellow);
        else
            context.Log($"Job '{stmt.Name}' triggered for immediate execution.", ConsoleColor.Green);
    }
}
