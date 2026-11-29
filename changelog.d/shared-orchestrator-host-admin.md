### Security

- **A Portal admin is a host administrator only on a Dedicated Orchestrator.** A federated
  Orchestrator without `Orchestrator:TenantId` is Shared. There, every Portal assertion is scoped to
  the tenant it carries, an admin's included: stopping the scheduler, managing host-wide secrets and
  connections, and seeing other tenants' fleet node details and sandbox admissions are refused.
  When one Portal owns the Orchestrator, set `Orchestrator:TenantId` to that Portal's tenant
  (`Portal:TenantId`, default `portal-host`). Both Docker compose templates now do. The Orchestrator
  startup log names the host's tenancy on every start.

### Fixed

- The single-node Docker compose template (`deploy/docker/docker-compose.environment.yml`) now
  starts. Its Orchestrator binds a non-loopback address, which requires a Portal identity-signing
  secret the template never set, so the container exited at startup. It now takes
  `ORCH_IDENTITY_SIGNING_SECRET` from the environment file, as the HA template does. Its Portal
  declares `Standalone` topology instead of inferring HA from its Postgres database and then
  reporting unhealthy, and the healthchecks no longer call `wget`, which the images do not contain.
