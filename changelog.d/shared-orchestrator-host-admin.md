### Breaking Changes

- **A Portal admin is a host administrator only on a Dedicated Orchestrator.** A federated
  Orchestrator without `Orchestrator:TenantId` is Shared. There, every Portal assertion is scoped to
  the tenant it carries, an admin's included. Stopping the scheduler, managing host-wide secrets and
  connections, and seeing other tenants' fleet node details and sandbox admissions are refused.
  Before this release a tenant admin on a Shared host could do all of them.

  If one Portal owns the Orchestrator, set `Orchestrator:TenantId` to that Portal's tenant
  (`Portal:TenantId`, default `portal-host`) before upgrading. The HA compose template now sets it.
  The Orchestrator startup log names the host's tenancy on every start.
