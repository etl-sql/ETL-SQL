using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// The unique partial indexes are the last guard against a second active attempt. A store whose index has the right
    /// name but guards less must not be activated.
    /// </summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        private const string Active = "WHERE job_id IS NOT NULL AND phase IN ('Created','Reserved','DeliveryPossible')";

        [Theory]
        [InlineData("CREATE UNIQUE INDEX ux_dd_attempt_job_active ON dispatch_attempts(job_id) WHERE job_id IS NOT NULL AND phase IN ('Created','Reserved');")]
        [InlineData("CREATE UNIQUE INDEX ux_dd_attempt_job_active ON dispatch_attempts(job_id) WHERE job_id IS NOT NULL AND phase IN ('created','Reserved','DeliveryPossible');")]
        [InlineData("CREATE UNIQUE INDEX ux_dd_attempt_job_active ON dispatch_attempts(job_id) WHERE job_id IS NOT NULL AND phase IN ('(Created)','Reserved','DeliveryPossible');")]
        [InlineData("CREATE UNIQUE INDEX ux_dd_attempt_job_active ON dispatch_attempts(job_id) " + Active + " AND attempt_id = 'none';")]
        [InlineData("CREATE UNIQUE INDEX ux_dd_attempt_job_active ON dispatch_attempts(job_id) WHERE job_id IS NOT NULL OR phase IN ('Created','Reserved','DeliveryPossible');")]
        [InlineData("CREATE UNIQUE INDEX ux_dd_attempt_job_active ON dispatch_attempts(job_id, attempt_id) " + Active + ";")]
        [InlineData("CREATE UNIQUE INDEX ux_dd_attempt_job_active ON dispatch_attempts(attempt_id) " + Active + ";")]
        [InlineData("CREATE INDEX ux_dd_attempt_job_active ON dispatch_attempts(job_id) " + Active + ";")]
        public async Task ActivationRejectsAnIndexThatGuardsSomethingElse(string replacement)
        {
            await using var env = await NewEnvironmentAsync();
            await env.ExecAsync("DROP INDEX ux_dd_attempt_job_active;");
            await env.ExecAsync(replacement);

            Refused(await env.Store.ActivateAsync(ActivationLevels.As1, "op", "reactivate", new[] { env.NodeAuthority }), DispatchCodes.SchemaInvalid);
            Assert.NotEqual(DispatchOutcomeKind.Acknowledged, (await env.Store.ApplySchemaAsync()).Kind);
        }

        /// <summary>The same index, written differently.</summary>
        [Fact]
        public async Task ActivationAcceptsTheSameIndexInAnotherSpelling()
        {
            await using var env = await NewEnvironmentAsync();
            await env.ExecAsync("DROP INDEX ux_dd_attempt_job_active;");
            await env.ExecAsync("""
                create  unique index UX_DD_ATTEMPT_JOB_ACTIVE
                    on "dispatch_attempts" ( job_id )
                 where job_id is not null and phase in ( 'Created', 'Reserved', 'DeliveryPossible' );
                """);

            Ack(await env.Store.ActivateAsync(ActivationLevels.As1, "op", "reactivate", new[] { env.NodeAuthority }));
        }

        /// <summary>PostgreSQL keeps an index whose concurrent build failed. It has the right definition and guards nothing.</summary>
        [Theory]
        [InlineData("indisvalid")]
        [InlineData("indisready")]
        public async Task ActivationRejectsAnIndexThatPostgresDoesNotEnforce(string flag)
        {
            await using var env = await NewEnvironmentAsync();
            if (env.Provider.Kind != DispatchProviderKind.Postgres) return; // SQLite has no such state.
            await env.ExecAsync($"UPDATE pg_index SET {flag} = false WHERE indexrelid = 'ux_dd_attempt_job_active'::regclass;");

            Refused(await env.Store.ActivateAsync(ActivationLevels.As1, "op", "reactivate", new[] { env.NodeAuthority }), DispatchCodes.SchemaInvalid);
        }
    }
}
