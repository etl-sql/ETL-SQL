# Orchestrator Management Portal

The **Orchestrator Management Portal** is a browser-based dashboard embedded in the ETL-SQL Portal that gives administrators full visibility and control over scheduled jobs without needing the CLI or a SQLite viewer.

## Prerequisites

The management portal is hosted inside the Portal (`ETL-SQL-Portal`). The Orchestrator Service (`ETL-SQL-Service`) must be running and reachable from the machine that runs the portal. Requests use both a shared API key for service-to-service authentication and a short-lived Portal-signed identity assertion for caller authorization.

## Configuring Service and Caller Authentication

For production, generate two independent secrets: an API key and an identity-signing secret of at least 32 bytes. Configure the same value for each secret on both services. A network-reachable Orchestrator requires caller assertions by default; `RequireFederatedIdentity=false` is a Solo-only escape hatch, described under [Legacy mode](#legacy-mode-solo-only), and must not be used for a shared service.

**On the Orchestrator Service** (`appsettings.json` or environment variable):

```json
{
  "Orchestrator": {
    "ApiKey": "your-shared-api-key",
    "IdentitySigningSecret": "a-distinct-random-secret-at-least-32-bytes",
    "RequireFederatedIdentity": true,
    "ScriptRoot": "/opt/etl/scripts"
  }
}
```

Or via environment variable:
```
Orchestrator__ApiKey=your-shared-api-key
Orchestrator__IdentitySigningSecret=a-distinct-random-secret-at-least-32-bytes
Orchestrator__RequireFederatedIdentity=true
Orchestrator__ScriptRoot=/opt/etl/scripts
```

**On the Portal** — two options:

*Option A — `appsettings.json` / environment variable (applied at startup):*
```json
{
  "Portal": {
    "Orchestrator": {
      "ApiUrl": "http://orchestrator-host:5001",
      "ApiKey": "your-shared-api-key",
      "IdentitySigningSecret": "a-distinct-random-secret-at-least-32-bytes"
    }
  }
}
```
Or:
```
Portal__Orchestrator__ApiUrl=http://orchestrator-host:5001
Portal__Orchestrator__ApiKey=your-shared-api-key
Portal__Orchestrator__IdentitySigningSecret=a-distinct-random-secret-at-least-32-bytes
```

*Option B — Admin UI (applied immediately, no restart needed):*
Log in as Admin, navigate to **Admin → Settings → Orchestrator Connection**, enter the URL and API key, and click **Save**. Settings are written to a `portal-orchestrator.json` sidecar file and take effect on the very next request. UI-saved URL/API-key settings take precedence over environment variables. The identity-signing secret remains host configuration and is never accepted from or returned to the browser.

## Script Root

The portal's **Create Job** modal lets users pick a script file from a browser rather than typing a raw path. The Orchestrator Service exposes the file browser under a configured root directory:

```json
{
  "Orchestrator": {
    "ScriptRoot": "C:\\ETL\\Scripts"
  }
}
```

If `ScriptRoot` is not set it defaults to the Orchestrator's working directory. The file browser only surfaces `.etlsql` files and prevents path traversal outside the root.

## Granting Portal Access

Roles that can access the Orchestrator tab in the portal:

| Role | Access |
| :--- | :--- |
| **Admin** | Full object-authority bypass — Orchestrator tab is always visible |
| **OrchestratorManager** | May create objects and manage objects they own or have been granted; cannot access the Admin panel |
| **OrchestratorViewer** | Read-only visibility into the Orchestrator tab (read job status, run history, DAG dependencies, metrics, watermarks) for granted or public objects without object creation (`CanCreate`) or management rights; cannot access the Admin panel |

Assign the `OrchestratorManager` role to operations staff who need to manage jobs but should not be able to create users or manage reports. Assign `OrchestratorViewer` to users who need observability over jobs and execution metrics without mutation rights. See the [Portal Administrator's Guide](../portal/users.md#orchestrator-manager-role) for role assignment instructions.

### Object ownership and grants

`JOB`, `SCHEDULE`, and `NOTIFICATION` names are shared catalog identities. The principal that creates an object owns it; `CREATE OR ALTER` and `CREATE OR REPLACE` preserve that owner and cannot be used to take over another principal's name. This is enforced in both HTTP endpoints and ETL-SQL statement handlers. Published bundles (`BUNDLE`) use the same owners and rights.

An object with no recorded owner is reachable only by an administrator until an owner is assigned. Editing it does not assign one — ownership decides who may manage the object, so it changes only by an explicit, audited reassignment. Administrators can list unowned objects, assign an owner to one, or assign one to all of them at once, from the Orchestrator tab's **Unowned objects** button or with `etl-sql admin orchestrator unowned | set-owner | adopt`. Reassignment is administrator-only: an owner may manage their own object, so an owner who could hand ownership on could widen access to it without anyone administering it. A user or a service account may own any object. A group may own bundles, but nothing else, because a job runs with the identity of its owner. For a job, give the group the `MANAGE` right instead.

Bundles from versions before v0.25.0 have no owner, so only administrators can publish to them. `etl-sql admin orchestrator adopt --kind BUNDLE --principal-kind GROUP --principal <key>` gives all of them to one group, and `set-owner --kind BUNDLE --object <name>` changes one.

Names are re-usable and identity is not: dropping an object deletes its grants, and an object later created under the same name starts with none.

Owners and administrators can grant `READ`, `EXECUTE`, `OVERRIDE`, or `MANAGE` to a Portal user, group, or service account. `MANAGE` includes all lower permissions; `OVERRIDE` includes execute/read; `EXECUTE` includes read. Variable-overridden triggers require `OVERRIDE`, because an override may widen the job's data scope. Plain triggers and named-checkpoint resumes require `EXECUTE`.

### Permission matrix

What each verb requires, whichever door it comes through. The same decision is made for an ETL-SQL statement and for the HTTP call behind the Portal button, so a row applies to both forms.

**Scope** is the ceiling attached to a **service** token by the issuing Portal — it caps what the token can do and widens nothing. An interactive user carries no scopes; their authority is their roles and grants. A service token with no scopes at all can do nothing. The ladder is `orchestrator.read` → `orchestrator.execute` → `orchestrator.publish` → `orchestrator.admin`, and the column names the lowest rung that reaches the row.

**Audit** names the action recorded in the `CatalogMutation` security event, so the trail can be searched by verb.

| Verb | Object | Permission | Min. service scope | Audit action |
| :--- | :--- | :--- | :--- | :--- |
| `CREATE JOB`/`SCHEDULE`/`NOTIFICATION` — new name | — | Role `Admin` or `OrchestratorManager` | — | `CREATE_*` |
| `CREATE OR ALTER`/`OR REPLACE` — existing name | that object | `MANAGE` | `orchestrator.publish` | `ALTER_*` / `REPLACE_*` |
| `ALTER JOB`, `ALTER SCHEDULE`, `ALTER NOTIFICATION` | that object | `MANAGE` | `orchestrator.publish` | `ALTER_*` |
| `PUBLISH BUNDLE` — new name | — | Role `Admin` or `OrchestratorManager` | `orchestrator.publish` | — |
| `PUBLISH BUNDLE` — existing name | that bundle | the same role and `MANAGE` | `orchestrator.publish` | — |
| `ENABLE`/`DISABLE` job, schedule, or notification | that object | `MANAGE` | `orchestrator.publish` | `ENABLE_*` / `DISABLE_*` |
| `DROP` job, schedule, or notification | that object | `MANAGE` | `orchestrator.publish` | `DROP_*` |
| `ALTER JOB … ADD`/`REMOVE SCHEDULE`\|`NOTIFICATION` | job **and** target | `MANAGE` on the job, `READ` on the target | `orchestrator.publish` | `ATTACH_*` / `DETACH_*` |
| `TRIGGER JOB` — no overrides | job | `EXECUTE` | `orchestrator.execute` | `TRIGGER_JOB` |
| `TRIGGER JOB` — with variable overrides | job | `OVERRIDE` | `orchestrator.execute` | `TRIGGER_JOB` + `MANUAL_TRIGGER_VARIABLE_OVERRIDE` |
| Resume a run from a named checkpoint | job | `EXECUTE` | `orchestrator.execute` | `RESUME_JOB` |
| `KILL JOB` / kill a running job | job | `MANAGE` | `orchestrator.publish` | `KILL_JOB` |
| Dispatch a notification | notification | `EXECUTE` | `orchestrator.execute` | `DISPATCH_NOTIFICATION` |
| List or read objects, run history, data quality | that object | `READ` | `orchestrator.read` | — |
| List, set, or revoke grants | that object | `MANAGE` | `orchestrator.publish` | `ACL_GRANT` / `ACL_REVOKE` |
| Assign an owner, adopt unowned objects, list unowned | — | Role `Admin` | `orchestrator.admin` | `OWNER_SET` |

Two rules cut across every row. **Tenant first** — a caller and an object in different tenants never match, before ownership, roles, or grants are considered; an administrator of one tenant has no authority in another. **Admin bypasses object permissions but not the tenant boundary or the scope ceiling**, so a read-scoped token issued to an administrator's automation is still a read-scoped token.

The audit events are emitted from the HTTP endpoints and the statement handlers alike, and name the acting principal — display name and all — rather than the service that carried the call. See [Security events](../platform/security-events.md) for where they are delivered.

The management API uses `/api/authorization/{kind}/{name}` to list grants and `/api/authorization/{kind}/{name}/{principalKind}/{principalId}` to set or revoke them. Valid kinds are `JOB`, `SCHEDULE`, `NOTIFICATION`, and `BUNDLE`; valid principal kinds are `USER`, `GROUP`, and `SERVICE`. Job history and data-quality APIs filter rows using the same `READ` decision. Ad-hoc run status and cancellation are visible only to that run's submitting principal or an administrator. Kinds, principal kinds, and permissions are named in responses exactly as they are accepted in requests. The Portal proxies the same routes under `/api/orchestrator/authorization/...` for the Access panel and for `etl-sql admin orchestrator show|grant|revoke`, so no operator needs the Orchestrator's signing secret on their machine.

## Refresh tool identity for saved jobs

A federated Orchestrator can refresh tool group membership for an owner-approved scheduled run,
or when the verified owner triggers or resumes a saved job. Create a separate Portal service account in each participating tenant with
only the `orchestrator.tool-identity.read` scope. Use
[`etl-sql admin service-account create`](../../reference/cli/admin-service-account-create.md) to
provision it. Set these Orchestrator settings through the service's secure configuration, replacing
`<tenant>` with the job's tenant ID.

- `Orchestrator:ScheduledToolIdentity:PortalUrl` is the Portal origin. Use HTTPS for a remote Portal.
- `Orchestrator:ScheduledToolIdentity:Tenants:<tenant>:ClientId` is the tenant's service account client ID.
- `Orchestrator:ScheduledToolIdentity:Tenants:<tenant>:ClientSecret` is the corresponding secret.

For unattended execution, the job owner approves the saved inline script using
`PUT /api/orchestrator/jobs/{name}/tool-approval` with the job's current `If-Match` version and
`{"approved":true}`. Send `{"approved":false}` to revoke it. A saved edit or ownership transfer
requires a new approval. Service account owners need `orchestrator.publish` or `orchestrator.admin`
to record approval. The Orchestrator checks approval and current membership on each attempt.
The unattended grant applies to tool calls in the top-level saved script. Calls from nested
scripts or procedures need a separately authenticated run.

## Approve native tools on a restricted Linux host

Use `Governance:Tools:ArtifactRoot` with an ownership-verified local machine catalog.
Set it to an absolute, local, root-owned directory. Use a dedicated non-root worker with
`NoNewPrivileges=true` and no effective, permitted, inheritable, or ambient capabilities.
Configure publisher and worker catalog access through the same protected machine key
(`ETLSQL_MACHINE_KEY_FILE` on Linux) and the catalog's `ServiceIdentity`. Restrict key read access
to the administrator and worker service identity.

1. Review the direct ELF binary and its fixed arguments, allowed data arguments, working directory, and
   dependencies. Use statically linked binaries or ensure that all loader dependencies are protected by
   the host. This approval form supports one regular executable per version directory.
2. As the machine administrator, stage the file in a private root-owned directory on the same
   filesystem as the artifact root. Compare its SHA-256 to the reviewed digest. Publish by renaming
   the staged directory to `<ArtifactRoot>/<alias in lowercase>/<lowercase sha256>/` at a new path.
   Give the worker read and execute access to the executable and directory. For example, use mode
   `0555` for both. Keep the version directory and ancestors under root ownership and deny group
   and other write access.
3. Activate the reviewed version through the catalog. For example, with the approved digest
   already assigned to `digest`:

   ```bash
   etl-sql admin machine tool set --name MaskSales --type EXECUTABLE \
     --option "COMMAND=/srv/etl-sql-artifacts/masksales/$digest/mask-sales" \
     --option "ARTIFACT_SHA256=$digest"
   ```

   Supply any approved `ARGS`, `PARAM_ROLES`, and other tool options in the same update.
   Federated callers still need the appropriate catalog grants.
4. When every native alias is approved, set `Governance:Tools:RequireArtifactApproval` to `true`
   on the host. Orchestrator passes both settings to its CLI workers. This setting gates native
   aliases. Container tool policy continues to apply independently.

Rotate by publishing a new immutable generation and activating it with another `set` command.
Keep previous generations while a worker or checkpoint may still refer to them. To roll back,
activate the retained version with its original options. An invalid activation leaves the current
catalog definition available. Preview confirms the selected catalog definition. The worker verifies
the protected path, executable type and SHA-256 for each actual launch.

A persistent session binds each alias to its first launch contract. After a rotation, use the
original approved version to resume that session. To run the new approval, start a new session
after reconciling effects from the previous run. Create and test recovery procedures before
enabling enforcement for scheduled jobs. The supported restricted-worker profiles are direct ELF
execution and fixed `dash` scripts on Linux.

### Approve a fixed dash script

Stage a reviewed `dash` ELF executable named `dash` and one reviewed `.sh` file in the same
private directory. Use mode `0555` for the executable and `0444` for the script, and keep both
files under root ownership. Use the same publication and retention rules as for direct ELF
tools. Compute the generation name by hashing the lowercase interpreter SHA-256, one line
feed, and the lowercase script SHA-256. The digest input ends with the last hexadecimal digit
of the script hash.

For this example, `interpreter_digest` and `script_digest` hold the reviewed digests. Publish
the directory at `$version_dir` before activating it.

```bash
generation=$(printf '%s\n%s' "$interpreter_digest" "$script_digest" | sha256sum | cut -d ' ' -f 1)
version_dir="/srv/etl-sql-artifacts/masksales/$generation"

etl-sql admin machine tool set --name MaskSales --type EXECUTABLE \
  --option "COMMAND=$version_dir/dash" \
  --option "ARTIFACT_SHA256=$interpreter_digest" \
  --option "SCRIPT_PATH=$version_dir/mask-sales.sh" \
  --option "SCRIPT_SHA256=$script_digest"
```

The runner verifies both files, invokes `dash` noninteractively with the absolute script path
as its first argument, and appends any reviewed `ARGS` as positional script arguments. The
runner clears inherited shell startup variables. Review the script to treat input as data
and to rely only on shell builtins or protected host dependencies at explicit paths.
[Dash invocation reference](https://sources.debian.org/src/dash/0.5.12-13/src/dash.1)

## Configure the restricted Windows native tool profile

The Windows x64 profile verifies direct PE executables. Run the Orchestrator under the dedicated
`NT SERVICE\<service-name>` virtual account assigned to that service. Configure the service to
retain only `SeChangeNotifyPrivilege`. The worker refuses LocalSystem, administrator tokens,
interactive tokens, and a token that does not match the configured account. The Windows MSI
default uses LocalSystem. The restricted service skips the initial setup of the shared installer
secrets. Provision its Orchestrator API key separately in a configuration source readable by that
service and writable only by an administrator. For example, use a service-specific
`appsettings.<environment>.json` beside the installed executable, set `DOTNET_ENVIRONMENT` for the
service, and give the file read access only to the service, Administrators, and LocalSystem.
Provision the Orchestrator identity-signing secret in the same way when using federated mode.
Keep the shared installer secrets private.

Configure the same local machine catalog and fixed NTFS artifact root for the elevated publisher
and the Orchestrator. The Orchestrator passes these settings to its process workers.

```json
{
  "Governance": {
    "Tools": {
      "Provider": "LOCAL",
      "LocalRoot": "C:\\ETL-SQL\\tools",
      "ArtifactRoot": "C:\\ETL-SQL\\artifacts",
      "OwnershipMode": "MachineAdministrator",
      "ServiceIdentity": "NT SERVICE\\ETL-SQL-Orchestrator",
      "ValidateOwnership": true,
      "RequireArtifactApproval": true
    }
  }
}
```

1. Use local NTFS directories owned by Administrators or LocalSystem. Give the service account
   read and execute access to the catalog and version store. It must be able to read the ACLs
   on their ancestors. Put writable job state, logs, and scratch outside both protected roots.
   Set `Logging:AppLog:Directory` to a directory the service can write. The restricted service keeps
   its child-process ledger there for orphan recovery after a restart.
2. Review the x64 executable, arguments, and loader dependencies. Stage one `.exe` under
   `<ArtifactRoot>\<lowercase alias>\<lowercase sha256>\` and compare its SHA-256 with the
   reviewed digest. Keep the version directory immutable. It also serves as the working directory.
3. From an elevated shell, activate the reviewed executable using
   `etl-sql admin machine tool set --name <alias> --type EXECUTABLE` with
   `--option "COMMAND=<absolute executable path>"` and `--option "ARTIFACT_SHA256=<reviewed digest>"`.
   Federated callers still need a tool use grant.
4. Rotate by publishing a new version directory and activating its reviewed digest. Roll back by
   activating a retained version. The worker checks its token and effective access before
   launch. It verifies the opened executable and holds that handle through process start.

The proof for the Windows virtual service token and NTFS checks is recorded in the
[native artifact approval decision](../../architecture/decisions/external-tool-use-and-artifact-approval.md#windows-service-qualification-procedure).

## Legacy mode (Solo only)

`Orchestrator:RequireFederatedIdentity=false` runs the service in **legacy mode**: requests are authenticated by the shared API key and nothing else. There are no principals, so there are no grants and no ownership decisions — the API key is a root key over every job, schedule, and notification on the host. This is supported for a **Solo** deployment: one person, one box, no Portal. Team and above require a Portal, because the Portal is where principals, groups, and audit live.

The setting is usually not set at all. When it is absent, the service infers it: a non-loopback listener requires caller assertions and a loopback listener does not. That guess is wrong in one common case — a shared Orchestrator behind a reverse proxy binds loopback and so looks exactly like a laptop.

### Which mode am I in?

Two places answer, without guessing from the configuration:

- **The startup log** names the mode on every start. If the deployment does not look Solo — a non-loopback listener, a configured identity-signing secret, a configured tenant, or requests arriving with `X-Forwarded-For`/`Forwarded` — the line is a warning that names the specific contradiction and the way out.
- **`GET /health`** reports `authorizationMode` (`federated` or `legacy`), `requiresCallerIdentity`, and `legacyModeOnSharedDeployment`. The endpoint is unauthenticated, so it names the mode and no more; the evidence behind the warning stays in the log.

### What legacy mode refuses

The entire per-object authorization surface — `/api/authorization/...` for grants, ownership, unowned objects, and adoption — answers `409 Conflict` while the service is in legacy mode, in the UI, the CLI, and direct API calls alike. A grant written there would name a principal that exists nowhere and restrict a caller that already passes every check, while looking exactly like access control. Everything else — creating, editing, running, killing, and inspecting jobs — works normally.

### Promoting a Solo host to a team

Legacy mode is reversible, and the objects the host already has do not carry an owner. Take them in this order:

1. Stand up a Portal and pair it — same `ApiKey` and same `IdentitySigningSecret` on both services (see [Configuring Service and Caller Authentication](#configuring-service-and-caller-authentication)).
2. Set `Orchestrator:RequireFederatedIdentity=true` on the Orchestrator and restart it. Confirm `GET /health` reports `federated`.
3. Everything created before this point has no owner, so it is administrator-only until one is assigned. Assign one to all of it at once:

   ```powershell
   etl-sql admin orchestrator unowned --portal-url https://portal.example.com
   etl-sql admin orchestrator adopt --portal-url https://portal.example.com --principal-kind USER --principal <stable-key>
   ```

   The Orchestrator tab's **Unowned objects** button does the same thing from the browser. Adoption is audited per object, not per batch, so "who became accountable for this, and when" is answerable afterwards.
4. Grant the rest of the team what they need with `etl-sql admin orchestrator grant`, or from the job detail panel's **Access** tab.

`etl-sql admin promotion preflight --to-profile Team` reports finding **DP009** for orchestrator objects that still have no owner, so a Solo → Team promotion catches step 3 before cutover rather than after — see [Deployment promotion](../platform/deployment-promotion.md).

## Dashboard Features

Navigate to the Orchestrator tab in the portal after logging in with an eligible role.

**Stats bar** — five chips that auto-refresh every 10 seconds: service status (Online/Offline badge), Active Jobs, Queued, Completed Today, Failed Today.

**24-hour Gantt chart** — a timeline from 00:00 to 23:59 showing each job as a horizontal bar at its scheduled firing time, sized by historical average duration. Blue bars are enabled jobs; grey bars are disabled. Click any bar to open the job detail panel.

**Jobs table** — all jobs including disabled ones (disabled rows are visually dimmed). Columns: Name, Owner, Schedule, Status, Last Run, Next Run, Actions. The owner is the principal that created the job; a job with no recorded owner is reachable only by an administrator until an owner is assigned. Actions per row:

| Action | What it does |
| :--- | :--- |
| **Run** | Triggers an immediate out-of-schedule execution |
| **Enable / Disable** | Toggles `IsEnabled` — the job stays in the database and remains visible when disabled |
| **Kill** | Cancels a currently-running execution (requires the job to have a `RUNNING` history entry) |
| **Delete** | Permanently removes the job and all its history (equivalent to `DROP JOB`) |

**Job detail panel** — slides in from the right when you click a job or Gantt bar. Shows:
- Schedule definition and next fire time
- Script content as of the last save (read-only, monospace)
- Duration trend sparkline (last 30 runs)
- History table: last 20 executions with Status, Start Time, Duration, Rows Processed, Peak RAM, CPU Time, and any error message
- **Access** — the job's owner and its grants, with add and revoke, plus owner reassignment for administrators. Grants are read from the Orchestrator on every open and never cached. Listing them requires `MANAGE` on the job, so a job you can reach but not administer shows the refusal rather than an empty table. Principals are named by their stable key rather than a username, because a name can be reassigned and a grant that followed one would move with it.

**Create Job modal** — opens via the **New Job** button. Fields:
- Job name
- Script — dropdown of files from the Orchestrator's script root, with a manual path fallback
- Schedule: Every N `SECONDS / MINUTES / HOURS / DAYS`, optional `AT HH:MM` for day-level jobs
- Max Retries and Retry Delay
- Hash Policy (`Warn`, `Block`, or `Off`)

> [!NOTE]
> Jobs created through the portal store the selected script target in the Orchestrator catalog. If the `.etlsql` file on disk is edited later, update the job through the portal or with `ALTER JOB <name> SET TARGET = '...'` / `CREATE OR REPLACE JOB <name> FOR SCRIPT '...'`.

## Operations Triage and Run Evidence

Scheduled Jobs and job details show a catalog owner name when the recorded user key matches
the pipeline owner. Otherwise the recorded principal remains visible.

Use **Refresh** to update the jobs, open run history, Triage, schedules, notifications and fleet.
A later successful run marks the affected job **Recovered** in Triage. An incident shows
**Recovered** once every affected job has succeeded since its last failure in that incident.
Earlier failures stay visible during the selected lookback period.

The job **Change Log** shows audit times in your local time zone. It treats stored timestamps without an offset as UTC when calculating elapsed time. Admins see the current username for matching user IDs when the account is available. Other viewers see the recorded actor ID.

The Orchestrator tab groups recent failed runs by normalized error signature and separately calls out
running work and enabled jobs whose scheduled occurrence passed without being claimed. Expanding an
incident shows its individual runs. When linter warnings precede a fatal, execution or syntax error,
the error determines the incident title and grouping. Open **Evidence** to read the warnings and error
together under **Output / Error**. The same panel combines three durable sources in one
view:

- **Script integrity** — the runtime script hash and whether it matched the registered hash.
- **Quality failures** — normalized target, column, rule, action, owner, and failure count. Failed
  sample values are not stored or displayed.
- **Statement timeline** — normalized statement text, duration, rows, queue/lock wait, spill volume,
  and the statement that failed. SQL literals are normalized before persistence.

An empty rail means that evidence was not retained for that run; it does not assert that no statement
ran or no rule was evaluated. Loading and read failures are shown explicitly. Run evidence uses the
same `OrchestratorAccess` policy as the triage board and remains readable from the shared history store
when the Orchestrator service itself is offline.

Use **Run** (or **Run now** on a missed occurrence) to open the one-run execution form. Optional
variable overrides use the same names and value text as CLI `--var`; the script should declare each
input with a scheduled-run default. Overrides apply to that execution and its retries only—the saved
job and its schedule are unchanged. The Portal and Orchestrator audit the override count and variable
names, but never the values. Up to 32 overrides are accepted, with a 4,096-character limit per value.
If the same job is already running, the trigger returns `409 Conflict`; retry after that execution
finishes so the requested override set cannot be silently coalesced or discarded.

### Resume from a named checkpoint

Run history and Run Inspection offer **Cancel Run** only for active running or queued runs. A failed run without a saved checkpoint explains why Resume is unavailable. Triage and Output / Error display successive syntax errors on separate lines.

Run history shows **Resume · `<label>`** only for a failed or cancelled run whose persistent session
reached an author-declared top-level label. Selecting it restores that run's opaque session state and
queues the current saved script with its session id and `--resume`. The same contract is honored by
in-process execution, one-shot child processes, warm runners, and custom argument templates.

Resume is opt-in at script-authoring time: enable persistence with `SET PERSIST ON` and place a
top-level label at a boundary that is safe to replay. Existing runs cannot become resumable
retroactively. A disabled action states whether the run has no named checkpoint or has a terminal
status that does not permit recovery; a `409 Conflict` after selection means the checkpoint expired,
the current script no longer contains the label, or the same job is already running. If the script has
changed since the failed run, the resumed run stops with `PREFLIGHT_PIN_MISMATCH`; trigger a new run.

The engine resumes only at the last completed named label. It does not accept a statement number or
instruction offset: variables, `#temp` tables, connection state, and transactions make an arbitrary
mid-script jump unsafe. Work following the label can run again, so external writes after a checkpoint
must be idempotent or duplicate-safe. Resume is audited at both the Portal and Orchestrator security
event boundaries without exposing the opaque session handle.

## Service Control

When the Orchestrator is **online**, administrators see a **Stop** button next to the Online chip.

- **Stop** — asks for confirmation, then sends `POST /management/stop` to the Orchestrator, which calls `IHostApplicationLifetime.StopApplication()`. If the Orchestrator is registered as a Windows Service or systemd unit, the OS supervisor restarts it automatically, so Stop is also how the service is restarted. The page reports the stop only after the Orchestrator accepts it, and its status chip follows the service as it goes offline and returns.

Stopping the scheduler halts every job on that host, so it takes an administrator at both layers: the Portal route requires the `Admin` role, and an Orchestrator that requires federated identity refuses a caller who is not an administrator. An Orchestrator in legacy mode has no caller identities; there the API key alone authorizes the request.

When the Orchestrator is **offline**, the portal displays a banner: *"Orchestrator is offline."* The portal cannot start a stopped Orchestrator — start it on its own host, through the Windows service manager or `systemctl`. This is why **Stop** is safe to offer and starting is not: a stopped service that the OS supervises comes back by itself, whereas starting one from a browser would mean the Portal holding service-control rights on another machine.

## Metrics and Scraping

The Orchestrator Service exposes three unauthenticated operations endpoints:

| Endpoint | Format | Purpose |
| :--- | :--- | :--- |
| `GET /health/ready` | JSON | Readiness probe for load balancers: 200 when the job store answers a read within 3 s, otherwise 503 (`job-store-unavailable`). Point HA load-balancer checks here so a node without its database leaves rotation. |
| `GET /health` | JSON | Liveness probe for supervisors and restart policies; stays 200 while the database is down. Also reports `authorizationMode` (`federated` or `legacy`), `requiresCallerIdentity`, and `legacyModeOnSharedDeployment` — see [Legacy mode](#legacy-mode-solo-only). |
| `GET /metrics` | JSON | Existing Portal/UI metrics payload with active jobs, queued jobs, maximum jobs, available slots, and active child processes. |
| `GET /metrics/prometheus` | Prometheus text | Scrape-friendly gauges for the same non-secret scheduler and process counts. |

`/metrics/prometheus` emits stable low-cardinality labels: `environment`, `node`, and
`component="orchestrator"`. It does not emit job names, script paths, script text, parameters,
connection metadata, credentials, or error details. Expose it only on a trusted management network or
behind your standard monitoring ingress controls.
In addition to live active/queued/max/available-slot gauges, the endpoint exports one-hour completed
job count, failed/interrupted count, average execution duration, rows processed, peak memory, CPU time,
and latest local-node host headroom samples for memory, CPU, state-disk free bytes, and spill-disk
free bytes when host metrics are available. Portal and Orchestrator Prometheus endpoints also export
component-labeled runtime gauges for process working set, private memory, managed heap bytes, and GC
collection counts, plus database-reachable gauges for the backing state store used to compose each
scrape.

These labels follow the shared `ETL_SQL.Core.Observability.ObservabilityConventions` contract used by
Portal metrics and traces. Prometheus labels drop the `etlsql.` prefix and replace dots with
underscores.

The built-in observability emits `System.Diagnostics` spans and metrics only. ETL-SQL does not install
or start an OpenTelemetry exporter or collector by default; attach your own listener/exporter in the
host when central telemetry is required. Trace-only expensive context, such as in-process script hashes
and policy hashes, is computed only when a trace listener is active.

Ad-hoc jobs submitted through `POST /jobs` also emit `System.Diagnostics.ActivitySource` spans from
`ETL-SQL.Orchestrator.Service` and `System.Diagnostics.Metrics` instruments from the same-named
meter. The `orchestrator.job` span carries job id, request correlation id, environment, node,
component, workload kind, execution mode, status, rows, peak memory, and CPU time for trace
correlation. Metrics cover completed job count, duration, rows processed, peak memory, and CPU time
with low-cardinality tags only: environment, node, component, workload kind, execution mode, and status.
Scheduled and manually triggered persisted jobs emit the same pattern from `ETL-SQL.Orchestrator`:
the `orchestrator.scheduled_job` span carries the durable history id as `etlsql.job.id`, script
hash, attempt number, status, rows, peak memory, and CPU time, while metrics keep job id and script
hash out of labels and include environment, node, component, workload kind, execution mode, and status.
Scheduled-job metrics also record queue-wait milliseconds and attempt-number histograms using those
same bounded labels.
Enterprise policy refresh attempts emit spans from `ETL-SQL.Orchestrator.Policy` and metrics from the
same-named meter. The `orchestrator.policy_refresh` span carries terminal status plus policy version
and policy hash when a refresh succeeds; metrics report refresh count and duration with only
environment, node, component, workload kind, and status labels.
In-process ETL-SQL engine executions emit spans from `ETL-SQL.Engine` and metrics from the same-named
meter. The `engine.execution` span carries script hash, optional job id, inherited request correlation
id when a parent ETL-SQL span has one, rows, peak memory, CPU time, spill bytes, and spill-read bytes;
the metrics report execution count, duration, rows, memory, CPU, spill writes, and spill reads with
environment, node, component, execution mode, workload kind, and status labels only.
Registered connectors emit spans from `ETL-SQL.Connectors` and metrics from the same-named meter for
version, catalog, and data-source creation operations. Connector telemetry uses connector type,
operation, status, environment, node, and component labels only; it intentionally omits connection
strings, hosts, table names, SQL text, paths, and credentials.
Dataset registry operations emit spans from `ETL-SQL.Datasets` and metrics from the same-named meter
for register, lookup, list, authorization, refresh-job registration, audit, delete, and path-build
operations. Dataset ids are trace-only; metrics use operation, status, environment, node, and component
labels and omit dataset names, caller permission strings, paths, and credentials.
Portal admin background services emit spans from `ETL-SQL.BackgroundServices` and metrics from the
same-named meter for native failure-digest, backup-report, and capacity-report runs. These metrics
use stable service name, operation, workload kind, status, environment, node, and component labels;
they do not include notification recipients, SMTP aliases, message bodies, run details, paths, or
error text.
The Portal orchestrator poller uses the same background-service meter/source for each poll cycle,
with statuses for degraded, idle, success, and failure. Poller labels intentionally omit
Orchestrator database paths, job names, subscription ids, report script paths, and error text.
Operational metrics digest sends also use `ETL-SQL.BackgroundServices`, with sent, skipped, and
failed statuses. Digest telemetry omits recipients, SMTP aliases, alert text, metric snapshot
content, message bodies, and delivery errors from labels.
Refresh-token maintenance emits purge-cycle spans and metrics from `ETL-SQL.BackgroundServices`.
The span carries the deleted-row count, while metrics keep only service name, operation, status,
workload kind, environment, node, and component labels and never include token hashes or usernames.
Audit-retention purges follow the same pattern: deleted-row counts are trace-only, and labels omit
audit actions, resource ids, details, actor names, and any retained or purged audit payload text.
Audit outbox transport drain and prune cycles emit background-service spans/metrics with delivered,
failed, empty, saturated, and success statuses as applicable. Row counts are trace-only; metric
labels omit event ids, audit actions, resource ids, payload JSON, bearer tokens, endpoints, and
transport error text.
Node heartbeat renewals emit background-service spans/metrics from `ETL-SQL.BackgroundServices`
with the host role as component and `node-heartbeat` as service name. Labels omit node ids,
machine names, heartbeat metadata JSON, capacity values, and lease-loss reasons.
Portal snapshot startup migration emits background-service spans/metrics with success, skipped,
cancelled, or failure status. Migrated snapshot counts are trace-only; labels omit manifest paths,
snapshot artifact keys, report names, and manifest payload values.
Portal startup validators for JWT secrets, dataset at-rest keys, OIDC configuration, and session-cache
lifecycle emit background-service spans/metrics with bounded service/operation/status labels only.
Secret values, validation messages, script paths, report ids, user ids, and session keys are omitted.
The Orchestrator host start/stop wrapper emits the same background-service span/metric contract with
component, service, operation, and status labels only; scheduler configuration and database paths are
not exported as labels.

Every Orchestrator HTTP response includes `X-Correlation-ID`, matching ASP.NET Core's request trace
identifier. Request logs are scoped with that correlation id and the active trace id so API calls,
job logs, and external monitoring traces can be joined during incident review.

## Differences from `DROP JOB`

| Action | Effect |
| :--- | :--- |
| **Disable** (portal) | Sets `IsEnabled = 0`. Job stays in the database; history is preserved; the job is still visible in the portal greyed-out. Re-enable at any time. |
| **Delete** (portal) | Equivalent to `DROP JOB` — permanently removes the job definition and all history. Cannot be undone. |

Use **Disable** when you want to pause a recurring job temporarily. Use **Delete** only when you are retiring a job permanently.

---

*For the scheduling internals, see [Orchestrator Architecture](../../architecture/orchestrator.md).*
*For the full `CREATE JOB` syntax and all scheduling options, see [Job Scheduling](../../reference/orchestrator-jobs/schedule.md).*  
*For complete function and connector references, see [Standard Library](../../reference/functions/README.md) and [Data Connectors](../../reference/connectors/README.md).*
