### Changed

- **Sandbox CPU and memory are measured by the host.** Tenant metering for a Docker sandbox no
  longer takes CPU time and peak memory from the engine's own report inside the container. The
  Orchestrator reads the running container's cgroup counters about once a second and meters those:
  CPU used by every process in the container, and the container's peak memory including page cache
  and scratch.
  - **Fails closed.** If reads stop before a run ends, the unread time beyond a 5-second grace
    period is charged at the profile's CPU and memory limits. The job's own outcome is unchanged.
  - **Needs cgroup v2.** On a host or runtime without cgroup v2 counters inside the sandbox, every
    run longer than 5 seconds is charged at its limits. Check with
    `docker info --format '{{.CgroupVersion}}'`, which must print `2`.
  - A run shorter than the grace period is charged only what was read, which may be nothing.
  - New metrics: `etlsql.orchestrator.sandbox.counter_samples`, `unread_charged` and `unread_ms`.
  - Job history shows the same host-measured values for sandboxed runs.
