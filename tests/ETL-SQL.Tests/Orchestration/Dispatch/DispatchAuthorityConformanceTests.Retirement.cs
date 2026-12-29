using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// Record 42 U-B2: incarnation proof (R-b) retires a producer only when its executor's children die with it. No
    /// executor binds its children yet, so R-b is refused for every producer kind and the producer stays active.
    /// </summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        [Theory]
        [InlineData(HostedRecordedRun.InProcessProducerKind)]
        [InlineData(HostedProcessRun.OneShotProducerKind)]
        [InlineData(HostedProcessRun.SandboxProducerKind)]
        [InlineData("remote:portal-report")]
        public async Task RB_IncarnationProofIsRefusedForEveryProducerKind(string kind)
        {
            await using var env = await NewEnvironmentAsync();
            var job = await env.CreateJobAsync("rb-" + kind.Replace(':', '-'));
            var admit = await env.AdmitAsync(job, await env.LeaseAsync(job));
            var grant = await env.Store.AuthorizeR1Async(admit.AttemptId, new ExecutorProducer(kind, "node-a#1", "pid:1"), env.Node);
            Ack(grant);
            Ack(await env.Store.RecordTerminalAsync(admit.AttemptId, TerminalEvidenceClass.Tte1Success, "r1"));

            Refused(await env.Store.RetireProducerLocalAsync(grant.Value!.ProducerId, "R-b", "previous incarnation gone"),
                DispatchCodes.ChildBindingUnproven);

            Assert.Equal("Active", await env.TextAsync("SELECT local_state FROM producers WHERE producer_id = @p;", ("@p", grant.Value.ProducerId)));
            Refused(await env.Store.CloseProducerSetAsync(admit.AttemptId), DispatchCodes.ProducersOutstanding);
        }
    }
}
