using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>
    /// A client idempotency key and the request it names. The caller persists the
    /// complete request before submitting and resubmits the same bytes, so <see cref="RequestSha256"/> is
    /// the hash of those persisted bytes under canonicalization version <see cref="CanonVersion"/>.
    /// </summary>
    internal sealed record ClientIdempotencyKey(string TenantKey, string PrincipalKey, string Key, string RequestSha256, int CanonVersion);

    /// <summary>
    /// What a keyed admission returns: the occurrence's first attempt, the mapping generation, and the
    /// occurrence's recorded state. A replay returns the recorded decision and never re-executes.
    /// </summary>
    internal sealed record KeyedAdmission(
        AdmitResult Admission,
        long Generation,
        string OccurrenceState,
        string? Resolution,
        string LatestAttemptId,
        string LatestPhase);

    /// <summary>
    /// Principal keys a client idempotency mapping may be scoped to. Only a verified
    /// caller or an explicitly configured isolated service scope qualifies. The legacy service-principal
    /// fallback (an unverified caller) never does.
    /// </summary>
    internal static class IdempotencyPrincipals
    {
        public const string ServiceScopePrefix = "svc:";
        public const string VerifiedCallerPrefix = "caller:";
        private const string LegacyServiceSubjectType = "service";

        /// <summary>The principal key of an explicitly configured isolated service scope.</summary>
        public static string ForServiceScope(string scopeName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(scopeName);
            return ServiceScopePrefix + scopeName;
        }

        /// <summary>
        /// The principal key of a cryptographically verified caller. The legacy service subject type is
        /// refused: service access uses <see cref="ForServiceScope"/>.
        /// </summary>
        public static string ForVerifiedCaller(string subjectType, string subjectId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(subjectType);
            ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
            if (string.Equals(subjectType, LegacyServiceSubjectType, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The legacy service principal cannot scope an idempotency key.", nameof(subjectType));
            return string.Create(CultureInfo.InvariantCulture, $"{VerifiedCallerPrefix}{subjectType}:{subjectId}");
        }

        /// <summary>True when the key is a well-formed service scope or verified-caller key.</summary>
        public static bool IsAcceptable(string? principalKey)
        {
            if (string.IsNullOrWhiteSpace(principalKey)) return false;
            if (principalKey.StartsWith(ServiceScopePrefix, StringComparison.Ordinal))
                return principalKey.Length > ServiceScopePrefix.Length;
            if (!principalKey.StartsWith(VerifiedCallerPrefix, StringComparison.Ordinal)) return false;
            var rest = principalKey[VerifiedCallerPrefix.Length..];
            var separator = rest.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0 || separator == rest.Length - 1) return false;
            return !string.Equals(rest[..separator], LegacyServiceSubjectType, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal sealed partial class DispatchAuthorityStore
    {
        /// <summary>How long a resolved occurrence's key mapping is kept.</summary>
        internal const long KeyRetentionUs = 7L * 24 * 3600 * 1_000_000;

        private const int MaxClientKeyLength = 200;

        // ---- T1 keyed admission -------------------------------------------------------------------------

        /// <summary>
        /// T1 with a client idempotency key. In one transaction, under the job
        /// lock, it looks the mapping up (locking it on PostgreSQL):
        /// <list type="bullet">
        /// <item>a live mapping for the same request replays the recorded decision; for another request it is refused;</item>
        /// <item>an expired mapping is deleted by key, generation and the observed expiry, and replaced by generation g+1;</item>
        /// <item>an absent mapping becomes generation 1.</item>
        /// </list>
        /// The occurrence, attempt 1 and history row are inserted in the same transaction. A unique conflict is
        /// a definite rollback: the caller resubmits and a fresh transaction replays the winner. An unknown
        /// commit returns <see cref="DispatchOutcomeKind.Unknown"/>; resubmitting the same key replays whatever
        /// committed.
        /// </summary>
        public Task<DispatchOutcome<KeyedAdmission>> AdmitKeyedAsync(
            AdmitRequest request, ClientIdempotencyKey key, DispatchNode node, CancellationToken ct = default)
        {
            var invalid = ClientKeyRefusal(request, key);
            if (invalid is not null) return Task.FromResult(new DispatchOutcome<KeyedAdmission>(DispatchOutcomeKind.Refused, null, invalid, null));

            var target = request.JobId is null ? LockTarget.None : LockTarget.Job(request.JobId);
            return RunAsync("T1", target, new AuthorityRequirement(node, ActivationLevels.As1), async tx =>
            {
                if (request.JobId is not null)
                {
                    var tenant = await tx.TextAsync("SELECT tenant_id FROM jobs WHERE id = @j;", ("@j", request.JobId)).ConfigureAwait(false);
                    if (!string.Equals(TenantKeyOf(tenant), key.TenantKey, StringComparison.Ordinal))
                        return Decision<KeyedAdmission>.Refuse(DispatchCodes.IdempotencyScopeMismatch);
                }
                else if (!string.Equals(request.TenantKey, key.TenantKey, StringComparison.Ordinal))
                {
                    return Decision<KeyedAdmission>.Refuse(DispatchCodes.IdempotencyScopeMismatch);
                }

                var lockSuffix = _provider.Kind == DispatchProviderKind.Postgres ? " FOR UPDATE" : string.Empty;
                var mapping = await tx.SingleAsync(
                    "SELECT generation, occurrence_id, request_sha256, canon_version, retain_until_us FROM idem_keys " +
                    "WHERE tenant_key = @t AND principal_key = @p AND idem_key = @k" + lockSuffix + ";",
                    ("@t", key.TenantKey), ("@p", key.PrincipalKey), ("@k", key.Key)).ConfigureAwait(false);

                // AST-DD2-09 item 4: after a restore, a key absent from the store may have been admitted on the lost primary.
                if (mapping is null && await QuarantinedAsync(tx, QuarantineScopes.ClientKeys, QuarantineScopes.AllTenants).ConfigureAwait(false))
                    return Decision<KeyedAdmission>.Refuse(DispatchCodes.AuthorityRecovery);

                long generation = 1;
                if (mapping is not null)
                {
                    var observedExpiry = mapping.Long("retain_until_us");
                    if (observedExpiry is not { } expiry || expiry > tx.NowUs)
                    {
                        if (mapping.LongOr("canon_version", 0) != key.CanonVersion)
                            return Decision<KeyedAdmission>.Refuse(DispatchCodes.IdempotencyCanonChanged);
                        if (!string.Equals(mapping.Str("request_sha256"), key.RequestSha256, StringComparison.Ordinal))
                            return Decision<KeyedAdmission>.Refuse(DispatchCodes.IdempotencyKeyReused);
                        var recorded = await ReadKeyedAdmissionAsync(tx, mapping.Str("occurrence_id")!, mapping.LongOr("generation", 0)).ConfigureAwait(false);
                        return recorded is null
                            ? Decision<KeyedAdmission>.Refuse(DispatchCodes.NotFound)
                            : Decision<KeyedAdmission>.Replay(recorded);
                    }

                    // Expired: replace atomically, checked against the generation and expiry read under the lock.
                    var observedGeneration = mapping.LongOr("generation", 0);
                    await tx.ExecExactAsync(1,
                        "DELETE FROM idem_keys WHERE tenant_key = @t AND principal_key = @p AND idem_key = @k " +
                        "AND generation = @g AND retain_until_us = @observed AND retain_until_us <= @now;",
                        ("@t", key.TenantKey), ("@p", key.PrincipalKey), ("@k", key.Key), ("@g", observedGeneration),
                        ("@observed", observedExpiry), ("@now", tx.NowUs)).ConfigureAwait(false);
                    generation = observedGeneration + 1;
                }

                var admitted = await AdmitCoreAsync(tx, request).ConfigureAwait(false);
                if (!admitted.Commit)
                {
                    // An operation-ID replay without a mapping is a reused ID under a key: refuse, never map it.
                    return Decision<KeyedAdmission>.Refuse(admitted.Code ?? DispatchCodes.OperationIdReused);
                }

                var admission = admitted.Value!;
                await tx.ExecExactAsync(1, """
                    INSERT INTO idem_keys (tenant_key, principal_key, idem_key, generation, occurrence_id, request_sha256, canon_version, retain_until_us)
                    VALUES (@t, @p, @k, @g, @o, @sha, @canon, NULL);
                    """,
                    ("@t", key.TenantKey), ("@p", key.PrincipalKey), ("@k", key.Key), ("@g", generation),
                    ("@o", admission.OccurrenceId), ("@sha", key.RequestSha256), ("@canon", key.CanonVersion)).ConfigureAwait(false);
                return Decision<KeyedAdmission>.Accept(new KeyedAdmission(admission, generation, "Open", null, admission.AttemptId, AttemptPhases.Created));
            }, ct, r => r?.Admission.AttemptId);
        }

        /// <summary>
        /// Deletes expired key mappings, each checked against the expiry it was read with, so a concurrent
        /// replacement is never undone. Mappings of unresolved or held occurrences
        /// have no expiry and are never pruned.
        /// </summary>
        public Task<DispatchOutcome<int>> PruneExpiredKeysAsync(int limit = 500, CancellationToken ct = default) =>
            RunAsync("KEY-PRUNE", LockTarget.None, null, async tx =>
            {
                var expired = await tx.QueryAsync(
                    "SELECT tenant_key, principal_key, idem_key, generation, retain_until_us FROM idem_keys " +
                    "WHERE retain_until_us IS NOT NULL AND retain_until_us <= @now ORDER BY retain_until_us LIMIT @limit;",
                    ("@now", tx.NowUs), ("@limit", limit)).ConfigureAwait(false);
                var deleted = 0;
                foreach (var row in expired)
                {
                    deleted += await tx.ExecAsync(
                        "DELETE FROM idem_keys WHERE tenant_key = @t AND principal_key = @p AND idem_key = @k " +
                        "AND generation = @g AND retain_until_us = @observed;",
                        ("@t", row.Str("tenant_key")), ("@p", row.Str("principal_key")), ("@k", row.Str("idem_key")),
                        ("@g", row.LongOr("generation", 0)), ("@observed", row.Long("retain_until_us"))).ConfigureAwait(false);
                }

                return Decision<int>.Accept(deleted);
            }, ct);

        private static string? ClientKeyRefusal(AdmitRequest request, ClientIdempotencyKey key)
        {
            if (!IdempotencyPrincipals.IsAcceptable(key.PrincipalKey)) return DispatchCodes.IdempotencyRequiresVerifiedCaller;
            // The key's principal must be the admitting principal: a key never names another caller's work.
            if (!string.Equals(key.PrincipalKey, request.PrincipalKey, StringComparison.Ordinal)) return DispatchCodes.IdempotencyScopeMismatch;
            if (string.IsNullOrWhiteSpace(key.TenantKey) || string.IsNullOrWhiteSpace(key.Key) || key.Key.Length > MaxClientKeyLength)
                return DispatchCodes.IdempotencyKeyInvalid;
            if (key.CanonVersion <= 0 || key.RequestSha256.Length != 64 || !key.RequestSha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                return DispatchCodes.IdempotencyKeyInvalid;
            return null;
        }

        private static async Task<KeyedAdmission?> ReadKeyedAdmissionAsync(DispatchTx tx, string occurrenceId, long generation)
        {
            var occ = await tx.SingleAsync("SELECT state, resolution, occurrence_seq FROM occurrences WHERE occurrence_id = @o;", ("@o", occurrenceId)).ConfigureAwait(false);
            var attempts = await tx.QueryAsync(
                "SELECT attempt_id, assignment_id, history_id, phase, attempt_seq FROM dispatch_attempts WHERE occurrence_id = @o ORDER BY attempt_seq;",
                ("@o", occurrenceId)).ConfigureAwait(false);
            if (occ is null || attempts.Count == 0) return null;
            var first = attempts[0];
            var latest = attempts[^1];
            var admission = new AdmitResult(occurrenceId, first.Str("attempt_id")!, first.Str("assignment_id")!,
                first.LongOr("history_id", 0), occ.Long("occurrence_seq"));
            return new KeyedAdmission(admission, generation, occ.Str("state")!, occ.Str("resolution"), latest.Str("attempt_id")!, latest.Str("phase")!);
        }

        /// <summary>Starts the retention clock of an occurrence's key mappings, once.</summary>
        private static Task StartKeyRetentionAsync(DispatchTx tx, string occurrenceId) =>
            tx.ExecAsync(
                "UPDATE idem_keys SET retain_until_us = @until WHERE occurrence_id = @o AND retain_until_us IS NULL;",
                ("@until", tx.NowUs + KeyRetentionUs), ("@o", occurrenceId));
    }
}
