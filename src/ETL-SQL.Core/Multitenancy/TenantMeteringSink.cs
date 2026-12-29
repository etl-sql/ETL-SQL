using System.Threading.Tasks;

namespace ETL_SQL.Core.Multitenancy;

/// <summary>
/// Records counts-only usage for a tenant without ever failing the work it describes (SA30, SA37).
/// The production implementation writes the ledger inline and, when the ledger refuses, keeps the
/// event in a node-local outbox for replay, so an outage delays billing evidence instead of losing it.
/// Implementations must not throw.
/// </summary>
public interface ITenantMeteringSink
{
    Task RecordAsync(TenantContext tenant, TenantMeteringEvent usage);
}
