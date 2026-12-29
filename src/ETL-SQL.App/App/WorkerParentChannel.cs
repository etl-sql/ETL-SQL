using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.App;

/// <summary>
/// The worker's end of its parent's service channel. The services are built before the parent offers the channel, so it
/// is set once the run has been accepted; without one, every request refuses.
/// </summary>
internal sealed class WorkerParentChannel
{
    public WorkerServiceClient? Client { get; set; }

    /// <param name="service">The service whose use this is, for the refusal when there is no channel.</param>
    /// <param name="subject">What the request is about, for the message when the parent gives no answer.</param>
    public async Task<T> AskAsync<T>(Type service, string subject, string operation, object request) where T : class
    {
        if (Client is not { } client) throw new WorkerStoreUnavailableException(service, operation);
        var reply = await client.CallAsync(operation, WorkerServiceJson.Write(request)).ConfigureAwait(false);
        return reply is { Status: WorkerServiceStatus.Succeeded, Result: { } result } && WorkerServiceJson.Read<T>(result) is { } answer
            ? answer
            : throw new ParentRefusedException(subject, reply.Code);
    }

    /// <summary>Asks until every row has arrived.</summary>
    /// <param name="request">The request, given how many rows have arrived.</param>
    public async Task<List<T>> AllAsync<T>(Type service, string subject, string operation, Func<int, object> request)
    {
        var rows = new List<T>();
        while (true)
        {
            var page = await AskAsync<WorkerServicePage<T>>(service, subject, operation, request(rows.Count)).ConfigureAwait(false);
            rows.AddRange(page.Rows);
            if (!page.More || page.Rows.Count == 0) return rows;
        }
    }
}

/// <summary>The run's parent refused or failed a request.</summary>
internal sealed class ParentRefusedException(string subject, string? code)
    : ExecutionException($"The run's parent did not answer the {subject} request ({code ?? "NO_REASON"}).")
{
    public string? Code { get; } = code;
}
