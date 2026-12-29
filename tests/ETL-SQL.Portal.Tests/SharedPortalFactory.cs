using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Portal.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ETL_SQL.Portal.Tests;

/// <summary>
/// An in-process Shared Portal: shared tenancy on, and each request's tenant taken from its verified
/// credential, as in production. Used by the SA06 transition fixtures (SA08, SA35).
/// </summary>
internal sealed class SharedPortalFactory : PortalWebFactory
{
    protected override void CustomizeConfiguration(Dictionary<string, string?> settings) =>
        settings["Portal:SharedTenancy:Enabled"] = "true";

    protected override void CustomizePortalConfig(PortalConfig config) =>
        config.SharedTenancy.Enabled = true;

    protected override void CustomizeServices(IServiceCollection services)
    {
        services.RemoveAll<TenantContext>();
        services.AddScoped<TenantContext>(sp =>
            sp.GetRequiredService<RequestTenantContextAccessor>().RequireCurrent());
    }
}
