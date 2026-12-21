using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// each entry carries the position of the statement that made the send,
    /// a nested statement its own, and the enclosing statement's position returns after it.
    /// </summary>
    public class MutationGuardPositionTests
    {
        private sealed class RecordingSource : IDataSource
        {
            public List<Row> Rows { get; } = [];
            public string Path => "RECORDING";
            public Dictionary<string, string>? Options => null;
            public string ConnectorType => "RECORDING";

            public async IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000)
            {
                await Task.CompletedTask;
                yield break;
            }

            public async Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false)
            {
                await foreach (var batch in batches)
                    Rows.AddRange(batch.Rows);
            }

            public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult<IEnumerable<string>>(["ID"]);
            public object? Snapshot() => null;
            public void Restore(object? snapshot) { }
            public IDataSource WithTable(string tableName) => this;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private static async Task<(EffectRegister Register, RecordingSource Target)> RunAsync(string script, bool attached)
        {
            await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
            var evaluator = services.GetRequiredService<Evaluator>();
            var target = new RecordingSource();
            evaluator.Connections["T"] = target;
            var register = new EffectRegister();
            var program = new Parser(new Lexer(script).Tokenize()).Parse();
            if (attached)
            {
                using (MutationGuard.Attach(register))
                    await evaluator.Evaluate(program);
            }
            else
            {
                await evaluator.Evaluate(program);
            }

            return (register, target);
        }

        [Fact]
        public async Task EachSendCarriesThePositionOfItsOwnStatement()
        {
            const string script =
                "INSERT INTO T (ID) VALUES (1);\n" +
                "IF 1 = 1\n" +
                "BEGIN\n" +
                "    INSERT INTO T (ID) VALUES (2);\n" +
                "END\n" +
                "INSERT INTO T (ID) VALUES (3);";

            var (register, target) = await RunAsync(script, attached: true);

            Assert.Equal(3, target.Rows.Count);
            var positions = register.Entries().Select(entry => entry.Position).ToList();
            Assert.All(positions, position => Assert.NotNull(position));
            Assert.Equal([1, 4, 6], positions.Select(position => position!.Value.Line));
            Assert.Equal(positions[0]!.Value.Column + 4, positions[1]!.Value.Column);
            Assert.Equal(positions[0]!.Value.Column, positions[2]!.Value.Column);
        }

        [Fact]
        public async Task WithoutARegisterNothingIsRecorded()
        {
            var (register, target) = await RunAsync("INSERT INTO T (ID) VALUES (1);", attached: false);

            Assert.Single(target.Rows);
            Assert.Empty(register.Entries());
        }

        [Fact]
        public void ASendOutsideAnyStatementHasNoPosition()
        {
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            using (var scope = MutationGuard.Begin(EffectKind.LocalFile, "WRITE"))
                scope.Complete();

            Assert.Null(Assert.Single(register.Entries()).Position);
        }
    }
}
