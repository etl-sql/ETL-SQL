using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// durable dispatch C0: the dispatch schema carries the attempt's base job-state revision and the receipt's
    /// committed revision, and a store without either column is refused like any other missing column.
    /// </summary>
    public abstract partial class DispatchAuthorityConformanceTests
    {
        [Theory]
        [InlineData("dispatch_attempts", "base_state_revision")]
        [InlineData("dispatch_receipts", "state_revision")]
        public async Task C0_TheStateRevisionColumnsExistAndAreRequired(string table, string column)
        {
            await using var env = await NewEnvironmentAsync();
            Assert.Equal("0", await env.TextAsync($"SELECT COUNT({column}) FROM {table};"));

            await env.ExecAsync($"ALTER TABLE {table} DROP COLUMN {column};");

            Assert.NotEqual(DispatchOutcomeKind.Acknowledged, (await env.Store.ApplySchemaAsync()).Kind);
        }
    }
}
