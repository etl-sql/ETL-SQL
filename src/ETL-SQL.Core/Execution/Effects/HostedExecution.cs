using System;
using System.Threading;
using ETL_SQL.Common;

namespace ETL_SQL.Core.Execution.Effects;

/// <summary>
/// Whether the current run is an unattended hosted run (a scheduled, triggered, notification, ad-hoc API or
/// subscription run), as opposed to a run the local user started. PO RG10 (2026-12-15): on hosted runs an automatic
/// retry needs positive evidence that the failed attempt did not take effect. Absence of evidence that it began is not
/// that evidence. Statement-level retries apply the same rule. Standalone runs are unchanged.
/// <para>
/// A run is hosted when its flow entered <see cref="Enter"/> (the in-process hosted callers do), or when this process is
/// an Orchestrator worker or sandbox child (the parent marks its environment).
/// </para>
/// </summary>
public static class HostedExecution
{
    /// <summary>Set in a sandbox child's environment by the Orchestrator; a worker child carries the worker marker.</summary>
    public const string HostedRunEnvironmentName = "ETLSQL_HOSTED_RUN";

    private static readonly AsyncLocal<bool> s_entered = new();

    /// <summary>True when the current flow runs an unattended hosted run.</summary>
    public static bool IsActive =>
        s_entered.Value
        || WorkerConfigurationBoundary.IsOrchestratorWorker()
        || Environment.GetEnvironmentVariable(HostedRunEnvironmentName) == "1";

    /// <summary>Marks the current flow as an unattended hosted run until the returned scope is disposed.</summary>
    public static IDisposable Enter()
    {
        var previous = s_entered.Value;
        s_entered.Value = true;
        return new Scope(previous);
    }

    private sealed class Scope(bool previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            s_entered.Value = previous;
        }
    }
}
