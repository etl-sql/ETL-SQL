using ETL_SQL.Core.Governance;

namespace ETL_SQL.Orchestrator.Scheduling;

/// <summary>
/// Dormant parent coordination for one policy authority. Only the pure comparison runs under the lock.
/// Callers perform durable fencing and cancellation after Apply returns and retire only terminal attempts.
/// </summary>
internal sealed class PolicyGate
{
    internal sealed record Registration(PolicyGate Authority, string AttemptId, long Generation, EffectiveEnterprisePolicy View)
    {
        internal bool CanProceed => Authority.CanProceed(this);
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Registration> _active = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private EffectiveEnterprisePolicy _current;
    private readonly TimeProvider _clock;
    private bool _blocked;
    private long _generation = 1;

    internal PolicyGate(EffectiveEnterprisePolicy initial, PolicyChange status, TimeProvider clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _current = WorkerPolicyProjector.Project(initial);
        _blocked = status.BlocksRegistration(_current);
    }

    internal Registration Register(string attemptId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);
        lock (_gate)
        {
            if (_blocked || Expired(_current)) throw new InvalidOperationException("Policy registration is suspended.");
            var registration = new Registration(this, attemptId, _generation, _current);
            if (!_active.TryAdd(attemptId, registration))
                throw new InvalidOperationException("The attempt already has a policy registration.");
            return registration;
        }
    }

    internal IReadOnlyList<Registration> Apply(EffectiveEnterprisePolicy parent, PolicyChange change)
    {
        lock (_gate)
        {
            _blocked = true;
            var next = WorkerPolicyProjector.Project(parent);
            var generation = checked(_generation + 1);
            var affected = new List<Registration>();
            foreach (var registration in _active.Values)
            {
                if (_pending.Contains(registration.AttemptId) || change.IsCritical(registration.View, next))
                    affected.Add(registration);
            }
            // A later relaxation cannot retract an outstanding fence, including one awaiting a retry.
            foreach (var registration in affected)
                _pending.Add(registration.AttemptId);
            _current = next;
            _generation = generation;
            _blocked = change.BlocksRegistration(next);
            return affected;
        }
    }

    internal bool CanProceed(Registration registration)
    {
        lock (_gate)
            return !_blocked && !Expired(_current) && !Expired(registration.View) && ReferenceEquals(_active.GetValueOrDefault(registration.AttemptId), registration)
                && !_pending.Contains(registration.AttemptId);
    }

    internal bool IsPendingFence(string attemptId)
    {
        lock (_gate)
            return _pending.Contains(attemptId);
    }

    internal void MarkPendingFence(string attemptId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);
        lock (_gate)
            _pending.Add(attemptId);
    }

    private bool Expired(EffectiveEnterprisePolicy view) => PolicyChange.Expired(view, _clock.GetUtcNow());

    internal void Retire(Registration registration)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_active.GetValueOrDefault(registration.AttemptId), registration))
                throw new InvalidOperationException("The policy registration is no longer current.");
            _active.Remove(registration.AttemptId);
            _pending.Remove(registration.AttemptId);
        }
    }
}
