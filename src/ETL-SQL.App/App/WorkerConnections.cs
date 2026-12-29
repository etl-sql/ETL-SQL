using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.App;

/// <summary>Shared connections, resolved by the run's parent for the identity it admitted the run for.</summary>
internal sealed class WorkerConnectionCatalog(WorkerParentChannel channel) : IConnectionCatalogProvider
{
    public string ProviderName => "Parent";

    public async Task<SharedConnectionDefinition> ResolveAsync(
        string alias, ExecutionIdentity? identity = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var answer = await channel.AskAsync<ConnectionAnswer>(typeof(IConnectionCatalogProvider), "shared connection",
                ConnectionServiceContract.Connection, new ConnectionRequest(alias)).ConfigureAwait(false);
            return answer.Found?.ToDefinition(alias)
                ?? throw new KeyNotFoundException($"Shared connection '{alias}' was not found in the connection catalog.");
        }
        catch (ParentRefusedException ex)
        {
            throw ex.Code switch
            {
                ConnectionServiceContract.NoAccessList => new UnauthorizedAccessException(LegacyCatalogAdmission.RefusalMessage(alias)),
                ConnectionServiceContract.Denied => new UnauthorizedAccessException($"This run is not authorized to use shared connection '{alias}'."),
                ConnectionServiceContract.NoCatalog => new InvalidOperationException("This host has no connection catalog (Governance:ConnectionCatalog:Provider)."),
                _ => new InvalidOperationException(ex.Message),
            };
        }
    }
}

/// <summary>Secret values, from the run's parent. It gives only those that this run may use.</summary>
internal sealed class WorkerSecretProvider(WorkerParentChannel channel) : ISecretProvider
{
    public string ProviderName => "Parent";

    public async Task<SecretResolutionResult> ResolveAsync(string name, CancellationToken cancellationToken = default)
    {
        try
        {
            var answer = await channel.AskAsync<SecretAnswer>(typeof(ISecretProvider), "secret",
                ConnectionServiceContract.Secret, new SecretRequest(name)).ConfigureAwait(false);
            return new SecretResolutionResult(name, answer.Value, ProviderName);
        }
        catch (ParentRefusedException ex) when (ex.Code == ConnectionServiceContract.SecretDenied)
        {
            throw new UnauthorizedAccessException($"This run is not authorized to use secret '{name}'.");
        }
    }
}
