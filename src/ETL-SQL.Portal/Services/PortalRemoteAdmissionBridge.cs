using ETL_SQL.Core.Execution.Effects;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Portal.Services;

/// <summary>
/// Default-off bridge between Portal job producers and the Orchestrator remote admission channel.
/// When <c>Orchestration:DurableDispatch:Enabled</c> is <c>false</c> (the default), calls are
/// inactive pass-throughs so legacy Portal behavior is unchanged. When enabled, missing
/// Orchestrator API configuration fails closed before any execution starts.
/// </summary>
public sealed class PortalRemoteAdmissionBridge(
    IConfiguration configuration,
    OrchestratorSettingsService settings,
    IRemoteAdmissionChannel? channel = null)
{
    public const string DisabledSectionKey = "Orchestration:DurableDispatch:Enabled";
    public const string DisabledCode = "DURABLE_DISPATCH_DISABLED";
    public const string MisconfiguredCode = "REMOTE_ADMISSION_NOT_CONFIGURED";

    public bool IsEnabled => configuration.GetValue<bool>(DisabledSectionKey);

    public IRemoteAdmissionChannel? ActiveChannel => IsEnabled ? channel : null;

    /// <summary>
    /// Verifies bridge readiness. Returns <c>(false, DURABLE_DISPATCH_DISABLED)</c> when disabled
    /// by default, <c>(false, REMOTE_ADMISSION_NOT_CONFIGURED)</c> when enabled without an
    /// Orchestrator URL/channel, and <c>(true, null)</c> only when enabled and fully configured.
    /// </summary>
    public (bool Ready, string? Code) CheckReadiness()
    {
        if (!IsEnabled)
            return (false, DisabledCode);

        if (channel is null || string.IsNullOrWhiteSpace(settings.ApiUrl))
            return (false, MisconfiguredCode);

        return (true, null);
    }

    /// <summary>
    /// Returns the configured remote admission channel when enabled, or throws fail-closed when
    /// enabled without an Orchestrator URL/channel. Returns <c>null</c> when disabled (default).
    /// </summary>
    public IRemoteAdmissionChannel? GetChannelOrThrowIfMisconfigured()
    {
        if (!IsEnabled)
            return null;

        if (channel is null || string.IsNullOrWhiteSpace(settings.ApiUrl))
            throw new InvalidOperationException(MisconfiguredCode);

        return channel;
    }
}
