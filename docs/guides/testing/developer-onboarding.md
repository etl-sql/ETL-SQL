# Test the first developer session

[Contributor testing guides](README.md)

Use this exercise to see where a new developer needs help. Recruit volunteers unfamiliar with ETL-SQL.
Explain what you record and obtain consent before starting. Let people stop or withdraw their results.
Use a random session ID, synthetic data and a disposable workspace. Keep only the agreed scorecard.
Exclude recordings, prompt text, paths, credentials and customer data.

## Run the exercise

Give participants the task column only. Keep the checks with the facilitator. Start from a clean
[installation](../../administration/platform/installation.md) and record the build, OS, profile and
available tools. Time installation from opening the instructions until the CLI launches.
Time each task separately from reading the prompt through the observable check. Record setup waits
and scheduler waits separately. Agree on a time limit before the session. Mark a timeout or a missing
prerequisite explicitly. Supply a clean starting fixture for the next task if needed.

| Task | Facilitator check |
| --- | --- |
| Check the installation and run your first project. | [Quickstart](../onboarding/QUICKSTART.md) diagnostics pass and the starter returns five users. |
| Find and fix the misspelled column in a supplied orders query. | Prepare a copy of the Quickstart orders query with the projected Region misspelled as Regoin. Verify the restored result against the unchanged copy. |
| Enrich three customers from a CSV and retain unmatched customers. | Use [Academy 001](../../../samples/11_Academy/001_Cross_Source_Join/README.md) inputs. Compare all three rows to expected.csv, including the null region for 103. |
| Save the Quickstart dashboard and open it again. | Reopen the saved report source and rebuild. Check one chart and two cards. A preview alone is incomplete. |
| Schedule a starter script and confirm it ran. | Use an authorized [sandbox scheduler](../../administration/orchestration/job-scheduling.md). Verify one due run in history or a timestamped log with five users and success. Remove the test schedule and confirm no future run. Without a sandbox mark this blocked. |

Record one CSV row per task, including installation. Count rework as retries after a failed attempt.
Use complete, timeout, stopped or blocked for outcome. Record documentation, human hints and agent use
separately. Stop timing on withdrawal and honor requests to discard data.

```csv
session,build,os,profile,task,variant,agent_allowed,outcome,elapsed_seconds,wait_seconds,retries,docs_used,hints,agent_used,check_passed,obstacle_category
```

For assisted comparisons, pair equivalent synthetic feeds with different names and equal row counts,
rules and defects. Alternate which feed and assistance mode come first across participants.
Give both groups the same documentation and require the same output checks. Track the developer's
time reviewing generated work. Keep agent correctness and specification-generation benchmarks separate.
Report completions over attempts, blocked counts by cause, retries, assistance and median active time
(elapsed minus waits) for successful tasks with sample sizes. Separate first attempts from repeats.
Pilot with unfamiliar users before publishing timings. Keep installer and release qualification separate.

## Check the deployment boundary

Consult the [support matrix](../../architecture/standards/deployment-profile-standards.md) for current
evidence. These checks describe what a facilitator needs to observe. A local pass covers only the
local path.

| Profile | Prerequisite and first check | Evidence still needed beyond a workstation |
| --- | --- | --- |
| Solo | Local CLI, writable project and a trusted OS account. Run doctor and the starter. | Check the actual OS scheduler log separately. A starter run says nothing about upgrade recovery. |
| Team | Shared Orchestrator, configured store and authorized user. Publish a reviewed job and inspect one run. | Check identity, policy and authoring on the host. Capture job history and diagnostic status. |
| Enterprise | Shared state, approved identity and multiple scheduler instances. Observe one due execution. | Verify lease ownership, audit and failover on real nodes. Check authoring and recovery evidence separately. |
| Managed Dedicated SaaS | Provision an isolated test environment and tenant identity. Start with a scoped report check only where authorized. | Require dedicated host evidence and tenant audit records. Execution and scheduling remain unsupported in the matrix. |
| Shared SaaS | Require a shared test host and isolated synthetic tenants before attempting a scoped read. | Require shared-host isolation and denial evidence. Report delivery, execution and scheduling lack support. Dedicated results cannot qualify them. |

Follow [promotion guidance](../../administration/platform/deployment-promotion.md) for portable scripts
and definitions. Rebind connections and credentials at the destination. Use the matching
[certification lane](../../administration/platform/deployment-profile-certification.md) for each
transition. Record the build, environment, diagnostics and observed result before claiming coverage.
