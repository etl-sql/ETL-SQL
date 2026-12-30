using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Orchestrator;
using ETL_SQL.Connectors.Rest;
using ETL_SQL.Connectors.Webhook;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using ETL_SQL.Services;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// Sends inside connectors: a connector that records its own sends gets one entry per
    /// attempt, begun before the call and concluded by the route's contract, and no outer entry from
    /// the interface guard; reads and credential exchanges record nothing.
    /// </summary>
    public sealed class MutationGuardSendTests
    {
        private static IExecutionContext Context()
        {
            var context = new Mock<IExecutionContext>();
            context.SetupGet(c => c.Logger).Returns(NullLogger.Instance);
            context.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);
            context.SetupGet(c => c.SecurityService).Returns(new SecurityService(NullLogger.Instance));
            context.SetupGet(c => c.ServiceProvider).Returns(new Mock<IServiceProvider>().Object);
            context.SetupGet(c => c.Connections).Returns(new Dictionary<string, IDataSource>());
            context.SetupGet(c => c.ExecutionPolicy).Returns(ExecutionPolicySnapshot.Capture(
                EnterprisePolicyRuntime.Current, "test", ScriptExecutionMode.Batch, "hash"));
            return context.Object;
        }

        private static async Task<IAsyncEnumerable<DataTable>> OneRow()
        {
            var table = new DataTable();
            table.SetColumns(["Text"]);
            await table.AddRowAsync(new Row { ["Text"] = "x" });
            return new[] { table }.ToAsyncEnumerable();
        }

        private sealed class QueuedHandler(params Func<HttpResponseMessage>[] responses) : HttpMessageHandler
        {
            private readonly Queue<Func<HttpResponseMessage>> _responses = new(responses);
            public List<int> EntriesAtSend { get; } = [];

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                EntriesAtSend.Add(MutationGuard.Current?.Entries().Count ?? 0);
                var response = _responses.Dequeue()();
                response.RequestMessage = request;
                return Task.FromResult(response);
            }
        }

        private static WebhookDataSource Webhook(HttpMessageHandler handler) =>
            new(Context(), "https://hooks.example.com/services/T000/B000/secret-token",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RETRY_BACKOFF_MS"] = "1" },
                PolicyBoundHttp.CreateClient(handler));

        [Fact]
        public async Task AWebhookSendIsOneEntryAndARetryableStatusIsUncertainAndNotResent()
        {
            var handler = new QueuedHandler(
                () => new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("slow down") },
                () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
                await Assert.ThrowsAsync<ExecutionException>(async () => await MutationGuard.WriteBatches(Webhook(handler), await OneRow()));

            // No outer entry from the interface guard: the attempt saw only its own entry. the
            // webhook has no safe-retry contract, so the 429 is not resent while a register is attached.
            Assert.Equal([1], handler.EntriesAtSend);
            var entry = Assert.Single(register.Entries());
            Assert.Equal(EffectOutcome.Uncertain, entry.Outcome);
            Assert.Equal(EffectKind.Http, entry.Kind);
            Assert.Equal(nameof(WebhookDataSource), entry.Target);
            Assert.Equal(RemoteContinuation.Unknown, entry.RemoteContinuation);
        }

        [Fact]
        public async Task WithoutARegisterTheWebhookStillRetries()
        {
            var handler = new QueuedHandler(
                () => new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("slow down") },
                () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
            await MutationGuard.WriteBatches(Webhook(handler), await OneRow());
            Assert.Equal(2, handler.EntriesAtSend.Count);
        }

        // route HTTP-REST: with a register, a write that began a send is resent only under the
        // operator's IDEMPOTENCY_KEY_COLUMN contract.
        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 3)]
        public async Task ARestWriteIsResentAfterASendOnlyWithAnIdempotencyKey(bool keyed, int expectedRequests)
        {
            var requests = 0;
            await using var server = new LoopbackServer(_ => { Interlocked.Increment(ref requests); return (503, "{}"); });
            var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["METHOD"] = "POST",
                ["RETRY_COUNT"] = "2",
                ["RETRY_BACKOFF_MS"] = "1",
                ["RETRY_STATUS"] = "503"
            };
            if (keyed)
            {
                options["IDEMPOTENCY_KEY_COLUMN"] = "Text";
                options["BODY_MODE"] = "ROW_OBJECT";
            }
            var register = new EffectRegister();
            Exception? failure;
            using (MutationGuard.Attach(register))
                failure = await Record.ExceptionAsync(async () =>
                    await MutationGuard.WriteBatches(new RestDataSource(Context(), server.Url, options), await OneRow()));

            Assert.True(requests == expectedRequests, $"{requests} request(s); failure: {failure}");
            Assert.Equal(expectedRequests, register.Entries().Count);
        }

        // PO RG10, route HTTP-REST without a register: an unattended hosted run resends a write only under the
        // IDEMPOTENCY_KEY_COLUMN contract or after 408/429. A 503 can follow processing. Standalone runs keep retrying.
        [Theory]
        [InlineData(false, false, 503, 3)]
        [InlineData(true, false, 503, 1)]
        [InlineData(true, true, 503, 3)]
        [InlineData(true, false, 429, 3)]
        [Trait("CompatBreak", "0.24")]
        public async Task AHostedRestWriteIsResentOnlyUnderAKeyOrAfterAStatusThatProvesNoProcessing(
            bool hosted, bool keyed, int status, int expectedRequests)
        {
            var requests = 0;
            await using var server = new LoopbackServer(_ => { Interlocked.Increment(ref requests); return (status, "{}"); });
            var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["METHOD"] = "POST",
                ["RETRY_COUNT"] = "2",
                ["RETRY_BACKOFF_MS"] = "1",
                ["RETRY_STATUS"] = status.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            if (keyed)
            {
                options["IDEMPOTENCY_KEY_COLUMN"] = "Text";
                options["BODY_MODE"] = "ROW_OBJECT";
            }
            Exception? failure;
            using (hosted ? HostedExecution.Enter() : null)
                failure = await Record.ExceptionAsync(async () =>
                    await MutationGuard.WriteBatches(new RestDataSource(Context(), server.Url, options), await OneRow()));

            Assert.True(requests == expectedRequests, $"{requests} request(s); failure: {failure}");
        }

        // route SQL-NATIVE: a transient failure is retried with a register only if the attempt began no send.
        [Theory]
        [InlineData(true, false, 1)]
        [InlineData(true, true, 2)]
        [InlineData(false, false, 2)]
        public async Task ANativeRetryFollowsWhetherTheAttemptBeganASend(bool attached, bool failBeforeSend, int expectedAttempts)
        {
            var attempts = 0;
            var context = new Mock<IExecutionContext>();
            context.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);
            async Task<int> Run() => await ETL_SQL.Engine.Handlers.NativeBlockOptionResolver.ExecuteWithRetryAsync(3, "db", context.Object, _ =>
            {
                attempts++;
                if (attempts == 1)
                {
                    if (!failBeforeSend) using (MutationGuard.Begin(EffectKind.DatabaseStatement, "Db")) { }
                    throw new ExecutionException("lost") { TransientKind = TransientFailureKind.ConnectionLost };
                }
                return Task.FromResult(attempts);
            });

            var register = new EffectRegister();
            if (attached)
            {
                using (MutationGuard.Attach(register))
                {
                    if (expectedAttempts == 1) await Assert.ThrowsAsync<ExecutionException>(Run);
                    else Assert.Equal(expectedAttempts, await Run());
                }
            }
            else Assert.Equal(expectedAttempts, await Run());
            Assert.Equal(expectedAttempts, attempts);
        }

        // PO RG10: without a register, a hosted run still never retries a native block. No transient kind proves the
        // failed attempt took no effect. A standalone run keeps the opted-in retry.
        [Theory]
        [InlineData(false, TransientFailureKind.ConnectionLost, 2)]
        [InlineData(true, TransientFailureKind.ConnectionLost, 1)]
        [InlineData(true, TransientFailureKind.Deadlock, 1)]
        [InlineData(true, TransientFailureKind.SerializationFailure, 1)]
        [Trait("CompatBreak", "0.24")]
        public async Task AHostedRunNeverRetriesANativeBlock(bool hosted, TransientFailureKind kind, int expectedAttempts)
        {
            var attempts = 0;
            var context = new Mock<IExecutionContext>();
            context.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);
            Task<int> Run() => ETL_SQL.Engine.Handlers.NativeBlockOptionResolver.ExecuteWithRetryAsync(3, "db", context.Object, _ =>
            {
                attempts++;
                if (attempts == 1) throw new ExecutionException("transient") { TransientKind = kind };
                return Task.FromResult(attempts);
            });

            using (hosted ? HostedExecution.Enter() : null)
            {
                if (expectedAttempts == 1) await Assert.ThrowsAsync<ExecutionException>(Run);
                else Assert.Equal(expectedAttempts, await Run());
            }
            Assert.Equal(expectedAttempts, attempts);
            Assert.False(HostedExecution.IsActive);
        }

        [Fact]
        public async Task ADefinitiveRejectionSettlesTheWebhookSendAndATransportFailureDoesNot()
        {
            var rejected = new QueuedHandler(() => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("bad") });
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
                await Assert.ThrowsAsync<ExecutionException>(async () => await MutationGuard.WriteBatches(Webhook(rejected), await OneRow()));
            Assert.Equal(EffectOutcome.Completed, Assert.Single(register.Entries()).Outcome);

            var broken = new QueuedHandler(() => throw new HttpRequestException("connection reset"));
            var second = new EffectRegister();
            using (MutationGuard.Attach(second))
                await Assert.ThrowsAsync<ExecutionException>(async () => await MutationGuard.WriteBatches(Webhook(broken), await OneRow()));
            Assert.Equal(EffectOutcome.Uncertain, Assert.Single(second.Entries()).Outcome);
        }

        [Fact]
        public async Task ARestWriteIsAnHttpEntryAndARestReadRecordsNothing()
        {
            await using var server = new LoopbackServer(method => method == "GET" ? (200, "[{\"id\":1}]") : (201, "{}"));
            var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["METHOD"] = "POST" };
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            {
                var source = new RestDataSource(Context(), server.Url, options);
                await MutationGuard.WriteBatches(source, await OneRow());
                await foreach (var _ in new RestDataSource(Context(), server.Url).ReadBatches(10)) { }
            }

            var entry = Assert.Single(register.Entries());
            Assert.Equal(EffectKind.Http, entry.Kind);
            Assert.Equal(EffectOutcome.Completed, entry.Outcome);
            Assert.Equal(nameof(RestDataSource), entry.Target);
        }

        [Fact]
        public async Task ARestWriteAnsweredWithAServerErrorIsUncertain()
        {
            await using var server = new LoopbackServer(_ => (503, "{}"));
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            {
                var source = new RestDataSource(Context(), server.Url,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["METHOD"] = "POST" });
                await Assert.ThrowsAnyAsync<Exception>(async () => await MutationGuard.WriteBatches(source, await OneRow()));
            }

            Assert.Equal(EffectOutcome.Uncertain, Assert.Single(register.Entries()).Outcome);
            Assert.Equal(EffectAmbiguity.Uncertain, EffectRegisterSummary.Assess(register.Seal()) & EffectAmbiguity.Uncertain);
        }

        [Fact]
        public async Task ASendThatIsNotAnEffectRecordsNothingAndASynchronousGuardRefusesATask()
        {
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            {
                Assert.Equal(1, await MutationGuard.SendAsync(null, this, () => Task.FromResult(1)));
                Assert.Equal(2, MutationGuard.Send(EffectKind.MessagePublish, this, () => 2));
                var refused = Record.Exception(() => { MutationGuard.Send(EffectKind.MessagePublish, this, () => Task.CompletedTask); });
                Assert.IsType<ArgumentException>(refused);
            }

            var entry = Assert.Single(register.Entries());
            Assert.Equal(EffectKind.MessagePublish, entry.Kind);
            Assert.Equal(EffectOutcome.Completed, entry.Outcome);
        }

        [Fact]
        public async Task ASelfRecordingSourceIsToldWhenTheEngineCallIsAnEffect()
        {
            EffectKind? duringWrite = null, duringStatement = null, insideSend = EffectKind.Http;
            var source = new Mock<IDataSource>();
            source.As<IRecordsOwnSends>();
            source.Setup(s => s.WriteAsync(It.IsAny<IAsyncEnumerable<DataTable>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    duringWrite = MutationGuard.CallEffect;
                    await MutationGuard.SendAsync(MutationGuard.CallEffect, source.Object, () =>
                    {
                        insideSend = MutationGuard.CallEffect;
                        return Task.CompletedTask;
                    });
                    return WriteResult.NotStated;
                });

            async IAsyncEnumerable<DataTable> Results()
            {
                duringStatement = MutationGuard.CallEffect;
                await Task.Yield();
                yield return new DataTable();
            }

            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            {
                await MutationGuard.WriteBatches(source.Object, await OneRow());
                await foreach (var _ in MutationGuard.Statement(source.Object, Results)) { }
                Assert.Null(MutationGuard.CallEffect);
            }

            Assert.Equal(EffectKind.Unclassified, duringWrite);
            Assert.Equal(EffectKind.Unclassified, duringStatement);
            Assert.Null(insideSend);
            // Only the source's own send is recorded: no outer entry for the write or the statement.
            var entry = Assert.Single(register.Entries());
            Assert.Equal(EffectKind.Unclassified, entry.Kind);
        }

        [Fact]
        public async Task ResendsOfOneOperationCarryItsKey()
        {
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            {
                await Assert.ThrowsAsync<TimeoutException>(() =>
                    MutationGuard.SendAsync<int>(EffectKind.CloudWrite, this, () => throw new TimeoutException(), key: "etlsql_job"));
                await MutationGuard.SendAsync(EffectKind.CloudWrite, this, () => Task.FromResult(1), key: "etlsql_job");
                await MutationGuard.SendAsync(EffectKind.CloudWrite, this, () => Task.FromResult(1));
            }

            var entries = register.Entries();
            Assert.Equal(["etlsql_job", "etlsql_job", null], entries.Select(e => e.Key));
            Assert.Equal([EffectOutcome.Uncertain, EffectOutcome.Completed, EffectOutcome.Completed], entries.Select(e => e.Outcome));
        }

        [Fact]
        public async Task AnOrchestratorRequestIsAnEntryByItsMethodAndStatus()
        {
            var handler = new QueuedHandler(
                () => new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("{}") },
                () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") });
            await using var orchestrator = new OrchestratorDataSource(
                PolicyBoundHttp.CreateClient(handler, baseAddress: new Uri("http://orchestrator.test/")), "key", NullLogger.Instance);
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            {
                await orchestrator.ExecuteAdminStatementAsync(new TriggerJobStatement("nightly"), Context());
                await Assert.ThrowsAsync<ExecutionException>(() =>
                    orchestrator.ExecuteAdminStatementAsync(new TriggerJobStatement("nightly"), Context()));
            }

            var entries = register.Entries();
            Assert.Equal([EffectOutcome.Completed, EffectOutcome.Uncertain], entries.Select(e => e.Outcome));
            Assert.All(entries, e => Assert.Equal(nameof(OrchestratorDataSource), e.Target));
        }

        /// <summary>A loopback HTTP/1.1 server answering each request by its method.</summary>
        private sealed class LoopbackServer : IAsyncDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            private readonly Task _loop;
            public string Url { get; }

            public LoopbackServer(Func<string, (int Status, string Body)> respond)
            {
                _listener.Start();
                Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
                _loop = Serve(respond);
            }

            private async Task Serve(Func<string, (int Status, string Body)> respond)
            {
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                        await using var stream = client.GetStream();
                        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                        var requestLine = await reader.ReadLineAsync(_stop.Token) ?? "";
                        var length = 0;
                        string? line;
                        while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(_stop.Token)))
                        {
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                length = int.Parse(line["Content-Length:".Length..].Trim());
                        }
                        if (length > 0)
                        {
                            var buffer = new char[length];
                            var read = 0;
                            while (read < length)
                                read += await reader.ReadAsync(buffer.AsMemory(read, length - read), _stop.Token);
                        }
                        var (status, body) = respond(requestLine.Split(' ')[0]);
                        var payload = Encoding.UTF8.GetBytes(body);
                        var head = $"HTTP/1.1 {status} Test\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _stop.Token);
                        await stream.WriteAsync(payload, _stop.Token);
                    }
                }
                catch (Exception ex) when (_stop.IsCancellationRequested && ex is OperationCanceledException or IOException or SocketException)
                {
                    // Disposal stopped the listener: the serve loop ends.
                    return;
                }
            }

            public async ValueTask DisposeAsync()
            {
                await _stop.CancelAsync();
                _listener.Stop();
                await _loop;
                _stop.Dispose();
            }
        }
    }
}
