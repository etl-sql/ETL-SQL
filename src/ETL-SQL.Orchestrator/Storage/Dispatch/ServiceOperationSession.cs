using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance.WorkerProtocol;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// What an operation says happened. Return <see cref="Denied"/> or <see cref="Failed"/> only when the outcome is known;
    /// throw when it is not, and the operation stays unresolved.
    /// </summary>
    internal sealed record ServiceOperationAnswer(string State, string? Code, string? ResultJson)
    {
        /// <param name="resultJson">A JSON object.</param>
        public static ServiceOperationAnswer Succeeded(string resultJson) => new(ServiceOperationStates.Succeeded, null, resultJson);

        public static ServiceOperationAnswer Denied(string code) => new(ServiceOperationStates.Denied, code, null);

        public static ServiceOperationAnswer Failed(string code) => new(ServiceOperationStates.Failed, code, null);

        /// <summary>Without the result, which may hold a secret.</summary>
        public override string ToString() => Code is null ? State : $"{State} {Code}";
    }

    /// <summary>
    /// One named operation a worker may ask for. It authorizes the request itself, for the identity in the context, before
    /// it changes anything. Nothing in the arguments is evidence of who is asking.
    /// </summary>
    internal interface IServiceOperation
    {
        string Name { get; }

        /// <summary>False when the result may hold a secret: it is sent to the worker once and never stored.</summary>
        bool KeepsResult { get; }

        Task<ServiceOperationAnswer> RunAsync(ServiceOperationContext context, JsonElement arguments, CancellationToken cancellationToken);
    }

    /// <summary>The complete set of operations a worker may ask for. There is no general one.</summary>
    internal sealed class ServiceOperationRegistry
    {
        private readonly Dictionary<string, IServiceOperation> _operations = new(StringComparer.Ordinal);

        public ServiceOperationRegistry(IEnumerable<IServiceOperation> operations)
        {
            foreach (var operation in operations)
                if (!WorkerServiceConstants.IsName(operation.Name) || !_operations.TryAdd(operation.Name, operation))
                    throw new ArgumentException($"The service operation name '{operation.Name}' is invalid or already used.", nameof(operations));
        }

        public IReadOnlyCollection<IServiceOperation> All => _operations.Values;

        public IServiceOperation? Find(string name) => _operations.GetValueOrDefault(name);
    }

    internal sealed record ServiceSessionLimits
    {
        public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>How long the worker may take to accept a reply.</summary>
        public TimeSpan ReplyTimeout { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>Refusals after which the session ends, so a worker cannot fill the evidence table with them.</summary>
        public int MaximumRefusals { get; init; } = 100;
    }

    internal enum ServiceSessionEnd
    {
        None,
        WorkerClosed,
        Stopped,
        ProtocolViolation,
        TooManyRefusals,
        /// <summary>An operation did not finish in time and may still be working.</summary>
        OperationOverran,
        /// <summary>A refusal could not be recorded, so nothing further is served.</summary>
        RefusalNotRecorded,
    }

    /// <summary>
    /// The parent's end of one worker's service channel. Every call is claimed in
    /// the store first, which checks again that the attempt is live and supplies the identity the operation runs for. Calls are
    /// served one at a time. The caller opens the session only after the worker's <c>accepted</c> frame, and must stop it and
    /// await its end before it settles the attempt, so that no operation is still running when the result is recorded.
    /// </summary>
    internal sealed class ServiceOperationSession(
        DispatchAuthorityStore store, DispatchNode node, ServiceOperationRegistry registry,
        Guid attemptId, Guid assignmentId, ServiceSessionLimits limits)
    {
        private readonly string _attempt = attemptId.ToString("N");
        private readonly string _assignment = assignmentId.ToString("N");
        private int _refusals;

        /// <summary>Serves the channel until it ends, then closes both streams.</summary>
        public async Task<ServiceSessionEnd> RunAsync(Stream input, Stream output, CancellationToken stop)
        {
            await using var reads = input.ConfigureAwait(false);
            await using var writes = output.ConfigureAwait(false);
            try
            {
                for (long sequence = 1; ; sequence++)
                {
                    var read = await WorkerFrameCodec.ReadAsync(input, WorkerServiceConstants.RequestMaximumBytes, Timeout.InfiniteTimeSpan, stop)
                        .ConfigureAwait(false);
                    if (read.Status == WorkerFrameReadStatus.EndOfStream) return ServiceSessionEnd.WorkerClosed;
                    if (read.Status != WorkerFrameReadStatus.Frame || Parse(read.Body!, sequence) is not { } request)
                        return ServiceSessionEnd.ProtocolViolation;

                    var (reply, end) = await ServeAsync(request, stop).ConfigureAwait(false);
                    await WorkerFrameCodec.WriteAsync(output, reply, WorkerServiceConstants.ReplyMaximumBytes, stop)
                        .WaitAsync(limits.ReplyTimeout, stop).ConfigureAwait(false);
                    if (end != ServiceSessionEnd.None) return end;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return ServiceSessionEnd.Stopped;
            }
            catch (TimeoutException)
            {
                return ServiceSessionEnd.ProtocolViolation;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                return ServiceSessionEnd.WorkerClosed;
            }
        }

        private WorkerServiceRequestFrame? Parse(byte[] body, long sequence)
        {
            try
            {
                var request = WorkerServiceRequestFrame.Parse(body);
                return request.AttemptId == attemptId && request.AssignmentId == assignmentId && request.Sequence == sequence ? request : null;
            }
            catch (WorkerProtocolException)
            {
                return null;
            }
        }

        private async Task<(byte[] Reply, ServiceSessionEnd End)> ServeAsync(WorkerServiceRequestFrame request, CancellationToken stop)
        {
            if (registry.Find(request.Operation) is not { } operation)
                return await RefuseAsync(request, DispatchCodes.ServiceOperationUnknown).ConfigureAwait(false);

            // Store calls are short and do not take the stop token: a cancelled commit would only be a less certain one.
            var claim = await store.ClaimServiceOperationAsync(
                new ServiceOperationRequest(_attempt, _assignment, request.OperationId, request.Operation, request.Sha256()), node)
                .ConfigureAwait(false);
            switch (claim.Kind)
            {
                case DispatchOutcomeKind.Acknowledged:
                    return await RunAsync(operation, claim.Value!.Context, request, stop).ConfigureAwait(false);
                case DispatchOutcomeKind.Replayed:
                    return (Reply(request, claim.Value!.State, null, claim.Value.Result) ?? Unresolved(request), ServiceSessionEnd.None);
                case DispatchOutcomeKind.Refused when claim.Code != DispatchCodes.ServiceOperationUnresolved:
                    return await RefuseAsync(request, claim.Code ?? DispatchCodes.StoreError).ConfigureAwait(false);
                case DispatchOutcomeKind.RolledBack:
                default:
                    return (Unresolved(request), ServiceSessionEnd.None);
            }
        }

        private async Task<(byte[] Reply, ServiceSessionEnd End)> RunAsync(
            IServiceOperation operation, ServiceOperationContext context, WorkerServiceRequestFrame request, CancellationToken stop)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            Task<ServiceOperationAnswer>? running = null;
            ServiceOperationAnswer answer;
            try
            {
                running = operation.RunAsync(context, request.Arguments, limit.Token);
                answer = await running.WaitAsync(limits.OperationTimeout, stop).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Nothing proves whether the effect happened. The claim stays open, which is what the record should say.
                System.Diagnostics.Trace.TraceWarning($"Service operation {request} is unresolved: {ex.GetType().Name}.");
                await limit.CancelAsync().ConfigureAwait(false);
                var overran = running is { IsCompleted: false };
                if (overran)
                    _ = running!.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return (Unresolved(request), overran ? ServiceSessionEnd.OperationOverran : ServiceSessionEnd.None);
            }

            // Built before the outcome is recorded: an answer that cannot be sent is not recorded as a success.
            if (Reply(request, answer.State, answer.Code, answer.ResultJson) is not { } reply) return (Unresolved(request), ServiceSessionEnd.None);
            var kept = operation.KeepsResult && answer.ResultJson?.Length <= DispatchAuthorityStore.MaximumServiceResultLength
                ? answer.ResultJson : null;
            var recorded = await store.CompleteServiceOperationAsync(_attempt, request.OperationId, answer.State, kept).ConfigureAwait(false);
            return (recorded.Kind == DispatchOutcomeKind.Acknowledged ? reply : Unresolved(request), ServiceSessionEnd.None);
        }

        private async Task<(byte[] Reply, ServiceSessionEnd End)> RefuseAsync(WorkerServiceRequestFrame request, string code)
        {
            var reply = new WorkerServiceReply(WorkerServiceStatus.Refused, code, null).Serialize(attemptId, assignmentId, request.Sequence);
            var recorded = await store.RecordServiceRefusalAsync(_attempt, request.Operation, code).ConfigureAwait(false);
            if (recorded.Kind != DispatchOutcomeKind.Acknowledged) return (reply, ServiceSessionEnd.RefusalNotRecorded);
            return (reply, ++_refusals >= limits.MaximumRefusals ? ServiceSessionEnd.TooManyRefusals : ServiceSessionEnd.None);
        }

        private byte[] Unresolved(WorkerServiceRequestFrame request) =>
            new WorkerServiceReply(WorkerServiceStatus.Unresolved, DispatchCodes.ServiceOperationUnresolved, null)
                .Serialize(attemptId, assignmentId, request.Sequence);

        /// <summary>The reply frame, or null when the answer is not one the worker could read.</summary>
        private byte[]? Reply(WorkerServiceRequestFrame request, string state, string? code, string? resultJson)
        {
            WorkerServiceStatus? status = state switch
            {
                ServiceOperationStates.Succeeded => WorkerServiceStatus.Succeeded,
                ServiceOperationStates.Denied => WorkerServiceStatus.Denied,
                ServiceOperationStates.Failed => WorkerServiceStatus.Failed,
                _ => null,
            };
            if (status is not { } known) return null;
            try
            {
                JsonElement? result = null;
                if (resultJson is not null)
                {
                    using var document = WorkerProtocolJson.Parse(Encoding.UTF8.GetBytes(resultJson));
                    result = document.RootElement.Clone();
                }
                var body = new WorkerServiceReply(known, code, result).Serialize(attemptId, assignmentId, request.Sequence);
                if (body.Length > WorkerServiceConstants.ReplyMaximumBytes) return null;
                // Read back with the worker's own parser, which also bounds the depth and the code.
                _ = WorkerServiceReply.Parse(body, attemptId, assignmentId, request.Sequence);
                return body;
            }
            catch (Exception ex) when (ex is WorkerProtocolException or InvalidOperationException)
            {
                return null;
            }
        }
    }
}
