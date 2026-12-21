using System.Collections.Concurrent;
using System.Text.Json;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Scheduling;
using Microsoft.Extensions.Logging;

namespace ETL_SQL.Orchestrator.Storage.Dispatch;

/// <summary>
/// Dormant parent refresh step. Claim affected registrations together, then take each store lock
/// outside the policy gate. An uncertain or failed fence write is retried until it is durably
/// stored or the attempt ends, and every non-durable outcome raises a security event.
/// </summary>
internal sealed class PolicyFenceCoordinator : IAsyncDisposable
{
    private readonly PolicyGate _gate;
    private readonly DispatchAuthorityStore _store;
    private readonly TimeProvider _clock;
    private readonly ILogger? _logger;
    private readonly Action<NonDurableFenceEvent>? _onSecurityEvent;
    private readonly TimeSpan _retryInterval;
    private readonly string? _pendingJournalPath;
    private readonly Lock _journalLock = new();
    private readonly ConcurrentDictionary<string, int> _pendingRetries = new(StringComparer.Ordinal);
    private readonly Lock _loopLock = new();
    private CancellationTokenSource? _retryCts;
    private Task? _retryTask;
    private bool _disposed;

    internal sealed record NonDurableFenceEvent(
        string AttemptId,
        DispatchOutcomeKind OutcomeKind,
        string? Code,
        int FailureCount,
        DateTimeOffset OccurredAtUtc,
        string? ErrorMessage = null);

    internal sealed record Result(string AttemptId, DispatchOutcome<long> First, DispatchOutcome<long>? Retry,
        TimeSpan Elapsed)
    {
        internal bool Durable => (Retry ?? First).Kind is DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed;
    }

    internal PolicyFenceCoordinator(
        PolicyGate gate,
        DispatchAuthorityStore store,
        TimeProvider clock,
        ILogger? logger = null,
        Action<NonDurableFenceEvent>? onSecurityEvent = null,
        TimeSpan? retryInterval = null,
        string? pendingJournalPath = null)
    {
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger;
        _onSecurityEvent = onSecurityEvent;
        _retryInterval = retryInterval ?? TimeSpan.FromMilliseconds(250);
        _pendingJournalPath = string.IsNullOrWhiteSpace(pendingJournalPath) ? null : pendingJournalPath;
        if (_retryInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retryInterval), "Retry interval must be positive.");
        _store.RegisterPolicyGate(_gate);
        LoadPendingJournal();
    }

    internal int PendingRetryCount => _pendingRetries.Count;

    internal async Task<IReadOnlyList<Result>> ApplyAsync(EffectiveEnterprisePolicy parent, PolicyChange change,
        CancellationToken cancellationToken)
    {
        var started = _clock.GetTimestamp();
        var affected = _gate.Apply(parent, change);
        foreach (var registration in affected)
            _pendingRetries.TryAdd(registration.AttemptId, 0);
        if (affected.Count > 0)
            PersistPendingJournal();
        var results = new List<Result>(affected.Count);
        foreach (var registration in affected)
        {
            var id = registration.AttemptId;
            var first = await TryFenceAsync(id, cancellationToken).ConfigureAwait(false);
            DispatchOutcome<long>? retry = null;
            if (IsRetryableFailure(first))
            {
                RaiseSecurityEvent(id, first.Kind, first.Code);
                retry = await TryFenceAsync(id, cancellationToken).ConfigureAwait(false);
                if (IsRetryableFailure(retry))
                {
                    RaiseSecurityEvent(id, retry.Kind, retry.Code);
                    EnqueueRetry(id);
                }
                else
                {
                    CompletePending(id);
                }
            }
            else
            {
                CompletePending(id);
            }
            results.Add(new Result(id, first, retry, _clock.GetElapsedTime(started)));
        }
        return results;
    }

    private async Task<DispatchOutcome<long>> TryFenceAsync(string attemptId, CancellationToken ct)
    {
        try
        {
            return await _store.FencePolicyAsync(attemptId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DispatchOutcome<long>(DispatchOutcomeKind.Refused, default, DispatchCodes.StoreError, ex);
        }
    }

    private static bool IsRetryableFailure(DispatchOutcome<long> outcome)
    {
        if (outcome.Kind is DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed)
            return false;
        if (outcome.Kind == DispatchOutcomeKind.Refused
            && outcome.Code is DispatchCodes.NotFound or DispatchCodes.WrongPhase)
            return false;
        return true;
    }

    private void RaiseSecurityEvent(string attemptId, DispatchOutcomeKind kind, string? code, string? error = null)
    {
        var count = _pendingRetries.AddOrUpdate(attemptId, 1, static (_, c) => c + 1);
        var evt = new NonDurableFenceEvent(attemptId, kind, code, count, _clock.GetUtcNow(), error);
        _logger?.LogCritical(
            "SECURITY_EVENT POLICY_FENCE_NON_DURABLE attempt={AttemptId} outcome={Outcome} code={Code} failures={Failures}",
            attemptId, kind, code ?? "<none>", count);
        _onSecurityEvent?.Invoke(evt);
    }

    private void CompletePending(string attemptId)
    {
        if (_pendingRetries.TryRemove(attemptId, out _))
            PersistPendingJournal();
    }

    private void LoadPendingJournal()
    {
        if (_pendingJournalPath is null || !File.Exists(_pendingJournalPath))
            return;
        string[]? recovered;
        lock (_journalLock)
        {
            var raw = File.ReadAllText(_pendingJournalPath);
            recovered = JsonSerializer.Deserialize<string[]>(raw);
        }
        if (recovered is null || recovered.Length == 0)
            return;
        foreach (var id in recovered)
        {
            if (string.IsNullOrWhiteSpace(id))
                continue;
            _gate.MarkPendingFence(id);
            EnqueueRetry(id);
        }
    }

    private void PersistPendingJournal()
    {
        if (_pendingJournalPath is null)
            return;
        var ids = _pendingRetries.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();
        lock (_journalLock)
        {
            var dir = Path.GetDirectoryName(_pendingJournalPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            if (ids.Length == 0)
            {
                if (File.Exists(_pendingJournalPath))
                    File.Delete(_pendingJournalPath);
                return;
            }
            var tmp = _pendingJournalPath + ".tmp";
            var json = JsonSerializer.Serialize(ids);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, _pendingJournalPath, overwrite: true);
        }
    }

    private void EnqueueRetry(string attemptId)
    {
        _pendingRetries.TryAdd(attemptId, 1);
        PersistPendingJournal();
        lock (_loopLock)
        {
            if (_disposed)
                return;
            if (_retryTask is { IsCompleted: false })
                return;
            _retryCts?.Dispose();
            _retryCts = new CancellationTokenSource();
            var ct = _retryCts.Token;
            _retryTask = Task.Run(() => RunRetryLoopAsync(ct), CancellationToken.None);
        }
    }

    private async Task RunRetryLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_retryInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                foreach (var id in _pendingRetries.Keys.ToArray())
                {
                    if (ct.IsCancellationRequested)
                        return;
                    DispatchOutcome<long> outcome;
                    try
                    {
                        outcome = await _store.FencePolicyAsync(id, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        RaiseSecurityEvent(id, DispatchOutcomeKind.Refused, DispatchCodes.StoreError, ex.Message);
                        continue;
                    }

                    if (!IsRetryableFailure(outcome))
                    {
                        CompletePending(id);
                    }
                    else
                    {
                        RaiseSecurityEvent(id, outcome.Kind, outcome.Code, outcome.Error?.Message);
                    }
                }

                lock (_loopLock)
                {
                    if (_pendingRetries.IsEmpty)
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Coordinator disposed.
        }
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_loopLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            cts = _retryCts;
            task = _retryTask;
            _retryCts = null;
            _retryTask = null;
        }

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
                if (task is not null)
                    await task.ConfigureAwait(false);
            }
            finally
            {
                cts.Dispose();
            }
        }
    }
}
