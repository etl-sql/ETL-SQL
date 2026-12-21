using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;

namespace ETL_SQL.Orchestrator.Channels;

/// <summary>
/// The HTTP transport of remote admission (<see cref="RemoteAdmissionRoutes"/>) for an executor outside the
/// Orchestrator, configured like the job channel: base address, service key and the caller's identity assertion come
/// from the <see cref="HttpClient"/> it is given. A request the Orchestrator does not answer with success throws: a
/// failed admit or grant runs nothing, and a failed report leaves the attempt to lapse and be held by recovery.
/// </summary>
public sealed class HttpRemoteAdmissionChannel(HttpClient http) : IRemoteAdmissionChannel
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<RemoteAdmittedMessage> AdmitAsync(RemoteAdmitMessage message, CancellationToken cancellationToken) =>
        PostAsync<RemoteAdmitMessage, RemoteAdmittedMessage>(RemoteAdmissionRoutes.Admit, message, cancellationToken);

    public Task<RemoteRenewedMessage> RenewAsync(RemoteRenewMessage message, CancellationToken cancellationToken) =>
        PostAsync<RemoteRenewMessage, RemoteRenewedMessage>(RemoteAdmissionRoutes.Renew, message, cancellationToken);

    public Task<RemoteGrantedMessage> GrantAsync(RemoteGrantMessage message, CancellationToken cancellationToken) =>
        PostAsync<RemoteGrantMessage, RemoteGrantedMessage>(RemoteAdmissionRoutes.Grant, message, cancellationToken);

    public Task<RemoteReportedMessage> ReportAsync(RemoteReportMessage message, CancellationToken cancellationToken) =>
        PostAsync<RemoteReportMessage, RemoteReportedMessage>(RemoteAdmissionRoutes.Report, message, cancellationToken);

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string route, TRequest message, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync(route, message, Json, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TResponse>(Json, cancellationToken).ConfigureAwait(false)
               ?? throw new InvalidOperationException($"The Orchestrator returned an empty answer to {route}.");
    }
}
