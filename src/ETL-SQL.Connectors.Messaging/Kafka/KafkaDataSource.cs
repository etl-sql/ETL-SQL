using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.Kafka
{
    public class KafkaDataSource : IDataSource, IRecordsOwnSends, IEffectKindDeclaring
    {
        /// <summary>
        /// Each produce is one entry (route KAFKA): completed when the broker reports the message
        /// persisted, otherwise uncertain. Idempotence is not enabled, so a resend may duplicate.
        /// </summary>
        public EffectKind WriteEffectKind => EffectKind.MessagePublish;

        private static readonly IReadOnlyList<string> MetadataColumns = Array.AsReadOnly(
            new[] { "partition", "offset", "key", "value", "timestamp", "headers" });

        private readonly string _bootstrapServers;
        private readonly string _topic;
        private readonly Dictionary<string, string> _options = new(StringComparer.OrdinalIgnoreCase);
        private readonly ILogger _logger;
        private readonly IExecutionContext? _context;

        private IConsumer<string, string>? _consumer;
        private IProducer<string, string>? _producer;

        // A WithTable clone borrows its parent's clients and must not close them on dispose; it owns
        // only a client it creates itself.
        private bool _ownsConsumer = true;
        private bool _ownsProducer = true;

        internal string BootstrapServers => _bootstrapServers;

        public KafkaDataSource(IExecutionContext context, string bootstrapServers, string topic, Dictionary<string, string>? options = null, IConsumer<string, string>? consumer = null, IProducer<string, string>? producer = null)
        {
            _context = context;
            _logger = context.Logger;
            _bootstrapServers = bootstrapServers;
            _topic = topic;
            _consumer = consumer;
            _producer = producer;

            if (options != null)
            {
                foreach (var kv in options)
                {
                    _options[kv.Key] = kv.Value;
                }
            }
        }

        public string Path => _topic;
        public Dictionary<string, string>? Options => _options;
        public string ConnectorType => "KAFKA";
        public WriteContract Writes => WriteContract.ReadOnly;

        private IConsumer<string, string> GetConsumer(ConsumerConfig config)
        {
            if (_consumer != null) return _consumer;
            _consumer = new ConsumerBuilder<string, string>(config).Build();
            _ownsConsumer = true;
            return _consumer;
        }

        private IProducer<string, string> GetProducer(ProducerConfig config)
        {
            if (_producer != null) return _producer;
            _producer = new ProducerBuilder<string, string>(config).Build();
            _ownsProducer = true;
            return _producer;
        }

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize, CancellationToken cancellationToken) =>
            ConnectorExceptionWrapper.WrapAsync(ReadBatchesCore(batchSize, cancellationToken), "Kafka", ShouldWrapProviderException);

        private async IAsyncEnumerable<DataTable> ReadBatchesCore(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // Consuming commits offsets, an effect the register does not record (publishes it does).
            ETL_SQL.Core.Execution.Effects.MutationGuard.RefuseUnsupportedRoute(ETL_SQL.Core.Execution.Effects.UnsupportedRoute.UnsupportedConnector);
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            var config = GetConsumerConfig();
            var consumer = GetConsumer(config);

            try
            {
                consumer.Subscribe(_topic);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Kafka", ex);
            }

            var columns = MetadataColumns;
            var table = new DataTable();
            table.SetColumns(columns);

            int maxMessages = _options.TryGetValue("MAX_MESSAGES", out var m) && int.TryParse(m, out var maxVal) ? maxVal : 1000;
            int timeoutMs = _options.TryGetValue("TIMEOUT_MS", out var t) && int.TryParse(t, out var timeoutVal) ? timeoutVal : 5000;

            int messageCount = 0;
            var startTime = DateTime.UtcNow;

            while (messageCount < maxMessages && (DateTime.UtcNow - startTime).TotalMilliseconds < timeoutMs)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                ConsumeResult<string, string>? result = null;
                try
                {
                    // Poll consumer
                    result = consumer.Consume(TimeSpan.FromMilliseconds(100));
                }
                catch (Exception ex) when (ShouldWrapProviderException(ex))
                {
                    throw ConnectorExceptionWrapper.Wrap("Kafka", ex);
                }

                if (result == null || result.IsPartitionEOF)
                {
                    if ((DateTime.UtcNow - startTime).TotalMilliseconds > 500 && table.Rows.Count > 0)
                    {
                        break;
                    }
                    if (result == null)
                    {
                        await Task.Delay(50, effectiveCancellationToken);
                    }
                    continue;
                }

                string headersJson = "[]";
                if (result.Message.Headers != null && result.Message.Headers.Count > 0)
                {
                    var headerList = result.Message.Headers
                        .Select(h => new { Key = h.Key, Value = System.Text.Encoding.UTF8.GetString(h.GetValueBytes()) });
                    headersJson = System.Text.Json.JsonSerializer.Serialize(headerList);
                }

                var row = table.NewRow();
                // COMPAT_BREAK: 0.22.0 — Partition/Offset were int/long; runtime integers are decimal.
                row["partition"] = (decimal)result.Partition.Value;
                row["offset"] = (decimal)result.Offset.Value;
                row["key"] = result.Message.Key;
                row["value"] = result.Message.Value;
                row["timestamp"] = result.Message.Timestamp.UtcDateTime;
                row["headers"] = headersJson;

                await table.AddRowAsync(row);
                messageCount++;

                if (table.Rows.Count >= batchSize)
                {
                    yield return table;
                    table = new DataTable();
                    table.SetColumns(columns);
                }
            }

            if (table.Rows.Count > 0 || messageCount == 0)
            {
                yield return table;
            }
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            WriteAsync(batches, append, cancellationToken);

        public async Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            if (_context != null && _context.IsWhatIf) return WriteResult.NotStated;

            var config = GetProducerConfig();
            var producer = GetProducer(config);
            long confirmed = 0, sent = 0;

            try
            {
                await foreach (var batch in batches.WithCancellation(effectiveCancellationToken))
                {
                    // COMPAT_BREAK: 0.25 — a complete read result can be sent back as messages.
                    // Other lowercase payload properties retain the existing whole-row JSON behavior.
                    var metadata = batch.ColumnNames.SequenceEqual(MetadataColumns, StringComparer.Ordinal);
                    var hasKey = metadata || batch.ColumnNames.Contains("Key");
                    var hasValue = metadata || batch.ColumnNames.Contains("Value");
                    foreach (var row in batch.Rows)
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        string? key = null;
                        string value;

                        if (hasKey)
                        {
                            key = row["key"]?.ToString();
                        }

                        if (hasValue)
                        {
                            value = row["value"]?.ToString() ?? "";
                        }
                        else
                        {
                            var rowDict = batch.ColumnNames.ToDictionary(c => c, c => row[c]);
                            value = System.Text.Json.JsonSerializer.Serialize(rowDict);
                        }

                        var message = new Message<string, string>
                        {
                            Key = key!,
                            Value = value
                        };

                        var report = await MutationGuard.SendAsync(EffectKind.MessagePublish, this,
                            () => producer.ProduceAsync(_topic, message, effectiveCancellationToken),
                            delivery => delivery.Status == PersistenceStatus.Persisted ? SendConclusion.Completed : SendConclusion.Uncertain);
                        sent++;
                        if (report?.Status == PersistenceStatus.Persisted) confirmed++;
                    }
                }
                return new WriteResult(confirmed);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("Kafka", ex);
            }
        }

        private ConsumerConfig GetConsumerConfig()
        {
            var config = new ConsumerConfig
            {
                BootstrapServers = _bootstrapServers,
                GroupId = _options.GetValueOrDefault("GROUP_ID", "etl-sql-group"),
                AutoOffsetReset = _options.GetValueOrDefault("AUTO_OFFSET_RESET", "Earliest").Equals("Latest", StringComparison.OrdinalIgnoreCase)
                    ? AutoOffsetReset.Latest
                    : AutoOffsetReset.Earliest,
                EnableAutoCommit = true
            };

            ApplySaslConfig(config);
            return config;
        }

        private ProducerConfig GetProducerConfig()
        {
            var config = new ProducerConfig
            {
                BootstrapServers = _bootstrapServers
            };

            ApplySaslConfig(config);
            return config;
        }

        private void ApplySaslConfig(ClientConfig config)
        {
            string username = _options.GetValueOrDefault("SASL_USERNAME", "");
            string password = _options.GetValueOrDefault("SASL_PASSWORD", "");

            if (password.StartsWith("ENC:") && _context != null)
            {
                password = _context.DecryptValue(password) ?? "";
            }

            if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password))
            {
                config.SaslUsername = username;
                config.SaslPassword = password;

                string mechanism = _options.GetValueOrDefault("SASL_MECHANISM", "Plain");
                config.SaslMechanism = mechanism.Equals("ScramSha512", StringComparison.OrdinalIgnoreCase)
                    ? SaslMechanism.ScramSha512
                    : mechanism.Equals("ScramSha256", StringComparison.OrdinalIgnoreCase)
                    ? SaslMechanism.ScramSha256
                    : SaslMechanism.Plain;

                config.SecurityProtocol = SecurityProtocol.SaslPlaintext;
            }

            // Applied with or without SASL: SECURITY_PROTOCOL = 'Ssl' alone is a TLS (or mutual-TLS)
            // connection, and was silently left in plaintext when it was only read alongside SASL.
            if (_options.TryGetValue("SECURITY_PROTOCOL", out var protocol) && !string.IsNullOrWhiteSpace(protocol))
                config.SecurityProtocol = ParseSecurityProtocol(protocol);
        }

        /// <summary>
        /// Accepts the documented names and librdkafka's own spelling (SASL_SSL). An unknown value is
        /// refused rather than read as a weaker protocol.
        /// </summary>
        internal static SecurityProtocol ParseSecurityProtocol(string value) =>
            value.Replace("_", "", StringComparison.Ordinal).Trim().ToUpperInvariant() switch
            {
                "SASLSSL" => SecurityProtocol.SaslSsl,
                "SSL" => SecurityProtocol.Ssl,
                "SASLPLAINTEXT" => SecurityProtocol.SaslPlaintext,
                "PLAINTEXT" => SecurityProtocol.Plaintext,
                _ => throw new ExecutionException(
                    $"Kafka SECURITY_PROTOCOL '{value}' is not supported. Use Plaintext, SaslPlaintext, SaslSsl or Ssl.")
            };

        public Task<IEnumerable<string>> GetColumnsAsync()
        {
            return Task.FromResult<IEnumerable<string>>(MetadataColumns);
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public IDataSource WithTable(string tableName)
        {
            return new KafkaDataSource(_context!, _bootstrapServers, tableName, _options, _consumer, _producer)
            {
                _ownsConsumer = false,
                _ownsProducer = false
            };
        }

        public ValueTask DisposeAsync()
        {
            try
            {
                if (_ownsConsumer)
                {
                    _consumer?.Close();
                    _consumer?.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("Kafka consumer close failed during dispose: {Error}", ex.GetType().Name);
            }
            try
            {
                if (_ownsProducer)
                {
                    _producer?.Flush();
                    _producer?.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("Kafka producer flush failed during dispose: {Error}", ex.GetType().Name);
            }

            _consumer = null;
            _producer = null;
            return ValueTask.CompletedTask;
        }

        private static bool ShouldWrapProviderException(Exception ex) =>
            ex is KafkaException or InvalidOperationException;

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);
    }
}
