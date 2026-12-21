### Security

- `EXECUTE TOOL` with a Hardened isolation profile now refuses a configured container runtime that is not gVisor or Kata. `runc` or any other shared-kernel runtime used to pass as long as `Tools:Limits:HardenedContainerRuntime` was set. The sandbox provider and container tools now check one shared allowlist.

### Internal

- Qualify the hardened sandbox runtime on a live gVisor host: the workload kernel differs from the host kernel; the worker-protocol v2 gate refuses the current worker image before any container is created; the time and memory ceilings each stop a job that exceeds them, with a control job that fits; a process ceiling below what the sandbox needs keeps the job from starting; the CPU ceiling is applied and metering takes one of its two documented forms; and `runc`, tag-only images and unregistered runtimes are refused. Set `ETLSQL_HARDENED_EVIDENCE_DIR` to record each check.
