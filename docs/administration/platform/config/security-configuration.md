# Security Configuration

> **Applies to:** Solo · Team · Enterprise · SaaS

Configure the zero-trust execution sandbox: path boundaries, egress fencing, file-operation limits, regex and SMTP anti-abuse ceilings, and disk-spill encryption.

ETL-SQL settings can be configured via `appsettings.json`, environment variables (replace `:` with `__`), or command-line parameters.

---

## Path Protection and Approved Zones

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Security:PathProtectionMode` | string | `Restricted` | Use `Restricted` for directory guardrails, `Defined` to require an approved zone, or `Unrestricted` only for standalone or eligible trusted local execution. Numeric values and unknown names are refused. |
| `Security:ApprovedSafeZones` | array | `[]` | Use absolute, dedicated data directories. Enterprise approved roots limit access and do not grant a local exception. Tenant grants replace host zones. |
| `Security:AdditionalBlockedPaths` | array | `[]` | Administrator-defined paths or path segment names to deny. Rooted entries match by canonical path prefix; relative entries match path segments. |
| `Security:AdditionalBlockedExtensions` | array | `[]` | Extra file extensions to deny, also inside a folder that a script copies, archives, moves or deletes. These only add restrictions and cannot weaken built-in blocked extensions. |

> [!IMPORTANT]
> Never add system directories (`C:\Windows`, `/etc`, `/root`, `.git`, `.ssh`) to `ApprovedSafeZones`. The engine blocks script reads/writes to `.sql`, `.etlsql`, and `.rptsql` files regardless of safe zones — this is the **Script Immutability Guardrail**.

> [!NOTE]
> **Docker and spawned workers (`Jobs:UseProcessSpawning=true`):** Both Docker Compose deployment stacks enable spawned worker processes, and workers enforce deny-all host file access when `Security:ApprovedSafeZones` is unset (`[]`). Operators running scheduled jobs or subscription deliveries that access mounted data files must explicitly configure `Security__ApprovedSafeZones__0` (pointing only to a dedicated data mount, never config, secret, or key-ring directories) or configure tenant-scoped grants.

---

## Host and Environment Variable Access

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Security:AllowedHosts` | array | `["*"]` | Outbound destinations. Omit for the wildcard default. Set `[]` to deny every host. Enterprise restrictions and the infrastructure fence still apply. |
| `Security:AllowedEnvVars` | array | `["TEMP", "USERDOMAIN", ...]` | Environment variables a script can read with `ENV()` or a `${NAME}` placeholder in `CREATE CONNECTION` / `ALTER CONNECTION`. `"*"` allows all. |

---

## Execution Limits

| Key | Type | Default | Ad-Hoc SET Command | Description |
| :--- | :--- | :--- | :--- | :--- |
| `Security:MaxFileOperationsPerScript` | integer | `100` | `SET ALLOW_FILE_OPERATIONS = n` or `SET MAX_FILE_OPERATIONS = n` | Maximum file modifications per script run. |
| `Security:MaxRecursiveNestingDepth` | integer | `5` | `SET ALLOW_RECURSIVE_LAYERS = n` | Maximum nesting depth for script calls and directory traversal. The session setting affects directories only. Increases require approved safe zones for the script and local path. |
| `Security:MaxParallelDegree` | integer | `32` | `SET MAX_PARALLEL_DEGREE = n` | Maximum concurrent threads used in parallel command blocks. |
| `Security:MaxStringResultSize` | integer | `104857600` | `SET MAX_STRING_RESULT_SIZE = n` | Maximum length in bytes for string results (default 100 MB). |
| `Security:MaxSmtpEmailsPerScript` | integer | `100` | `SET MAX_SMTP_EMAILS_PER_SCRIPT = n` | Anti-spam ceiling on emails sent per script run. |
| `Security:RegexMatchTimeoutMs` | integer | `1000` | `SET REGEX_MATCH_TIMEOUT = n` | Maximum milliseconds for a single regex evaluation. |
| `Security:MaxInternalOperations` | integer | `100000` | — | Limit on internal loop execution steps to prevent infinite loops. |

---

## Disk Spill Security

| Key | Type | Default | Ad-Hoc SET Command | Description |
| :--- | :--- | :--- | :--- | :--- |
| `Security:SpillEncryptionEnabled` | boolean | `true` | `SET SPILL_ENCRYPTION ON\|OFF` | Encrypts buffers spilled to local disk during heavy queries. |
| `Security:SpillCompressionEnabled` | boolean | `true` | `SET SPILL_COMPRESSION ON\|OFF` | Compresses spilled buffers to reduce disk usage. |
| `Security:SpillCompressionLevel` | string | `Adaptive` | — | Compression trade-off (`Adaptive`, `Fastest`, `Optimal`, `SmallestSize`); `Adaptive` uses `Fastest` under high CPU or concurrent writer pressure and `Optimal` when disk reserve headroom tightens. |
| `Security:SpillFormat` | string | `Arrow` | — | Serialization format for data spills: `Arrow` or `Json`. |

### Memory Hygiene, Swap Encryption, and Crash-Dump Hardening

ETL-SQL clears pooled columnar batch buffers (`ColumnBatch`), reused row-packing scratch streams (`RowPacker`, capped at 64 KiB retained scratch), packed join/distinct hash-table blobs, and cached spill session keys when those buffers are returned or disposed. Managed `.NET` buffer zeroing reduces window-of-exposure in reused process memory, **not** protection against privileged host administrators, kernel debuggers, unencrypted swap/pagefile writes, or full-memory crash dumps.

On hosts processing sensitive workloads, configure OS-level controls alongside disk spill encryption:

- **Swap / Pagefile Encryption**:
  - **Linux**: Back swap partitions/files with `dm-crypt` using per-boot ephemeral keys, or disable swap (`swapoff -a`) on dedicated worker nodes when container/cgroup memory limits already enforce hard ceilings.
  - **Windows**: Enable OS drive encryption (BitLocker) and enable pagefile encryption (`fsutil behavior set EncryptPagingFile 1` or Group Policy *Clear virtual memory pagefile* on shutdown).
- **Crash-Dump Hardening**:
  - **Linux**: Restrict core dumps (`RLIMIT_CORE=0` / `ulimit -c 0` in the service unit, `Storage=none` in `systemd-coredump`, and `fs.suid_dumpable=0`) and unset `DOTNET_DbgEnableMiniDump` / `COMPlus_DbgEnableMiniDump`.
  - **Windows**: Restrict Windows Error Reporting `LocalDumps` and service account dump permissions so unmanaged or .NET crash dumps are disabled or stored only on ACL-restricted encrypted volumes.

---

## Infrastructure Egress Fence

Independently of `Security:AllowedHosts`, connectors can **never** reach the hosting infrastructure a deployment runs on. The fence is always active — it applies to standalone, unenrolled, Managed Dedicated, and shared multi-tenant hosts alike.

The fence denies four classes of destination:

| Class | Covers |
| :--- | :--- |
| Cloud instance metadata | `169.254.169.254`, `169.254.170.2`, `168.63.129.16`, `100.100.100.200`, `192.0.0.192`, `fd00:ec2::254`, `metadata.google.internal`, `metadata.goog`, `metadata`, `instance-data` |
| Link-local node services | Anything in `169.254.0.0/16` or `fe80::/10` (kubelet, node agents) |
| Container runtime bridge | `host.docker.internal`, `gateway.docker.internal`, `host.containers.internal`, `kubernetes.default[.svc[.cluster.local]]` and related names |
| Cluster service discovery | Any host ending `.svc`, `.cluster.local`, `.svc.cluster.local`, `.pod.cluster.local` |

Obfuscated address forms are normalized before the check. The fence applies at connection creation, on every dynamic REST URL (including redirect targets), and again at socket-connect time. It is port-independent.

> [!NOTE]
> Loopback and RFC 1918 private ranges are **not** fenced — on-premises databases live there and are governed by `Security:AllowedHosts`.

### Egress Fence Exemptions

If you genuinely run a service at a fenced address, list it exactly in `Security:EgressFenceExemptions`. Wildcards are rejected.

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Security:EgressFenceExemptions` | array | `[]` | Exact hosts or addresses exempted from the built-in infrastructure egress fence. Wildcards are rejected. |

### Declaring Internal Ranges

Declare your hosting control plane CIDRs, internal management networks, and other tenants' pod/service CIDRs in `Security:DeniedEgressRanges` (or in authoritative organization policy under `network.deniedEgressRanges`):

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `Security:DeniedEgressRanges` | array | `[]` | CIDR ranges this deployment's workloads may never reach. Cannot be exempted. Local configuration and policy validation reject malformed entries. |

```json
"Security": {
  "DeniedEgressRanges": [ "10.42.0.0/16", "172.20.0.0/14", "fd12:3456::/32" ]
}
```

> [!CAUTION]
> `DeniedEgressRanges` entries have **no** exemption path. A malformed CIDR is rejected by policy validation rather than silently skipped, so a typo cannot quietly remove a control you believe is in place.

---

## Related

- [Configuration Settings Reference](../appsettings-reference.md) — full config hub
- [Engine Configuration](engine-configuration.md) — memory, batching, and query limits
- [Authoritative Organization Policy](../organization-policy.md) — fleet-wide policy enforcement
- [Platform Administration](../README.md)
