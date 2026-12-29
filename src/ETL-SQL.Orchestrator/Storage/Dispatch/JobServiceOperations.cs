using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// The job changes a hosted worker may ask for, under the rules a script on a host with the store has
    /// (<see cref="StoreJobLifecycle"/>).
    /// </summary>
    internal static class JobServiceOperations
    {
        /// <param name="services">The parent's stores. The authorizer must refuse a run without an identity.</param>
        /// <param name="identity">Who the parent admitted the run for, never what the worker says.</param>
        public static IReadOnlyList<IServiceOperation> For(JobLifecycleServices services, ExecutionIdentity? identity)
        {
            ArgumentNullException.ThrowIfNull(services.Authorizer);
            var jobs = new StoreJobLifecycle(services, identity);
            return
            [
                Operation<JobCreateRequest>(JobServiceContract.Create, IsValid, jobs.CreateAsync),
                Operation<JobAlterRequest>(JobServiceContract.Alter, IsValid, jobs.AlterAsync),
                Operation<JobNameRequest>(JobServiceContract.Drop, r => IsName(r.Name), jobs.DropAsync),
                Operation<JobEnableRequest>(JobServiceContract.SetEnabled, r => IsName(r.Name), jobs.SetEnabledAsync),
                Operation<JobNameRequest>(JobServiceContract.Trigger, r => IsName(r.Name), jobs.TriggerAsync),
            ];

            IServiceOperation Operation<T>(string name, Func<T, bool> isValid, Func<T, CancellationToken, Task<JobLifecycleOutcome>> run) where T : class =>
                new IdentityServiceOperation<T>(name, keepsResult: true, identity, JobLifecycleCodes.RequestInvalid, isValid, (request, _, ct) => AnswerAsync(() => run(request, ct)));
        }

        // The worker's parser checks these too, but a request need not come from the parser.
        private static bool IsValid(JobCreateRequest request) =>
            IsName(request.Name) && request.Mode != ObjectCreationMode.Alter && !string.IsNullOrWhiteSpace(request.TargetPath)
            && AreSettings(request.MaxRetries, request.RetryDelaySeconds, request.HashPolicy);

        private static bool IsValid(JobAlterRequest request) =>
            IsName(request.Name) && (request.TargetPath is null || !string.IsNullOrWhiteSpace(request.TargetPath))
            && AreSettings(request.MaxRetries, request.RetryDelaySeconds, request.HashPolicy);

        private static bool IsName(string name) => !string.IsNullOrWhiteSpace(name);

        private static bool AreSettings(int? maxRetries, int? retryDelaySeconds, string hashPolicy) =>
            maxRetries is null or >= 0 && retryDelaySeconds is null or >= 0
            && (hashPolicy.Equals("Warn", StringComparison.OrdinalIgnoreCase) || hashPolicy.Equals("Block", StringComparison.OrdinalIgnoreCase));

        private static async Task<ServiceOperationAnswer> AnswerAsync(Func<Task<JobLifecycleOutcome>> run)
        {
            try
            {
                return ServiceOperationAnswer.Succeeded(WorkerServiceJson.Write(await run().ConfigureAwait(false)).GetRawText());
            }
            catch (JobLifecycleException ex)
            {
                return JobLifecycleCodes.IsDenial(ex.Code) ? ServiceOperationAnswer.Denied(ex.Code) : ServiceOperationAnswer.Failed(ex.Code);
            }
        }
    }
}
