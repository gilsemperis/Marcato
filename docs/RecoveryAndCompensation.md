# Error Recovery, Compensation, and Cancellation — Design Note

Status: **Phases 1–3 implemented** (see §9); Phase 4 still design. The recovery scope construct
is named **`RecoveryPoint`**; this note pins down the *semantics*.

Phase 1 shipped: `Activity.Compensate()` + `WorkflowError`, the engine total-abort path,
the `CompensationStarted/Compensated/CompensationFailed` events, and the snapshot
`EventSequenceNumber` wiring (`AppendAsync` now returns the assigned sequence number, tracked on
the instance as `LastEventSequence`).

Phase 2 shipped: `RestoreMarking` (in-place marking repair, factored out of `RestartFromSnapshot`);
the `RecoveryPoint` SESE construct (`RecoveryPoint("id", scope => …, maxRetries)`) with entry-snapshot
capture and a per-instance recovery-point stack; the build-time sequential-cut check; and the
unified recovery driver (`RunRecoveryAsync`) that rolls back to the innermost anchor, resumes if
the scope's retry budget allows, or escalates outward — degenerating to the Phase 1 total abort
when no scope is active. The total-abort path is now the "no anchor" branch of that one driver.

`maxRetries` defaults to **0** (roll back, then escalate immediately — the literal "Phase 2 =
rollback + escalate"). `maxRetries > 0` exercises the resume machinery.

Phase 3 shipped: the bare `maxRetries` count is now backed by a first-class **`RecoveryPolicy`**
passed to `RecoveryPoint`. A policy carries the attempt budget, a **per-attempt backoff** (the
engine waits the computed delay before re-arming forward firing), and an **`isRetryable`
predicate** that classifies a failure — a non-retryable (permanent) failure escalates immediately
even with attempts remaining. Factories: `RecoveryPolicy.EscalateImmediately` (the default),
`Retry(n, backoff?, isRetryable?)`, `FixedDelay(n, delay)`, `ExponentialBackoff(n, baseDelay)`.
The `int maxRetries` overload still works and maps to `Retry(n)`. **Route-to-alternate-exit is
deliberately not a policy** — see the open question; it would reintroduce the rejected inline
`.OnError(…)` failure path.

Terminal status of a total abort depends on whether real compensation was possible —
`Compensated` is a positive claim that the system rolled itself back, so it is only used when at
least one completed activity actually defines a compensator:

- some completed activity has a compensator → run the rollback → `Compensated`
  (or `CompensationFailed` if a compensator throws);
- **no** completed activity has a compensator → nothing to undo, the failure stands → `Failed`
  (the pre-Phase-1 behaviour). This keeps every existing non-compensating workflow unchanged.

## 1. The decomposition

Handling a failure in a workflow net is really **two orthogonal concerns**, along **two
directions**. Separating them is what makes the design tractable.

| Concern | What it restores | Mechanism | In the net? |
|---|---|---|---|
| **Internal repair** | the marking (tokens) | snapshot restore | no (engine) |
| **External undo** | side effects (charges, emails) | `Compensate()` replay from the log | no (engine) |

| Direction | Meaning | Owned by |
|---|---|---|
| **Backward** (recovery) | return to a known earlier state | snapshots + compensation |
| **Forward** (cancellation) | abandon in-flight work, proceed to a different path | reset arcs |

The two concerns are independent in *mechanism* but must share **scope**, or you get a torn
state (an effect undone while its token lingers, or vice-versa). A **`RecoveryPoint`** is the
seam that forces their scopes to coincide.

## 2. External undo: `Compensate()` on `Activity`

Co-locate the undo with the do. Add a no-op-by-default method to `Activity`:

```csharp
public abstract class Activity
{
    public abstract Task<TokenData> Execute(IActivityContext ctx, IToken incoming);

    // No-op default — pure / read-only / routing activities have nothing to undo.
    public virtual Task Compensate(IActivityContext ctx, IToken ownOutput, WorkflowError cause)
        => Task.CompletedTask;
}
```

The **event log is the compensation log.** On failure, compensate by replaying the log:

> For each `TransitionCompletedEvent` in scope, **newest sequence-number first**, invoke that
> transition's activity's `Compensate()` with its recorded `OutputData`.

- **Concurrency:** there is no total order across parallel branches; reverse *sequence-number*
  order is a valid linearization of the causal happens-before. Concurrent siblings compensate
  in whichever order they completed — which is fine because they were independent.
- **XOR branches:** only the branch that actually ran has completed events, so only it
  compensates. Falls out automatically.
- `Compensate()` runs on a quiesced step (see §5) and reads only the log, so it is independent
  of the live marking.

## 3. Internal repair: snapshot, don't reset-net

To repair the marking on recovery, **snapshot the marking at recovery-scope entry and restore
it on failure** — rather than draining the interior with a reset sub-net.

Why snapshots over a reset net for *recovery*:

- Reuses machinery that already exists and is tested: `WorkflowSnapshot`, `CaptureSnapshot`,
  `RestartFromSnapshot`, `ISnapshotStore`.
- A restore is a **wholesale replace**, so it handles *interior concurrency for free* — any
  fork/branches inside the scope are wiped without enumerating their places. A reset net would
  have to compute the interior place set and wire an arc to each.
- It **subsumes the recovery marker.** `WorkflowSnapshot.EventSequenceNumber` already records
  the log position the snapshot covers, so one entry-snapshot is *both* the compensation bound
  (replay back to that sequence number) **and** the marking-repair source.
- Uniformity: external undo is necessarily out-of-net; making internal repair out-of-net too
  means the net models the forward process and the **engine owns recovery entirely** — no
  hybrid where half the repair is in-net (reset arcs) and half is out.

Trade-off accepted: recovery paths are no longer in the net, so they are not covered by WF-net
soundness analysis or visible in `ToYaml()`. Recovery-to-savepoint is mechanical enough that
this is an acceptable loss.

### 3.1 The scope caveat: snapshot is global, reset net is scoped

A `WorkflowSnapshot` captures the **entire** marking. Restoring it is correct **only if nothing
outside the scope changed between entry and failure** — i.e., the scope is not running
concurrently with other live work. If a recovery scope were nested inside one arm of a `Fork`
while a sibling arm advanced and committed effects, a restore would roll the sibling back too.

**Resolution for v1:** require a recovery scope to be a **sequential cut** — at its entry the
only live token is the one entering it. Enforce with a build-time check. This also forbids a
semantically murky construct ("roll back to the savepoint" while a parallel sibling already
shipped), so the constraint is a feature.

If rollback-inside-concurrency is ever needed, upgrade to a **scoped snapshot** (capture/restore
only the interior places). Note that for a single-entry/single-exit (SESE) scope an interior
entry-snapshot is just "one token at the entry place" — i.e., it converges to what a reset net
would reconstruct, expressed as recorded state instead of arcs.

## 4. The `RecoveryPoint` construct

A `RecoveryPoint` wraps a **single-entry / single-exit (SESE)** fragment of the net. SESE is what
makes the two scopes coextensive (no completed effect can escape before the scope completes) and
what makes recovery points **nestable**. (Same notion as a BPMN subprocess boundary.) The name
emphasizes the artifact the design hinges on: the entry checkpoint you roll back **to**.

On entry the engine captures a snapshot and pushes a recovery point onto a per-instance stack.
On clean exit it pops it. The recovery points form a bracket structure over the log:

```text
RecoveryPointEntered(scopeId, snapshot)   ... work ...   RecoveryPointExited(scopeId)
```

The **innermost unmatched `RecoveryPointEntered` is the active recovery anchor.** Escalation =
pop one level.

## 5. Recovery algorithm

```
on unhandled activity failure:
  quiesce            -- await the in-flight Task.WhenAll step so the marking/log are stable
  find anchor        -- innermost unmatched RecoveryPointEntered
  if no anchor:
      # total abort
      if no completed activity defines a compensator:
          status = Failed ; stop          -- nothing to undo; the failure stands
      compensate the WHOLE log (reverse) ; status = Compensated ; stop
  else:
      # rollback to savepoint
      compensate the log back to anchor.snapshot.EventSequenceNumber  (external undo)
      RestoreMarking(instance, anchor.snapshot)                       (internal repair)
      if retry budget remains (budget lives in the recovery point, NOT the snapshot):
          decrement budget ; resume from recovery-point entry
      else:
          escalate to the enclosing recovery point (or total abort if none)
```

**Ordering is load-bearing:** compensate *before* restoring the marking, and don't re-arm
forward firing until the external world is consistent — otherwise a retry races un-undone
effects.

## 6. Reset arcs are retained — for cancellation only

Reset arcs and snapshots are **opposite directions**, not two ways to do the same thing:

- **Snapshots = backward.** Return to a recorded earlier state. Owns *error recovery*.
- **Reset arcs = forward.** Drain in-flight tokens in a region and proceed to a *new* path that
  has no past equivalent. Owns *cancellation*.

Cancellation cases a snapshot **cannot** express (there is no prior state to restore to):

- **Timeout / deadline** — MFA poll times out → drain the pending-poll tokens, route forward to
  *decline* (the existing PaymentRiskAssessment pattern). Restoring a snapshot would instead undo
  the MFA challenge and retry — wrong.
- **Race / discriminator** — first of N parallel branches wins; drain the losers and proceed.
- **Milestone / region cancel** — an external signal aborts a subprocess and moves on.

Modeling these without reset arcs would mean either draining tokens imperatively in the engine
(a reset arc by another name, but out of the net) or enumerating "which tokens might be in
flight" with inhibitor plumbing (reintroducing the state explosion the engine avoids). So reset
arcs keep their place as the **in-net cancellation-region primitive** — their purpose simply
narrows from "anything failure-related" to "forward cancellation," which is sharper and fully
analyzable.

Note the reset-arc enabling rule we rely on: a cancel transition has a normal trigger arc (the
cancellation signal) **plus** reset arcs (the drains), and the engine fires it only when the
trigger is present — reset arcs never gate enabling. This makes a cancellation region
correct-by-construction.

## 7. Events and status vocabulary

New events (append-only; the forward history is never rewritten):

- `RecoveryPointEnteredEvent { ScopeId, EntrySequence }` (+ associated entry snapshot)
- `RecoveryPointExitedEvent { ScopeId }`
- `CompensationStartedEvent`, `CompensatedEvent { ActivityId }`, `CompensationFailedEvent`

Status (distinct from `Failed`):

- `Compensated` — clean total abort. Only used when at least one completed activity actually
  defined a compensator; with no compensators there is nothing to undo and the status is `Failed`.
- back to `Running` — rolled back to a scope and resumed (Phase 2 reuses `Running` rather than
  adding a distinct `Recovered` status; the `RecoveryPointRolledBackEvent` records the resume).
- `CompensationFailed` — a compensator threw and could not be retried; needs intervention.

A retry produces a *new* `RecoveryPointEntered/Exited` bracket, so the log grows on each attempt
— the bracket-matching still works.

## 8. Gotchas

- **Retry budget must NOT live in snapshotted state.** A snapshot restores `Variables` and the
  marking; if the retry count lived there it would reset every rollback → infinite loop. It
  lives in the engine-side recovery frame.
- **`RestoreMarking(instance, snapshot)` is a new engine method.** Today `RestartFromSnapshot`
  builds a *new* instance; in-process rollback must reset the *current* instance. Factor the
  marking-reconstruction out of `RestartFromSnapshot` so it can target a live instance.
- **Snapshot restore reverts `Variables` too.** Correct for a true savepoint, but be aware any
  variable meant to survive the rollback (other than the retry budget, already excluded) would
  be reverted.
- **Compensator idempotency.** Same requirement as restart, but it bites harder: a compensator
  may run after a partial forward effect. Compensators must be safe to run on partially-applied
  state, and a thrown compensator escalates to `CompensationFailed`.
- **Quiesce before unwinding.** A failure can surface from `Task.WhenAll` while sibling tasks in
  the same step are still running. Await the whole step before compensating, or you unwind a
  moving target. Siblings that *succeeded* in that step are in the log and get compensated
  normally.

## 9. Phasing

1. ✅ `Compensate()` on `Activity` + `WorkflowError`; engine total-abort path (compensate whole
   log, status `Compensated`). No scopes yet. — *smallest useful increment.*
2. ✅ `RestoreMarking`; `RecoveryPoint` construct with entry snapshot + recovery-point stack;
   sequential-cut build check; rollback-to-anchor + escalate. The total-abort path folded into a
   single `RunRecoveryAsync` driver (total abort = the "no anchor" branch); staged compensation
   undoes each effect at most once (tracked per instance) so escalation never double-compensates.
   A minimal `maxRetries` knob (default 0) gates resume so the path is testable.
3. ✅ Retry budget / resume **policy** on the `RecoveryPoint` via `RecoveryPolicy`: attempt budget,
   per-attempt backoff (fixed/exponential), and an `isRetryable` predicate (transient → resume,
   permanent → escalate). `escalate-immediately` is the default. **Route-to-alternate-exit is
   excluded by design** — it reintroduces the rejected inline `.OnError(…)` failure path; forward
   routing on a non-error condition stays with reset-arc cancellation.
4. (Only if needed) scoped snapshots for rollback-inside-concurrency.

Reset-arc cancellation is **independent of all of the above** and already exists; this note does
not change it beyond narrowing its documented purpose.

## Open questions

- **Fluent shape of `RecoveryPoint`.** Name is settled; the body shape is
  `RecoveryPoint("id", scope => scope.Activity(...)...)`, reusing the `BranchBuilder` pattern so
  any sequential/Fork/Decision content nests inside. The rejected `.Body(...).OnError(...)` split
  is *not* used — the failure path is implicit (compensate + rollback), not authored inline.
- **Resume policy expressiveness** — *resolved (Phase 3).* `RecoveryPolicy` supports
  escalate-immediately (default), retry-N, retry-N-with-backoff (fixed/exponential), and a
  retryable-failure predicate. **Route-to-alternate-exit was excluded**: it reintroduces the
  rejected inline `.Body(…).OnError(…)` failure path. The same forward-routing need on a non-error
  condition (timeout/race) is already served by reset-arc cancellation, which is in the net and
  analyzable; an error-driven alternate exit, if ever wanted, would be a separate explicit
  construct rather than a resume policy.
- **Compensation of the failed activity itself** — by definition it did not `Complete`, so it is
  not in the compensation set; partial effects are the activity's own responsibility (its
  `Execute` should be transactional or self-cleaning).
