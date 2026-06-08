# Cancellation, Suspension, and Abort — Design Note

Status: **Phases 1–2 implemented** — control-plane Suspend + Cancel, and a first cut of `CancelScope`
(modeled cancellation regions). Phase 3 (interrupt-mid-step input restore) and the active-compute /
timeout-triggered region cases are specified here but not yet built.

## The problem this fixes

Before this note, "cancellation" was a single `CancellationToken` threaded through
`ExecuteToCompletion`, and its behaviour was whatever *emerged* from token propagation. That one
gesture was quietly doing the job of four different ideas, and resolving each implicitly:

| Real intent | What you want | What the bare token did |
| --- | --- | --- |
| Pause this run, finish later | checkpoint + resume | threw, left status `Running`, partial marking |
| Abort this case, undo it | compensate + terminate | **skipped** compensation; abandoned mid-step |
| A step overran its budget | fail that step | per-step timeout → treated as a failure (compensates) |
| "If X, drop this region, go to Y" | modeled control flow | unrelated — that is reset arcs |

So the same token sometimes compensated, sometimes didn't, never produced a clean observable
end-state, and — after an AND-split — left orphaned activity tasks and `TransitionStarted`-without
-`Completed` rows that masquerade as a crash point. That is the "ad hoc" feeling.

## The rationalization: name the concepts after the WF-net patterns

Marcato is a WF-net engine, and van der Aalst's workflow-control patterns already define
cancellation precisely — *Cancel Task* (WCP-19), *Cancel Case* (WCP-20), *Cancel Region*
(WCP-25). That is the vocabulary, and it cleanly separates the axes the token smeared together:

- **Scope** — whole instance vs. a region vs. one step.
- **In-flight work** — let it finish (*drain*) vs. interrupt it (cooperative abort).
- **Committed work** — leave as-is vs. compensate.
- **Outcome** — what terminal status, and is it resumable?
- **Trigger** — out-of-band (operator/host) vs. in-workflow (modeled in the net).

We split "cancellation" into **three distinct things**, each with a stated contract.

### 1. `CancelScope` — modeled in the net (Phase 2 ✅, first cut)

A first-class builder construct over the existing **reset arcs**: "when the trigger fires, drain
every token in this region and route to the alternate path." Deterministic, sound-by-construction,
visible in the definition. This is where *business* cancellation belongs (a customer cancels before
fulfilment, a race resolves).

```csharp
.CancelScope("region", cancelMessageType: "cancel-region", correlationKey: "corr",
    body:     b => b.Activity(new ReserveSeat()).MessageActivity(new AwaitPayment(), "paid", "corr"),
    onCancel: c => c.Activity(new ReleaseSeat()))
.Activity(new Confirm())   // continuation past the XOR-join, reached either way
```

**Encoding.** An `enter` AND-split forks the incoming token into the body and a region-`active`
control place. The body builds normally; the places it creates (captured by diffing the net's place
set around the body) are the region interior. A `cancel` `MessageTransition`, gated by the `active`
token, carries a **reset arc to every interior place** — on delivery it consumes `active`, drains all
in-flight region tokens, and routes to `onCancel`. A clean `exit` AND-join consumes `active`, so once
the region finishes the cancel can no longer fire. The normal and cancelled paths XOR-join into one
continuation. The builder captures the interior generically, so a region containing forks/decisions
drains correctly too.

**The trigger-delivery constraint (the load-bearing finding).** The engine only delivers external
events (messages, deadlines) to an instance while it is **parked** — an actively-stepping instance
progresses only through its own transitions. So `CancelScope`'s cancel takes effect while the region
is parked (its body is waiting on a message/timer, or otherwise has no eligible transition), via the
ordinary `engine.Resume` path — which is the common shape for a long-running, cancellable region.
Cancelling a region that is *purely computing and never parks* is the job of the whole-instance
control-plane Cancel (§3), or a future engine change that checks region-cancel triggers at step
boundaries (the same hook the control plane already uses). A **timeout-triggered** region
(`TimedTransition` instead of a message) is the natural next increment and has the same parked-only
delivery characteristic today.

### 2. Suspend — control-plane, resumable (Phase 1 ✅)

`engine.RequestSuspend(instance)` / `engine.SuspendAsync(instance)`.

**Contract:** quiesce to a **step boundary** (the current maximal step finishes — *drain*), snapshot
marking + variables, set status `Suspended`, append `WorkflowSuspendedEvent`, **no compensation**.
A suspended instance is a consistent checkpoint, not a half-torn-down `Running`. It is resumed with
the existing durable path — `RestartFromSnapshot(workflow, snapshot)` then `ExecuteToCompletion` —
so suspension reuses the same machinery message-waits already park with.

### 3. Cancel / Abort — control-plane, terminal (Phase 1 ✅)

`engine.RequestCancellation(instance, reason, compensate)` / `engine.CancelAsync(...)`.

**Contract:** stop scheduling, drain in-flight to the step boundary, then (by default) **run
compensation in reverse over every completed activity that defines a compensator**, end in the
`Cancelled` terminal status, and append `WorkflowCancellationRequestedEvent` →
(`Compensated`/`CompensationFailed` events) → `WorkflowCancelledEvent`. The key unification:

> Cancel is the **failure spine with a friendlier cause.** It reuses the exact compensation walk
> that an unhandled activity failure uses (`CompensateAboveFloorAsync`), but with a `Cancelled`
> error kind, skips recovery-point *retry* entirely (compensate the whole case, floor 0), and ends
> in `Cancelled` — distinct from `Failed`, because cancellation is intentional, not an error.

`compensate: false` is the hard-kill opt-out (terminate without undo). Cancelling an instance that
is already terminal (`Completed`/`Failed`/`Cancelled`/`Compensated`/`CompensationFailed`) is a safe
no-op.

### The `CancellationToken` is demoted to plumbing

The host `CancellationToken` on `ExecuteToCompletion` remains, but only as the **interrupt
mechanism** for an in-flight step (and the carrier for per-step timeouts). It is no longer the
public concept for "cancel this workflow" — that is the three operations above, each with a
documented post-condition. Passing a pre-cancelled token still throws `OperationCanceledException`
(unchanged), which is the right primitive for "stop awaiting right now."

## Mechanics that make it obvious instead of surprising

- **Step-boundary (drain) by default.** Control signals are checked at the top of the
  `ExecuteToCompletion` loop — i.e. *between* maximal steps. A signal raised while a step is in
  flight is honoured only after that step's `Task.WhenAll` settles, so the common case always sees a
  consistent marking. The signal is a `volatile` field on the instance, set synchronously by
  `RequestSuspend`/`RequestCancellation`, so it is safe to raise from another task or from inside an
  activity.
- **Interrupt-mid-step + input restore (Phase 3).** When you *do* need to interrupt a long step
  before its boundary, restore the inputs `TryReserveTransition` consumed for branches that did not
  complete (`ReservedTransition` already carries `InputSlots`). An interrupted branch then simply
  *did not happen* — no orphan token, no fake crash point. Until Phase 3, mid-step interruption
  remains the bare-token behaviour.

## The AND-split scenario, under each mode

Three in-flight branches after an AND-split, then:

- **Suspend** — the branches drain to the step boundary, marking is snapshotted, status `Suspended`.
  Resume tomorrow. No half-marking, no orphans.
- **Cancel** — stop scheduling; drain; compensate the branches that already completed (the charged
  card is refunded); status `Cancelled`.
- **CancelRegion** (Phase 2) — if the split sits in a cancel scope and the trigger fires, the
  region's tokens drain and flow to the alternate path. Deterministic, no exception, part of the
  model.

Three obvious answers instead of one emergent one.

## Surface added in Phase 1

Engine:

```csharp
void RequestSuspend(WorkflowInstance instance);
void RequestCancellation(WorkflowInstance instance, string reason = "", bool compensate = true);
Task<WorkflowInstance> SuspendAsync(WorkflowInstance instance);
Task<WorkflowInstance> CancelAsync(WorkflowInstance instance, string reason = "", bool compensate = true);
```

- `Request*` set a `volatile` signal honoured at the next `ExecuteToCompletion` boundary (drain) —
  use these to act on an instance another task is actively running.
- `SuspendAsync`/`CancelAsync` drive the operation directly on an instance that is **not** currently
  being stepped (idle, parked, or after manual `StepInstance` calls).

Statuses: `Suspended` (resumable checkpoint), `Cancelling` (transient, while compensation runs),
`Cancelled` (terminal). Events: `WorkflowCancellationRequestedEvent`, `WorkflowCancelledEvent`
(reusing `WorkflowSuspendedEvent` for the suspend checkpoint). `WorkflowError` gains a
`WorkflowErrorKind Kind` (`ActivityFailure` | `Cancelled`) so a compensator can adapt its undo to
the cause.

## Phased plan

| Phase | Scope | Status |
| --- | --- | --- |
| 1 | Control-plane Suspend + Cancel; statuses/events; compensation reuse; token demoted | **done** |
| 2 | `CancelScope` builder over reset arcs — message-triggered region, cancelled while parked | **done** (first cut) |
| 2b | Timeout-triggered region; region-cancel trigger checked at step boundaries (active-compute regions) | planned |
| 3 | Interrupt-mid-step with reserved-input restore (no orphan/crash-point artifacts) | planned |

## Open questions

- **Resume ergonomics for Suspend.** Phase 1 resumes via `RestartFromSnapshot` + `ExecuteToCompletion`
  (the durable path). A thin in-memory `Resume(instance)` that flips `Suspended → Running` and
  continues could be added for the non-durable case.
- **Cancelling a parked (`Waiting`) instance.** Works today if the host holds the object; for a
  fully released instance the host must reconstitute it (`RestartFromSnapshot`) before
  `CancelAsync`. A correlation-keyed `CancelAsync(instanceId)` overload is a natural Phase 2 addition.
- **Concurrent control + run.** `RequestCancellation` from another thread during `ExecuteToCompletion`
  is the supported concurrent path (honoured at the boundary). Calling `CancelAsync` *and* running
  the same instance in `ExecuteToCompletion` simultaneously is not supported — pick one driver.
