using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Kafka;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;
using ETL_SQL.Services;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// durable dispatch the design contract: every Kafka publish is its own register entry, at the innermost site (D-1).
/// A broker that does not confirm persistence leaves the entry uncertain; the run's register then says so.
/// </summary>
public sealed class KafkaProduceGuardTests
{
    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ETL-SQL.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static IExecutionContext Context(bool whatIf = false)
    {
        var context = new Mock<IExecutionContext>();
        context.SetupGet(c => c.Logger).Returns(NullLogger.Instance);
        context.SetupGet(c => c.SecurityService).Returns(new SecurityService(NullLogger.Instance));
        context.SetupGet(c => c.ServiceProvider).Returns(new Mock<IServiceProvider>().Object);
        context.SetupGet(c => c.IsWhatIf).Returns(whatIf);
        return context.Object;
    }

    private static async IAsyncEnumerable<DataTable> Rows(int count)
    {
        var table = new DataTable();
        table.SetColumns(["Key", "Value"]);
        for (var i = 0; i < count; i++)
        {
            var row = table.NewRow();
            row["Key"] = $"k{i}";
            row["Value"] = $"v{i}";
            table.Rows.Add(row);
        }
        await Task.Yield();
        yield return table;
    }

    private static Mock<IProducer<string, string>> Producer(params PersistenceStatus[] statuses)
    {
        var producer = new Mock<IProducer<string, string>>();
        var queue = new Queue<PersistenceStatus>(statuses);
        producer.Setup(p => p.ProduceAsync(It.IsAny<string>(), It.IsAny<Message<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new DeliveryResult<string, string> { Status = queue.Dequeue() });
        return producer;
    }

    [Fact]
    public async Task EachPublishIsAnEntryThatOnlyAConfirmedDeliveryCompletes()
    {
        var producer = Producer(PersistenceStatus.Persisted, PersistenceStatus.PossiblyPersisted, PersistenceStatus.NotPersisted);
        await using var kafka = new KafkaDataSource(Context(), "localhost:9092", "t", null, null, producer.Object);
        var register = new EffectRegister();
        using (MutationGuard.Attach(register))
            await kafka.WriteBatches(Rows(3), append: true, CancellationToken.None);

        var entries = register.Entries();
        Assert.Equal([EffectOutcome.Completed, EffectOutcome.Uncertain, EffectOutcome.Uncertain], entries.Select(e => e.Outcome));
        Assert.All(entries, e =>
        {
            Assert.Equal(EffectKind.MessagePublish, e.Kind);
            Assert.Equal(nameof(KafkaDataSource), e.Target);
            Assert.Equal(RemoteContinuation.Unknown, e.RemoteContinuation);
        });
        Assert.Equal(EffectAmbiguity.Uncertain, EffectRegisterSummary.Assess(register.Seal()) & EffectAmbiguity.Uncertain);
    }

    [Fact]
    public async Task AFailedPublishIsUncertainAndStopsTheWrite()
    {
        var producer = new Mock<IProducer<string, string>>();
        producer.Setup(p => p.ProduceAsync(It.IsAny<string>(), It.IsAny<Message<string, string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ProduceException<string, string>(new Error(ErrorCode.RequestTimedOut), new DeliveryResult<string, string>()));
        await using var kafka = new KafkaDataSource(Context(), "localhost:9092", "t", null, null, producer.Object);
        var register = new EffectRegister();
        using (MutationGuard.Attach(register))
            await Assert.ThrowsAnyAsync<Exception>(() => kafka.WriteBatches(Rows(2), append: true, CancellationToken.None));

        Assert.Equal(EffectOutcome.Uncertain, Assert.Single(register.Entries()).Outcome);
        producer.Verify(p => p.ProduceAsync(It.IsAny<string>(), It.IsAny<Message<string, string>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WithoutARegisterOrUnderWhatIfNothingIsRecorded()
    {
        var producer = Producer(PersistenceStatus.Persisted);
        await using (var kafka = new KafkaDataSource(Context(), "localhost:9092", "t", null, null, producer.Object))
            await kafka.WriteBatches(Rows(1), append: true, CancellationToken.None);
        producer.Verify(p => p.ProduceAsync(It.IsAny<string>(), It.IsAny<Message<string, string>>(), It.IsAny<CancellationToken>()), Times.Once);

        var quiet = Producer();
        await using var whatIf = new KafkaDataSource(Context(whatIf: true), "localhost:9092", "t", null, null, quiet.Object);
        var register = new EffectRegister();
        using (MutationGuard.Attach(register))
            await whatIf.WriteBatches(Rows(2), append: true, CancellationToken.None);
        Assert.Empty(register.Entries());
        quiet.Verify(p => p.ProduceAsync(It.IsAny<string>(), It.IsAny<Message<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // A produce call added anywhere in the product source must go through the guard, as the one that exists does.
    [Fact]
    public void EveryKafkaProduceInTheSourceIsGuarded()
    {
        var calls = Directory.EnumerateFiles(Path.Combine(Root(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(f =>
            {
                var lines = File.ReadAllLines(f);
                return lines.Select((line, i) => (File: f, Line: line, Previous: i > 0 ? lines[i - 1] : ""))
                    .Where(l => Regex.IsMatch(l.Line, @"\.(Produce|ProduceAsync|BeginProduce)\s*\("));
            })
            .ToList();

        Assert.NotEmpty(calls);
        Assert.All(calls, c => Assert.True(
            c.Line.Contains("MutationGuard.SendAsync(EffectKind.MessagePublish", StringComparison.Ordinal)
            || c.Previous.Contains("MutationGuard.SendAsync(EffectKind.MessagePublish", StringComparison.Ordinal),
            $"{Path.GetFileName(c.File)}: an unguarded Kafka produce: {c.Line.Trim()}"));
    }
}
