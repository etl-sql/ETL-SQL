using System;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ETL_SQL.Orchestrator.Storage.Dispatch
{
    /// <summary>How a store role was retired: the sessions ended, and the authority generation every node must now pass.</summary>
    internal sealed record RoleRetirement(string Role, long SessionsTerminated, long Generation);

    internal sealed partial class DispatchAuthorityStore
    {
        private static readonly Regex RoleName = new("^[A-Za-z_][A-Za-z0-9_]{0,62}$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Test seam: runs before each terminate-and-verify pass, with the pass number. A test makes a pass fail here, so the
        /// incomplete outcome is exercised without fault injection in PostgreSQL.
        /// </summary>
        internal Func<int, Task>? BeforeSessionPass { get; set; }

        /// <summary>
        /// Credential retirement for the store: the PostgreSQL
        /// role old binaries or a fenced primary used gets <c>NOLOGIN</c>, every backend of that role is terminated with
        /// <c>pg_terminate_backend</c>, and the retirement holds only once <c>pg_stat_activity</c> shows none left. It
        /// advances the authority generation, so grants issued under the old credential cannot be used. The three steps
        /// are separate transactions. NOLOGIN, the generation advance and a CREDENTIAL-NOLOGIN record commit first. Sessions
        /// are then ended and re-counted until none remain. The end is recorded either way: CREDENTIAL-RETIRE when verified,
        /// CREDENTIAL-RETIRE-INCOMPLETE (with why) when sessions remain or a step fails. The role this
        /// store connects as cannot be retired through itself. SQLite has no roles: there the store file's access is
        /// the credential, retired by the host.
        /// </summary>
        public async Task<DispatchOutcome<RoleRetirement>> RetireStoreRoleAsync(
            string role, string actor, string reason, TimeSpan? verifyWithin = null, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(reason))
                return new(DispatchOutcomeKind.Refused, null, DispatchCodes.AcknowledgementRequired, null);
            if (_provider.Kind != DispatchProviderKind.Postgres)
                return new(DispatchOutcomeKind.Refused, null, DispatchCodes.ProviderUnsupported, null);
            if (role is null || !RoleName.IsMatch(role))
                return new(DispatchOutcomeKind.Refused, null, DispatchCodes.RoleInvalid, null);

            // 1. NOLOGIN, the generation advance and the record of both, committed together and first. A login checks the
            //    committed catalog, so no new session can start once this returns, and grants issued under the old
            //    credential are unusable from here on, whatever happens to the sessions.
            var opened = await RunAsync("CREDENTIAL-NOLOGIN", LockTarget.None, null, async tx =>
            {
                if (string.Equals(await tx.TextAsync("SELECT current_user;").ConfigureAwait(false), role, StringComparison.Ordinal))
                    return Decision<long>.Refuse(DispatchCodes.RoleInvalid);
                if (await CountAsync(tx, "SELECT COUNT(*) FROM pg_roles WHERE rolname = @r;", ("@r", role)).ConfigureAwait(false) == 0)
                    return Decision<long>.Refuse(DispatchCodes.NotFound);
                // The name is a validated identifier, quoted: ALTER ROLE takes no parameters.
                await tx.ExecAsync($"ALTER ROLE \"{role}\" NOLOGIN;").ConfigureAwait(false);
                await tx.ExecExactAsync(1,
                    "UPDATE orchestrator_store_compat SET authority_generation = authority_generation + 1, updated_at_us = @now WHERE id = 1;",
                    ("@now", tx.NowUs)).ConfigureAwait(false);
                var generation = Convert.ToInt64(
                    await tx.ScalarAsync("SELECT authority_generation FROM orchestrator_store_compat WHERE id = 1;").ConfigureAwait(false),
                    CultureInfo.InvariantCulture);
                await AppendDispositionAsync(tx, Guid.NewGuid().ToString("N"), "CREDENTIAL-NOLOGIN", null, null, null, actor, reason, null,
                    string.Create(CultureInfo.InvariantCulture, $"role={role};generation={generation}")).ConfigureAwait(false);
                return Decision<long>.Accept(generation);
            }, ct).ConfigureAwait(false);
            if (opened is not { Kind: DispatchOutcomeKind.Acknowledged, Value: var generation })
                return new(opened.Kind, null, opened.Code, opened.Error);

            // 2. End every session of the role, then count again, each pass in its own transaction (pg_stat_activity is
            //    snapshotted once per transaction). pg_terminate_backend signals; a backend exits shortly after.
            long terminated = 0;
            string? incomplete = null;
            var deadline = Stopwatch.StartNew();
            var limit = verifyWithin ?? TimeSpan.FromSeconds(10);
            try
            {
                for (var pass = 0; ; pass++)
                {
                    if (BeforeSessionPass is { } seam) await seam(pass).ConfigureAwait(false);
                    var ended = await RunAsync("CREDENTIAL-TERMINATE", LockTarget.None, null, async tx =>
                        Decision<long>.Replay(await CountAsync(tx,
                            "SELECT COUNT(*) FROM (SELECT pg_terminate_backend(pid) AS ended FROM pg_stat_activity WHERE usename = @r AND pid <> pg_backend_pid()) t WHERE ended;",
                            ("@r", role)).ConfigureAwait(false)), ct).ConfigureAwait(false);
                    if (ended.Kind != DispatchOutcomeKind.Replayed)
                    {
                        incomplete = ended.Code ?? ended.Error?.GetType().Name ?? "TERMINATE_FAILED";
                        break;
                    }
                    terminated += ended.Value;
                    var remaining = await RunAsync("CREDENTIAL-VERIFY", LockTarget.None, null, async tx =>
                        Decision<long>.Replay(await CountAsync(tx, "SELECT COUNT(*) FROM pg_stat_activity WHERE usename = @r;", ("@r", role)).ConfigureAwait(false)),
                        ct).ConfigureAwait(false);
                    if (remaining is { Kind: DispatchOutcomeKind.Replayed, Value: 0 })
                        break;
                    if (deadline.Elapsed > limit)
                    {
                        incomplete = DispatchCodes.SessionsRemain;
                        break;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await RecordRetirementAsync("CREDENTIAL-RETIRE-INCOMPLETE", role, actor, reason, terminated, generation, ex.GetType().Name).ConfigureAwait(false);
                throw;
            }

            // 3. The outcome is recorded either way: verified, or incomplete with why. The generation was already advanced.
            if (incomplete is not null)
            {
                await RecordRetirementAsync("CREDENTIAL-RETIRE-INCOMPLETE", role, actor, reason, terminated, generation, incomplete).ConfigureAwait(false);
                // Sessions are not proven gone whichever step stopped it.
                return new(DispatchOutcomeKind.Refused, null, DispatchCodes.SessionsRemain, null);
            }
            var recorded = await RecordRetirementAsync("CREDENTIAL-RETIRE", role, actor, reason, terminated, generation, null).ConfigureAwait(false);
            return recorded.Kind == DispatchOutcomeKind.Acknowledged
                ? new(DispatchOutcomeKind.Acknowledged, new RoleRetirement(role, terminated, generation), null, null)
                : new(recorded.Kind, null, recorded.Code, recorded.Error);
        }

        /// <summary>Records how a retirement ended. Not cancellable: the record must exist once NOLOGIN has committed.</summary>
        private Task<DispatchOutcome<bool>> RecordRetirementAsync(
            string kind, string role, string actor, string reason, long terminated, long generation, string? problem) =>
            RunAsync(kind, LockTarget.None, null, async tx =>
            {
                await AppendDispositionAsync(tx, Guid.NewGuid().ToString("N"), kind, null, null, null, actor, reason, null,
                    string.Create(CultureInfo.InvariantCulture, $"role={role};terminated={terminated};generation={generation}")
                    + (problem is null ? string.Empty : ";problem=" + problem)).ConfigureAwait(false);
                return Decision<bool>.Accept(true);
            }, CancellationToken.None);
    }
}
