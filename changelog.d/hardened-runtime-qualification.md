### Security

- `EXECUTE TOOL` with a Hardened isolation profile now refuses a configured container runtime that is not gVisor or Kata. `runc` or any other shared-kernel runtime used to pass as long as `Tools:Limits:HardenedContainerRuntime` was set. The sandbox provider and container tools now check one shared allowlist.

### Internal

- Qualify the hardened sandbox runtime on a live gVisor host: the workload kernel differs from the host kernel, a job completes through the worker-protocol v2 gate, the time, memory and process limits each stop a job that exceeds them, the CPU ceiling is applied and metering is recorded, and `runc`, tag-only images and unregistered runtimes are refused. Set `ETLSQL_HARDENED_EVIDENCE_DIR` to record each check.
