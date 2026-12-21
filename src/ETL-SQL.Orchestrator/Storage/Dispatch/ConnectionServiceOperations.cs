using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Engine.Jobs;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// Resolves shared connections and secrets for a hosted worker, as the identity its parent admitted the run for. A secret
    /// is given only while a connection the run has asked for refers to it and the run may still use that connection. One
    /// instance serves one run, whose operations come one at a time.
    /// </summary>
    internal sealed partial class ConnectionServiceOperations
    {
        private readonly IConnectionCatalogProvider? _catalog;
        private readonly ISecretProvider? _secrets;
        private readonly ExecutionIdentity? _identity;
        private readonly Func<LegacyCatalogAdmission> _admission;

        // The entries this run has been given. Whether it may still use them is asked again for every secret.
        private readonly HashSet<string> _given = new(StringComparer.OrdinalIgnoreCase);

        private ConnectionServiceOperations(
            IConnectionCatalogProvider? catalog, ISecretProvider? secrets, ExecutionIdentity? identity, Func<LegacyCatalogAdmission> admission)
        {
            _catalog = catalog;
            _secrets = secrets;
            _identity = identity;
            _admission = admission;
        }

        /// <param name="admission">Which entries without an access list this run may use now.</param>
        public static IReadOnlyList<IServiceOperation> For(
            IConnectionCatalogProvider? catalog, ISecretProvider? secrets, ExecutionIdentity? identity, Func<LegacyCatalogAdmission> admission)
        {
            ArgumentNullException.ThrowIfNull(admission);
            var connections = new ConnectionServiceOperations(catalog, secrets, identity, admission);
            // Neither answer is kept in the operation record. One of them is a secret.
            return
            [
                new IdentityServiceOperation<ConnectionRequest>(ConnectionServiceContract.Connection, keepsResult: false, identity,
                    ConnectionServiceContract.RequestInvalid, r => LegacyCatalogAdmission.IsValidAlias(r.Alias),
                    (request, _, ct) => connections.ConnectionAsync(request.Alias, ct)),
                new IdentityServiceOperation<SecretRequest>(ConnectionServiceContract.Secret, keepsResult: false, identity,
                    ConnectionServiceContract.RequestInvalid, r => LegacyCatalogAdmission.IsValidAlias(r.Name),
                    (request, _, ct) => connections.SecretAsync(request.Name, ct)),
            ];
        }

        private async Task<ServiceOperationAnswer> ConnectionAsync(string alias, CancellationToken cancellationToken)
        {
            if (_catalog is null) return ServiceOperationAnswer.Failed(ConnectionServiceContract.NoCatalog);
            try
            {
                var entry = await ResolveAsync(alias, cancellationToken).ConfigureAwait(false);
                if (entry.Disabled) return ServiceOperationAnswer.Failed(ConnectionServiceContract.Unavailable);
                _given.Add(alias);
                return Answer(new ConnectionAnswer(ConnectionRow.From(entry)));
            }
            catch (KeyNotFoundException)
            {
                return Answer(new ConnectionAnswer(null));
            }
            catch (UnauthorizedAccessException ex)
            {
                EmitDenied($"SHARED_CONNECTION:{alias}", "WORKER_SHARED_CONNECTION_USE_DENIED");
                return ServiceOperationAnswer.Denied(ex.Message == LegacyCatalogAdmission.RefusalMessage(alias)
                    ? ConnectionServiceContract.NoAccessList : ConnectionServiceContract.Denied);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Nothing was changed, so a failed read is an answer and not an unknown outcome.
                return ServiceOperationAnswer.Failed(ConnectionServiceContract.Unavailable);
            }
        }

        private async Task<ServiceOperationAnswer> SecretAsync(string name, CancellationToken cancellationToken)
        {
            // An administrator may refer to a secret directly. Anyone else needs a connection that does.
            if (_identity is not { IsAdmin: true } && !await IsReferredToAsync(name, cancellationToken).ConfigureAwait(false))
            {
                EmitDenied("SECRET_REFERENCE", $"WORKER_SECRET_USE_DENIED: Name={name}");
                return ServiceOperationAnswer.Denied(ConnectionServiceContract.SecretDenied);
            }
            if (_secrets is null) return ServiceOperationAnswer.Failed(ConnectionServiceContract.SecretUnavailable);
            try
            {
                return Answer(new SecretAnswer((await _secrets.ResolveAsync(name, cancellationToken).ConfigureAwait(false)).Value));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return ServiceOperationAnswer.Failed(ConnectionServiceContract.SecretUnavailable);
            }
        }

        private async Task<bool> IsReferredToAsync(string name, CancellationToken cancellationToken)
        {
            foreach (var alias in _given)
            {
                try
                {
                    var entry = await ResolveAsync(alias, cancellationToken).ConfigureAwait(false);
                    if (!entry.Disabled && entry.Options.Values.Append(entry.Target ?? "").Any(value =>
                            SecretReferenceRegex().Matches(value).Any(m => string.Equals(m.Groups["name"].Value.Trim(), name, StringComparison.Ordinal))))
                        return true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Taken away since, or unreadable: this entry no longer allows anything.
                }
            }
            return false;
        }

        private async Task<SharedConnectionDefinition> ResolveAsync(string alias, CancellationToken cancellationToken)
        {
            using (LegacyCatalogAdmission.EnterRunScope(_admission()))
                return await _catalog!.ResolveAsync(alias, _identity, cancellationToken).ConfigureAwait(false);
        }

        private void EmitDenied(string target, string reason)
        {
            var actor = string.IsNullOrWhiteSpace(_identity?.RealUser) ? "unknown" : _identity.RealUser;
            SecurityEventRuntime.Emit(SecurityEventContract.Create(
                SecurityEventSeverity.Error, SecurityEventType.OperationDenied, actor,
                string.IsNullOrWhiteSpace(_identity?.EffectiveUser) ? actor : _identity.EffectiveUser,
                target, SecurityEventDecision.Denied, reason) with
            {
                TenantId = _identity?.TenantId,
                HostName = Environment.MachineName
            });
        }

        private static ServiceOperationAnswer Answer<T>(T answer) =>
            ServiceOperationAnswer.Succeeded(WorkerServiceJson.Write(answer).GetRawText());

        // As the engine reads a reference in a connection string or an option.
        [GeneratedRegex(@"SECRET:(?<name>[^;'""]+)", RegexOptions.IgnoreCase)]
        private static partial Regex SecretReferenceRegex();
    }
}
