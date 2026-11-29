### Security

- **A Portal admin is a host administrator only on a Dedicated Orchestrator.** A federated
  Orchestrator without `Orchestrator:TenantId` is Shared. There, every Portal assertion is scoped to
  the tenant it carries, an admin's included: stopping the scheduler, managing host-wide secrets and
  connections, and seeing other tenants' fleet node details and sandbox admissions are refused.
  When one Portal owns the Orchestrator, set `Orchestrator:TenantId` to that Portal's tenant
  (`Portal:TenantId`, default `portal-host`). Every Docker compose file now does. The Orchestrator
  startup log names the host's tenancy on every start.

### Fixed

- The Docker Orchestrator now starts from the root `docker-compose.yml` (the SQLite setup in the
  installation guide) and from `deploy/docker/docker-compose.environment.yml` (the per-environment
  Postgres template). The image listens on all interfaces, which requires a Portal identity-signing
  secret that neither file set, so the container exited at startup. Both now pass
  `ORCH_IDENTITY_SIGNING_SECRET` from the environment to the Orchestrator and the Portal, and
  compose refuses to start without it; for the root file, put it in a `.env` file beside it. The per-environment template also declares `Standalone`
  Portal topology instead of inferring HA from its Postgres database and then reporting unhealthy,
  and its healthchecks no longer call `wget`, which the images do not contain.
