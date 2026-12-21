using System;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.App;

/// <summary>Asks the run's parent to change a job. The worker sends what the statement says and nothing about who is asking.</summary>
internal sealed class WorkerJobLifecycle(WorkerParentChannel channel) : IJobLifecycle
{
    public Task<JobLifecycleOutcome> CreateAsync(JobCreateRequest request, CancellationToken cancellationToken) =>
        SendAsync(JobServiceContract.Create, "CREATE", request.Name, request, request.WhatIf, cancellationToken);

    public Task<JobLifecycleOutcome> AlterAsync(JobAlterRequest request, CancellationToken cancellationToken) =>
        SendAsync(JobServiceContract.Alter, "ALTER", request.Name, request, request.WhatIf, cancellationToken);

    public Task<JobLifecycleOutcome> DropAsync(JobNameRequest request, CancellationToken cancellationToken) =>
        SendAsync(JobServiceContract.Drop, "DROP", request.Name, request, request.WhatIf, cancellationToken);

    public Task<JobLifecycleOutcome> SetEnabledAsync(JobEnableRequest request, CancellationToken cancellationToken) =>
        SendAsync(JobServiceContract.SetEnabled, request.Enabled ? "ENABLE" : "DISABLE", request.Name, request, false, cancellationToken);

    public Task<JobLifecycleOutcome> TriggerAsync(JobNameRequest request, CancellationToken cancellationToken) =>
        SendAsync(JobServiceContract.Trigger, "TRIGGER", request.Name, request, request.WhatIf, cancellationToken);

    private async Task<JobLifecycleOutcome> SendAsync<T>(
        string operation, string verb, string name, T request, bool whatIf, CancellationToken cancellationToken)
    {
        if (channel.Client is not { } client) throw new WorkerStoreUnavailableException(typeof(IJobHistoryStore), $"{verb} JOB");

        WorkerServiceReply? reply = null;
        async Task Send()
        {
            reply = await client.CallAsync(operation, WorkerServiceJson.Write(request), cancellationToken).ConfigureAwait(false);
            // Thrown inside the guarded send, so the run's record says the change may have happened.
            if (reply.Status == WorkerServiceStatus.Unresolved)
                throw new WorkerServiceChannelException($"{verb} JOB '{name}' may or may not have taken effect. Check the job before you run the script again.");
        }
        if (whatIf) await Send().ConfigureAwait(false);
        else await MutationGuard.ParentOperationAsync(client, Send).ConfigureAwait(false);

        if (reply is { Status: WorkerServiceStatus.Succeeded, Result: { } result }
            && WorkerServiceJson.Read<JobLifecycleOutcome>(result) is { } outcome)
            return outcome;
        throw new JobLifecycleException(reply?.Code ?? "NO_REASON", verb, name);
    }
}
