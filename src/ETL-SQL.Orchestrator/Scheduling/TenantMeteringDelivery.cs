using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ETL_SQL.Orchestrator.Scheduling;

/// <summary>Settings for the node-local metering outbox (SA30 §2.3), bound from <c>Orchestrator:MeteringOutbox</c>.</summary>
public sealed class MeteringOutboxOptions
{
    /// <summary>The outbox database file. Defaults to <c>metering-outbox.db</c> beside the Orchestrator's local database.</summary>
    public string? Path { get; set; }

    /// <summary>Events older than this are dropped instead of retried.</summary>
    public int RetentionDays { get; set; } = 7;

    /// <summary>When the outbox holds this many events, the oldest are dropped so recent evidence survives.</summary>
    public int MaxPendingEvents { get; set; } = 100_000;

    /// <summary>Events replayed per drain pass, oldest first.</summary>
    public int BatchSize { get; set; } = 50;

    /// <summary>How often the drain loop looks for due events.</summary>
    public int PollIntervalSeconds { get; set; } = 5;

    public static MeteringOutboxOptions FromConfiguration(IConfiguration configuration)
    {
        var options = new MeteringOutboxOptions();
        configuration.GetSection("Orchestrator:MeteringOutbox").Bind(options);
        if (options.RetentionDays <= 0) throw new InvalidOperationException("Orchestrator:MeteringOutbox:RetentionDays must be positive.");
        if (options.MaxPendingEvents <= 0) throw new InvalidOperationException("Orchestrator:MeteringOutbox:MaxPendingEvents must be positive.");
        if (options.BatchSize <= 0) throw new InvalidOperationException("Orchestrator:MeteringOutbox:BatchSize must be positive.");
        if (options.PollIntervalSeconds <= 0) throw new InvalidOperationException("Orchestrator:MeteringOutbox:PollIntervalSeconds must be positive.");
        if (string.IsNullOrWhiteSpace(options.Path))
        {
            // Beside the local database, never in the shared ledger: an outage of a shared ledger
            // database must not also take the outbox down.
            var database = configuration["Orchestrator:DatabasePath"];
            var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(
                string.IsNullOrWhiteSpace(database) ? SQLiteJobHistoryStore.DefaultDbPath() : database))!;
            options.Path = System.IO.Path.Combine(directory, "metering-outbox.db");
        }
        return options;
    }
}

/// <summary>One counts-only event waiting in the outbox.</summary>
public sealed record MeteringOutboxEntry(long Id, string TenantId, TenantMeteringEvent Event, int Attempts, DateTimeOffset EnqueuedUtc);

/// <summary>Events dropped from one tenant to keep the outbox within its cap (SA36).</summary>
public sealed record MeteringOutboxEviction(string TenantId, int Count);

/// <summary>
/// The node-local SQLite outbox for metering events the ledger refused (SA30 §2.2). It holds only the
/// already-validated counts-only event and its tenant id, keyed by the event's ledger identity, so a
/// replay after a crash writes the same <c>(tenant_id, source, source_event_id)</c> the ledger dedupes.
/// </summary>
public sealed class SqliteMeteringOutbox
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _initialized;

    public SqliteMeteringOutbox(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        FilePath = System.IO.Path.GetFullPath(path);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // A low-traffic node-local file: hold no handle between uses, so nothing keeps it locked.
            Pooling = false
        }.ToString();
    }

    public string FilePath { get; }

    /// <summary>Whether the outbox has ever been written. A healthy ledger never creates it.</summary>
    public bool Exists => _initialized || File.Exists(FilePath);

    /// <summary>
    /// Adds an event. To stay within <paramref name="maxPending"/> it then drops the oldest events of the
    /// tenant holding the most, so one busy tenant during a ledger outage cannot push out a quiet tenant's
    /// evidence (SA36). A duplicate of a pending event adds nothing and drops nothing. Returns whose events
    /// were dropped, and how many.
    /// </summary>
    public async Task<IReadOnlyList<MeteringOutboxEviction>> EnqueueAsync(string tenantId, TenantMeteringEvent usage,
        DateTimeOffset nowUtc, int maxPending)
    {
        await _gate.WaitAsync();
        try
        {
            await using var connection = await OpenAsync();
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();

            // The same attempt enqueued twice is one event; the first copy keeps its place in line. Insert
            // first, so a duplicate never evicts anyone's evidence to make room it does not use.
            await using var insert = Command(connection, transaction, """
                INSERT INTO tenant_metering_outbox
                    (tenant_id, source, source_event_id, event_json, enqueued_utc_ms, attempts, next_attempt_utc_ms)
                VALUES ($tenant, $source, $event, $json, $now, 0, $now)
                ON CONFLICT (tenant_id, source, source_event_id) DO NOTHING
                """);
            insert.Parameters.AddWithValue("$tenant", tenantId);
            insert.Parameters.AddWithValue("$source", usage.Source.ToString());
            insert.Parameters.AddWithValue("$event", usage.SourceEventId);
            insert.Parameters.AddWithValue("$json", JsonSerializer.Serialize(usage, Json));
            insert.Parameters.AddWithValue("$now", nowUtc.ToUnixTimeMilliseconds());
            var inserted = await insert.ExecuteNonQueryAsync();

            var overflow = inserted == 0 ? 0 : await CountAsync(connection, transaction) - maxPending;
            var evicted = new Dictionary<string, int>(StringComparer.Ordinal);
            if (overflow <= 0)
            {
                await transaction.CommitAsync();
                return [];
            }

            // The event just added counts toward its tenant's size but is never itself evicted.
            await using var lastId = Command(connection, transaction, "SELECT last_insert_rowid()");
            var newId = (long)(await lastId.ExecuteScalarAsync())!;
            while (overflow > 0)
            {
                // Take from the largest tenant down to the runner-up's size (at least one event), so a
                // lowered cap evicts in a few statements rather than one row at a time.
                var (largest, runnerUp) = await LargestTenantsAsync(connection, transaction, newId);
                if (largest is null)
                    break;

                await using var evict = Command(connection, transaction, """
                    DELETE FROM tenant_metering_outbox WHERE id IN
                        (SELECT id FROM tenant_metering_outbox WHERE tenant_id = $tenant AND id <> $new ORDER BY id LIMIT $n)
                    """);
                evict.Parameters.AddWithValue("$tenant", largest.Value.Tenant);
                evict.Parameters.AddWithValue("$new", newId);
                evict.Parameters.AddWithValue("$n", Math.Min(overflow, Math.Max(1, largest.Value.Pending - runnerUp)));
                var removed = await evict.ExecuteNonQueryAsync();
                if (removed == 0)
                    break;
                evicted[largest.Value.Tenant] = evicted.GetValueOrDefault(largest.Value.Tenant) + removed;
                overflow -= removed;
            }

            await transaction.CommitAsync();
            return [.. evicted.Select(e => new MeteringOutboxEviction(e.Key, e.Value))];
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The tenant with the most pending events and the next-largest count, among tenants holding an event
    /// other than <paramref name="newId"/>. On a tie it is the tenant that enqueued most recently: the one
    /// still adding events, not the one that has waited longest.
    /// </summary>
    private static async Task<((string Tenant, long Pending)? Largest, long RunnerUp)> LargestTenantsAsync(
        SqliteConnection connection, SqliteTransaction transaction, long newId)
    {
        await using var query = Command(connection, transaction, """
            SELECT tenant_id, COUNT(*) AS pending FROM tenant_metering_outbox
            GROUP BY tenant_id HAVING SUM(id <> $new) > 0
            ORDER BY pending DESC, MAX(id) DESC LIMIT 2
            """);
        query.Parameters.AddWithValue("$new", newId);
        await using var reader = await query.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return (null, 0);
        var largest = (reader.GetString(0), reader.GetInt64(1));
        return (largest, await reader.ReadAsync() ? reader.GetInt64(1) : 0);
    }

    /// <summary>Events due for a retry at <paramref name="nowUtc"/>, oldest first.</summary>
    public async Task<IReadOnlyList<MeteringOutboxEntry>> DueAsync(DateTimeOffset nowUtc, int limit)
    {
        await _gate.WaitAsync();
        try
        {
            await using var connection = await OpenAsync();
            await using var select = Command(connection, null, """
                SELECT id, tenant_id, event_json, attempts, enqueued_utc_ms FROM tenant_metering_outbox
                WHERE next_attempt_utc_ms <= $now ORDER BY id LIMIT $limit
                """);
            select.Parameters.AddWithValue("$now", nowUtc.ToUnixTimeMilliseconds());
            select.Parameters.AddWithValue("$limit", limit);
            var entries = new List<MeteringOutboxEntry>();
            await using var reader = await select.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                entries.Add(new MeteringOutboxEntry(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    JsonSerializer.Deserialize<TenantMeteringEvent>(reader.GetString(2), Json)
                        ?? throw new InvalidDataException("A metering outbox row holds no event."),
                    reader.GetInt32(3),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4))));
            }
            return entries;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task DeleteAsync(long id) => ExecuteAsync(
        "DELETE FROM tenant_metering_outbox WHERE id = $id", ("$id", id));

    public Task RescheduleAsync(long id, int attempts, DateTimeOffset nextAttemptUtc) => ExecuteAsync(
        "UPDATE tenant_metering_outbox SET attempts = $attempts, next_attempt_utc_ms = $next WHERE id = $id",
        ("$id", id), ("$attempts", attempts), ("$next", nextAttemptUtc.ToUnixTimeMilliseconds()));

    /// <summary>Drops events enqueued before <paramref name="cutoffUtc"/>. Returns how many were dropped.</summary>
    public Task<int> PruneOlderThanAsync(DateTimeOffset cutoffUtc) => ExecuteAsync(
        "DELETE FROM tenant_metering_outbox WHERE enqueued_utc_ms < $cutoff", ("$cutoff", cutoffUtc.ToUnixTimeMilliseconds()));

    public async Task<long> CountAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await using var connection = await OpenAsync();
            return await CountAsync(connection, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<int> ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await _gate.WaitAsync();
        try
        {
            await using var connection = await OpenAsync();
            await using var command = Command(connection, null, sql);
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value);
            return await command.ExecuteNonQueryAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<long> CountAsync(SqliteConnection connection, SqliteTransaction? transaction)
    {
        await using var count = Command(connection, transaction, "SELECT COUNT(*) FROM tenant_metering_outbox");
        return Convert.ToInt64(await count.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        if (!_initialized)
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        if (!_initialized)
        {
            await using var schema = Command(connection, null, """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS tenant_metering_outbox (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    tenant_id TEXT NOT NULL,
                    source TEXT NOT NULL,
                    source_event_id TEXT NOT NULL,
                    event_json TEXT NOT NULL,
                    enqueued_utc_ms INTEGER NOT NULL,
                    attempts INTEGER NOT NULL,
                    next_attempt_utc_ms INTEGER NOT NULL,
                    UNIQUE (tenant_id, source, source_event_id)
                );
                CREATE INDEX IF NOT EXISTS ix_tenant_metering_outbox_due
                    ON tenant_metering_outbox (next_attempt_utc_ms, id);
                """);
            await schema.ExecuteNonQueryAsync();
            _initialized = true;
        }
        return connection;
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }
}

/// <summary>
/// Delivers counts-only metering events from the scheduler (SA30) and from Portal storage and the
/// Gateway broker (SA37). A healthy ledger is written inline;
/// an event the ledger refuses goes to the node-local outbox and is replayed with backoff. Delivery
/// is observational only: nothing here can fail, retry, or change the outcome of the attempt it records.
/// </summary>
public sealed class TenantMeteringDelivery : ITenantMeteringSink
{
    private readonly ITenantMeteringLedger _ledger;
    private readonly SqliteMeteringOutbox? _outbox;
    private readonly MeteringOutboxOptions _options;
    private readonly string? _hostTenant;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly Func<double> _jitter;
    private int _consecutiveOutboxFailures;

    public TenantMeteringDelivery(
        ITenantMeteringLedger ledger,
        IConfiguration configuration,
        ILogger<TenantMeteringDelivery> logger,
        SqliteMeteringOutbox? outbox = null,
        MeteringOutboxOptions? options = null,
        TimeProvider? clock = null,
        Func<double>? jitter = null)
        : this(ledger, configuration["Orchestrator:TenantId"], logger, outbox, options, clock, jitter)
    {
    }

    /// <param name="hostTenant">A dedicated host's configured tenant, or null on a shared host, where each
    /// event's tenant comes from a verified credential.</param>
    public TenantMeteringDelivery(
        ITenantMeteringLedger ledger,
        string? hostTenant,
        ILogger logger,
        SqliteMeteringOutbox? outbox,
        MeteringOutboxOptions? options,
        TimeProvider? clock,
        Func<double>? jitter)
    {
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _hostTenant = string.IsNullOrWhiteSpace(hostTenant) ? null : hostTenant;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _outbox = outbox;
        _options = options ?? new MeteringOutboxOptions();
        _clock = clock ?? TimeProvider.System;
        // A uniform draw in [-1, 1]; tests pass a fixed value to pin the schedule.
        _jitter = jitter ?? (() => Random.Shared.NextDouble() * 2 - 1);
        if (_outbox is not null)
            SchedulerObservability.ObserveOutboxPending(this);
    }

    internal bool HasOutbox => _outbox is not null;

    internal TimeSpan PollInterval => TimeSpan.FromSeconds(_options.PollIntervalSeconds);

    internal long LastKnownPending { get; private set; }

    /// <summary>
    /// Records one attempt's event. Never throws: a failure is logged, counted and, when an outbox is
    /// configured, kept for replay.
    /// </summary>
    /// <inheritdoc />
    public Task RecordAsync(TenantContext tenant, TenantMeteringEvent usage)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return DeliverAsync(tenant.Tenant.Value, usage);
    }

    public async Task DeliverAsync(string tenantId, TenantMeteringEvent usage)
    {
        TenantContext tenant;
        try
        {
            tenant = ResolveTenant(tenantId);
            usage.Validate();
        }
        catch (Exception ex)
        {
            // An event this host may not write for this tenant can never succeed; it is not retried.
            _logger.LogError(
                "Refused counts-only tenant metering for event {SourceEventId}: {ErrorType}: {Error}",
                usage.SourceEventId, ex.GetType().Name, SecretRedactor.Redact(ex.Message));
            SchedulerObservability.RecordMeteringDropped(usage.Source, "invalid");
            return;
        }

        try
        {
            await _ledger.AppendAsync(tenant, usage, CancellationToken.None);
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Failed to append counts-only tenant metering for event {SourceEventId}: {ErrorType}: {Error}",
                usage.SourceEventId, ex.GetType().Name, SecretRedactor.Redact(ex.Message));
            SchedulerObservability.RecordMeteringAppendFailed(usage.Source, "inline", ex);
        }

        if (_outbox is null)
            return;

        try
        {
            var evictions = await _outbox.EnqueueAsync(tenantId, usage, _clock.GetUtcNow(), _options.MaxPendingEvents);
            SchedulerObservability.RecordMeteringOutboxEnqueued(usage.Source);
            foreach (var eviction in evictions)
            {
                _logger.LogWarning(
                    "The metering outbox reached {MaxPendingEvents} events; dropped the {Evicted} oldest of tenant {TenantId}, which held the most.",
                    _options.MaxPendingEvents, eviction.Count, eviction.TenantId);
                SchedulerObservability.RecordMeteringDropped(usage.Source, "capacity", eviction.Count, eviction.TenantId);
            }
            LastKnownPending = await _outbox.CountAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Could not keep metering event {SourceEventId} in the outbox at {OutboxPath}; it is lost: {ErrorType}: {Error}",
                usage.SourceEventId, _outbox.FilePath, ex.GetType().Name, SecretRedactor.Redact(ex.Message));
            SchedulerObservability.RecordMeteringDropped(usage.Source, "spool_failed");
        }
    }

    /// <summary>
    /// Counts a failure that happened before any event reached this delivery — a host's metering pass
    /// that could not list its tenants, or a usage total it could not read — on the same
    /// <c>append_failed</c> counter as ledger failures, tagged with <paramref name="stage"/>, so
    /// operators alarm on one metric. Per SA30 §2.1 it never affects health or admission.
    /// </summary>
    public static void RecordUpstreamFailure(TenantMeteringSource source, string stage, Exception error) =>
        SchedulerObservability.RecordMeteringAppendFailed(source, stage, error);

    /// <summary>
    /// One drain pass: drops expired events, then replays due events oldest first until the ledger
    /// refuses one. Returns how many were delivered.
    /// </summary>
    public async Task<int> DrainOnceAsync(CancellationToken cancellationToken = default)
    {
        // An outbox that was never written has nothing to replay; opening it would create it.
        if (_outbox is null || !_outbox.Exists) return 0;
        var now = _clock.GetUtcNow();
        var expired = await _outbox.PruneOlderThanAsync(now.AddDays(-_options.RetentionDays));
        if (expired > 0)
        {
            _logger.LogWarning(
                "Dropped {Expired} metering events older than {RetentionDays} days from the outbox.",
                expired, _options.RetentionDays);
            SchedulerObservability.RecordMeteringDropped(TenantMeteringSource.Scheduler, "expired", expired);
        }

        var delivered = 0;
        foreach (var entry in await _outbox.DueAsync(now, _options.BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            TenantContext tenant;
            try
            {
                tenant = ResolveTenant(entry.TenantId);
                entry.Event.Validate();
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    "Dropped outboxed metering event {SourceEventId}; this host may no longer write it: {ErrorType}: {Error}",
                    entry.Event.SourceEventId, ex.GetType().Name, SecretRedactor.Redact(ex.Message));
                SchedulerObservability.RecordMeteringDropped(entry.Event.Source, "invalid");
                await _outbox.DeleteAsync(entry.Id);
                continue;
            }

            try
            {
                // A crash between this append and the delete replays the same ledger identity,
                // which the ledger's unique key turns into a no-op.
                await _ledger.AppendAsync(tenant, entry.Event, CancellationToken.None);
            }
            catch (Exception ex)
            {
                var attempts = entry.Attempts + 1;
                var next = now + Backoff(attempts, _jitter());
                await _outbox.RescheduleAsync(entry.Id, attempts, next);
                SchedulerObservability.RecordMeteringAppendFailed(entry.Event.Source, "outbox", ex);
                if (_consecutiveOutboxFailures++ == 0)
                    _logger.LogError(
                        "The metering ledger is still refusing outboxed events: {ErrorType}: {Error}. Next retry of {SourceEventId} at {NextAttemptUtc:o}.",
                        ex.GetType().Name, SecretRedactor.Redact(ex.Message), entry.Event.SourceEventId, next);
                // The ledger is down; the rest of the batch would fail the same way.
                break;
            }

            await _outbox.DeleteAsync(entry.Id);
            SchedulerObservability.RecordMeteringOutboxDelivered(entry.Event.Source);
            delivered++;
        }

        LastKnownPending = await _outbox.CountAsync();
        if (delivered > 0)
        {
            _consecutiveOutboxFailures = 0;
            _logger.LogInformation(
                "Delivered {Delivered} outboxed metering events to the ledger; {Pending} still pending.",
                delivered, LastKnownPending);
        }
        return delivered;
    }

    /// <summary>
    /// SA30 §2.2: 5 s doubling per failed replay, capped at 5 minutes, with ±20% jitter.
    /// <paramref name="jitter"/> is a draw in [-1, 1].
    /// </summary>
    internal static TimeSpan Backoff(int attempts, double jitter)
    {
        if (attempts < 1) throw new ArgumentOutOfRangeException(nameof(attempts));
        var seconds = Math.Min(300d, 5d * Math.Pow(2, Math.Min(attempts - 1, 16)));
        return TimeSpan.FromSeconds(seconds * (1 + 0.2 * Math.Clamp(jitter, -1, 1)));
    }

    /// <summary>The same host/credential rule the scheduler uses for the attempt's tenant (SA30 §2.4).</summary>
    private TenantContext ResolveTenant(string tenantId)
    {
        var tenant = _hostTenant is null
            ? TenantContext.FromVerifiedCredential(tenantId)
            : TenantContext.FromHostConfiguration(_hostTenant);
        tenant.RequireTenant(tenantId);
        return tenant;
    }
}
