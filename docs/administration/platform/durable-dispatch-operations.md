# Durable Dispatch Operations

[« Back to parent](README.md)

Durable dispatch runs **inactive by default** (`Orchestration:DurableDispatch:Enabled = false`). With no audited activation record in the orchestrator store, no dispatch schema is created and existing job execution paths remain unchanged.

## Activation and Transition Sequence

Enabling durable dispatch requires a single audited operator transition from `AS-0` through suspended `AS-1` to suspended `AS-2`:

1. Confirm zero live worker processes exist under the configured run root and that the configured run root and quarantine root are separate, fully qualified, non-linked directories.
2. Run the authority transition (`ColdAuthorityTransitionService.TransitionToAs2Async`), supplying an explicit actor, reason, node authority stores, enrolled security event outbox, and fail-closed live-worker probe.
   - The transition immediately suspends new job starts.
   - Level promotion and suspension commit atomically in the same database transaction so an interruption at any point leaves starts suspended.
   - Before advancing from `AS-1` to `AS-2`, the transition re-verifies every node's activation proof (`dispatch-activation.json`), checks that zero unsettled attempts or open holds remain, confirms no live workers exist, and runs a clean startup audit barrier sweep.
   - The transition always terminates in **suspended `AS-2`**.
3. Open job starts only through the separate audited `OpenJobStartsAsync` action with an explicit actor, reason, and operation ID.

A configuration setting alone never opens the startup barrier or enables job launches.

## Exclusive Ownership and Live-Worker Checks

- At startup, the runtime acquires an exclusive cross-process ownership lease (`AuditRecoveryOwnershipLease`) over both the run root and quarantine root and holds it until shutdown.
- Before launching a cold worker, the launcher durably writes a liveness record under `<runRoot>/.live-workers/<attemptId>.json` containing process ID, start time (plus Linux kernel start ticks and boot ID), host identity, and container identity. If writing fails, the child process is terminated and the launch fails closed.
- Any unreadable, corrupt, missing-identity, foreign-host, foreign-container, or live record under the shared run root blocks startup recovery regardless of recorded node incarnation.
- Do not delete `.live-workers` records or terminate live worker processes automatically during startup; operator intervention is required to inspect and retire unknown processes.

## Post-Crash Audit Import

Audit import after local producer retirement requires concrete evidence that every producer of the attempt has retired (process exit and diagnostics drainage confirmed, or an operator attestation).

After a host crash, the crashed host did not observe worker exit directly, so **audit import waits for an operator attestation**. Local retirement alone does not establish remote effect completeness; unresolved remote effects stay marked unknown and continue to block hold release until reconciled.

## Manual Fencing

When isolating a node or recovering from an ambiguous outage:

1. Suspend dispatch and stop the affected orchestrator service instance.
2. Run the audited fence operation (`ColdCutoverOperatorService.FenceAsync`) with the affected node authority stores, actor, and reason.
3. Inspect the recorded recovery interval (`ReadRecoveryIntervalAsync`) and review open holds and quarantines before releasing any scope.
4. Keep `dispatch-activation.json` outside store backup and restore boundaries; never restore an older activation file over a newer generation.

## Held Completion Deliveries

Completion outbox deliveries durably claim intent in `Uncertain` state before invoking downstream transport. An uncertain or failed delivery is held and **never resent automatically**.

Operators should periodically review held deliveries and settle them explicitly with an actor, reason, and operation ID:

- **List:** `ListHeldDeliveriesAsync` (filter optionally by consumer ID).
- **ConfirmDelivered:** Marks the delivery `Sent` and acknowledges the completion when downstream receipt is independently confirmed.
- **Abandon:** Marks the delivery `Abandoned` and acknowledges the completion without resending when the downstream recipient is retired.
- **ReleaseForRetry:** Removes the held claim so the next delivery pass may attempt one explicit operator-authorized resend.

## Accounting, Timeouts, and Health

- **`EXECUTE TOOL` accounting:** Tool invocations performed inside a hosted worker session are tracked at coarse operation-grant granularity in the durable audit records; verify grant usage alerts alongside job execution metrics.
- **Job timeouts:** Configure job execution timeouts comfortably above observed p99 run times (accounting for cold worker startup, staging, and final audit flush) so normal runs do not hit ambiguous timeout holds unnecessarily.
- **Health snapshot:** Monitor `Enabled`, `StartupBarrierComplete`, `SchemaVersion`, `ActiveWorkers`, `PendingAudits`, `OpenHolds`, `ActiveQuarantines`, and `CapacitySaturated` from the cutover health snapshot. Any non-zero `OpenHolds`, `ActiveQuarantines`, or held completion count warrants operator review.
