using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// An operation that runs for the identity its parent admitted the run for. A run admitted for nobody, an identity of
    /// another tenant than the attempt's, and arguments that are not exactly a <typeparamref name="T"/> go no further.
    /// </summary>
    internal sealed class IdentityServiceOperation<T>(
        string name, bool keepsResult, ExecutionIdentity? identity, string invalidCode, Func<T, bool> isValid,
        Func<T, ServiceOperationContext, CancellationToken, Task<ServiceOperationAnswer>> run) : IServiceOperation where T : class
    {
        public string Name => name;

        public bool KeepsResult => keepsResult;

        public Task<ServiceOperationAnswer> RunAsync(
            ServiceOperationContext context, JsonElement arguments, CancellationToken cancellationToken)
        {
            if (identity is null) return Task.FromResult(ServiceOperationAnswer.Denied(DispatchCodes.ServiceIdentityRequired));
            if (DispatchAuthorityStore.TenantKeyOf(identity.TenantId) != context.TenantKey)
                return Task.FromResult(ServiceOperationAnswer.Denied(DispatchCodes.ServiceIdentityMismatch));
            return WorkerServiceJson.Read<T>(arguments) is { } request && isValid(request)
                ? run(request, context, cancellationToken)
                : Task.FromResult(ServiceOperationAnswer.Failed(invalidCode));
        }
    }
}
