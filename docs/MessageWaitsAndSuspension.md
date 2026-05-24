# Message Waits, Suspension, and Resumption — Design Note

Status: **Phase 1 implemented** (57 PetriNet + 95 WorkflowNet tests green). This note pins down the semantics of a workflow instance that
**parks** on an external-message wait — persisting itself and releasing its in-memory object — and
is later **reconstituted and resumed** when a correlated message arrives (e.g. a customer's reply
email lands in an inbound handler).

The motivating case: a `SendEmail` step fires, then the workflow must wait — possibly for days —
for the recipient to reply. Polling in a held-open `Execute` ties up a thread and does not survive
a process restart. The durable answer is to **suspend** the instance at the wait and reconstitute
it on demand. The persistence machinery this relies on already exists (event log, snapshots,
`RestartFromSnapshot`); the missing piece is the suspend/resume control flow and a correlation
lookup.

## 1. The model: a wait is a token resting on a place

The wait is **not** an activity that blocks or terminates itself. In Petri-net terms a running
activity *is* a transition firing — it has already consumed its input token and will produce an
output token. Suspending inside such an activity checkpoints a torn seam.

Instead, the wait is the **gap between two transitions**: the workflow's token rests on a place
whose only outgoing transition is a `MessageTransition` (created today by the builder's
`MessageActivity(activity, messageType, correlationKey)` — see
[ActivityWorkflowBuilder.cs](../src/VibeWorkflow.WorkflowNet/ActivityWorkflowBuilder.cs#L113)).
That transition is *structurally enabled* (its input token is present) but **not eligible to fire**
until a correlated message is delivered. With no eligible transition to fire and the instance not
complete, the engine **parks**: it snapshots, registers a correlation, sets status `Waiting`, and
stops. The in-memory `WorkflowInstance` can then be discarded.

```text
... SendEmail ──▶ (await-reply place) ──[MessageTransition: EmailReply]──▶ (next) ──▶ ProcessReply ...
                       ▲ token rests here while Waiting
```

This is the same seam the existing `MessageTransition` type was introduced for; today the engine
fires it like any automatic transition (it does not consult `MessageType`/`CorrelationKey`). This
design makes the type's metadata load-bearing.

## 2. Eligibility vs. enabling — the one engine concept this adds

Today `StepInstance`
([WorkflowEngine.cs](../src/VibeWorkflow.WorkflowNet/WorkflowEngine.cs#L131)) treats every enabled
transition as fireable, and "no enabled transitions and not complete" as a **deadlock** → `Failed`.

We split firing eligibility from Petri-net enabling:

- **Enabling** (`Transition.IsEnabled`, token-based) — *unchanged*.
- **Auto-fire eligibility** — a transition the engine may fire on its own. A `MessageTransition` is
  **never auto-fire eligible**; it fires only when handed a matching message through `Resume`.

Rather than type-querying concrete kinds, the engine dispatches through a capability interface
**`ITriggeredTransition`** (`CanAutoFire` / `AugmentInputData` / `AwaitedMessage`). A transition that
does not implement it gets the default behaviour (fire-when-enabled, no extra input, not a wait).
`MessageTransition` implements it. **Both the orchestration transition kinds (`Message`/`Manual`/
`Timed`/`SubWorkflow`) and this capability live in the `WorkflowNet` layer, not the formal PetriNet
core** — the core keeps only the abstract `Transition` and `AutomaticTransition`.

`StepInstance` partitions the enabled set by asking each transition `CanAutoFire`:

1. **Eligible** (`CanAutoFire` true — every non-triggered kind, plus a delivered message-wait) →
   reserve and fire concurrently, as today.
2. **Waits** (`CanAutoFire` false — an enabled `MessageTransition` with no delivered message) →
   candidates to park on.

Decision after partitioning (replacing the current "no enabled → deadlock" branch):

| Eligible | Waits | Outcome |
| --- | --- | --- |
| ≥ 1 | any | Fire the eligible ones (current behaviour). Waits keep waiting. |
| 0 | ≥ 1 | **Park** (§3). Status → `Waiting`. Not a deadlock. |
| 0 | 0 | Genuine deadlock → `Failed` (current behaviour). |

`ManualTransition` (human task) is the same pattern with a different trigger source and is **out of
scope** for this note; the design should leave room for it to reuse the same machinery.

## 3. Park: persist and release

When `StepInstance` decides to park, for **each** enabled `MessageTransition` it does the following
(more than one can be waiting at once — see §9 on forks), then sets status `Waiting` and returns
`false` so `ExecuteToCompletion` stops:

1. **Read the correlation value.** `MessageTransition.CorrelationKey` names a *token-data field*.
   The engine reads `token.Data[CorrelationKey]` from the token on the transition's input place
   (the SESE wait has exactly one). Example: `CorrelationKey = "emailThreadId"`, value
   `"ORD-2026-001"`.
2. **Snapshot.** `SnapshotHelper.Capture(instance, instance.LastEventSequence)` →
   `ISnapshotStore.SaveAsync`. The snapshot captures the parked token(s) and variables. The wait
   itself is *not* stored as a token — only the resting control token is. (Snapshotting on park is
   unconditional, independent of `ISnapshotPolicy`, because the in-memory object is about to be
   released.)
3. **Register the correlation.** `ICorrelationStore.RegisterAsync(messageType, correlationValue,
   instanceId)` (§5) so an inbound message can find this instance.
4. **Append `WorkflowSuspendedEvent`** `{ WaitingTransitionId, MessageType, CorrelationValue,
   Deadline? }` to the log.

The instance is now fully described by (latest snapshot + event log + correlation registration) in
durable stores. The host can drop the object.

> **Ordering is load-bearing.** Snapshot and correlation registration must be durable *before* the
> instance is considered parked and before any outbound side effect is acknowledged, or a fast
> reply can arrive with nothing to resume (§7).

## 4. Resume: reconstitute and fire

`engine.Resume(messageType, correlationValue, IReadOnlyDictionary<string,object> payload)` is the
entry point an inbound handler (mail webhook, queue consumer) calls:

1. **Resolve.** `ICorrelationStore.ResolveAsync(messageType, correlationValue)` → `instanceId`.
   None → no-op (idempotent; a duplicate or stale delivery). Serialize per instance id (§7).
2. **Reconstitute.** Load the latest snapshot + replay events after
   `snapshot.EventSequenceNumber`. `RestartFromSnapshot(workflow, snapshot)`
   ([WorkflowEngine.cs](../src/VibeWorkflow.WorkflowNet/WorkflowEngine.cs#L530)) already rebuilds a
   `Pending` instance with the parked marking. (The workflow *definition* is supplied by the host,
   keyed by `snapshot.WorkflowName` — see open questions.)
3. **Guard (idempotency / race).** Confirm the reconstituted instance still has a token on the input
   place of a `MessageTransition` whose `MessageType == messageType` and whose token's
   `CorrelationKey` field `== correlationValue`. If not (already resumed, or timed out and moved
   on), `ResolveAsync` is stale → remove the registration and no-op.
4. **Fire exactly that transition.** Reuse `TryReserveTransition`
   ([WorkflowEngine.cs](../src/VibeWorkflow.WorkflowNet/WorkflowEngine.cs#L272)) to consume the
   parked token, **merge `payload` into the reserved input token data**
   (`ReservedTransition.MergedInputData`), then `ExecuteReservedTransitionAsync`. The transition's
   activity (e.g. `OnEmailReplyActivity`) runs with the reply fields visible on its incoming token,
   emitting the normal `TransitionStarted`/`TransitionCompleted` events and producing the output
   token on the next place.
5. **Consume the registration.** `ICorrelationStore.RemoveAsync(messageType, correlationValue)`.
   Append `WorkflowResumedEvent { MessageType, CorrelationValue }`.
6. **Continue.** Status → `Running`; call `ExecuteToCompletion`. The instance either runs to the
   sink, fails, or **re-parks** on another wait (e.g. a sibling fork branch still waiting — its
   correlation stays registered and a fresh snapshot is taken).

The engine never auto-fires a `MessageTransition`; `Resume` hand-fires exactly the matched one. This
keeps the auto-fire path (§2) and the resume path cleanly separated.

## 5. Correlation: field → value → instance

Three distinct things, easy to conflate:

| Term | What it is | Example |
| --- | --- | --- |
| `MessageTransition.CorrelationKey` | the **name of the token-data field** holding this instance's correlation value | `"emailThreadId"` |
| correlation **value** | the actual id stored under that field | `"ORD-2026-001"` or `<abc123@provider>` |
| correlation **index** | `(messageType, value) → instanceId`, kept in `ICorrelationStore` | — |

How the value comes back on a reply is the author's choice (not the engine's):

- **Embed-your-own (no real index needed):** mint the value as the instance id and make the reply
  carry it — plus-addressing `replies+ORD-2026-001@host` or a subject token. The inbound handler
  decodes the instance id directly; the index is effectively identity.
- **Provider-assigned (index required):** the provider returns an opaque `Message-ID` on send; a
  proper reply echoes it in `In-Reply-To`. The value is unpredictable, so the registration
  `(value → instanceId)` is what makes resume possible.

Either way the engine only ever reads `token.Data[CorrelationKey]`; the choice lives in how the
author populates that field and how the inbound handler extracts it before calling `Resume`.

New store interface, mirroring `IWorkflowEventStore` / `ISnapshotStore`:

```csharp
public interface ICorrelationStore
{
    Task RegisterAsync(string messageType, string correlationValue, string instanceId, CancellationToken ct = default);
    Task<string?> ResolveAsync(string messageType, string correlationValue, CancellationToken ct = default);
    Task RemoveAsync(string messageType, string correlationValue, CancellationToken ct = default);
}
```

Ships with `InMemoryCorrelationStore` (tests / single process) and `NullCorrelationStore` (default;
makes `Resume` a no-op). **For real durability all three stores — event, snapshot, correlation —
must be durable;** the in-memory ones lose parked instances on process exit.

## 6. Timeouts and deadlines (Phase 2)

A parked instance can wait forever, so a wait usually needs a deadline. This is the **forward
cancellation** direction the recovery design reserves for reset arcs — restoring a snapshot makes no
sense for "the reply never came." The mechanism is a **race between a message wait and a timed
wait** sharing one input place:

```text
                 ┌─[MessageTransition: EmailReply]──▶ (replied) ──▶ ProcessReply ─┐
(await-reply) ───┤                                                                 ├─▶ (joined) ...
                 └─[TimedTransition: deadline]──────▶ (timedout) ──▶ Escalate ─────┘
```

The engine's reservation gate already resolves the XOR conflict: whichever transition fires first
consumes the shared token; the loser finds the place empty. `Resume` fires the `MessageTransition`;
the deadline fires the `TimedTransition`. A late reply after a timeout hits the §4 guard (instance
no longer waiting on that correlation) → no-op.

The engine has **no internal scheduler**, and adding one is out of scope. The deadline is recorded
on the `WorkflowSuspendedEvent` (`Deadline`) and an **external scheduler** (host cron / delay queue)
calls `engine.ExpireWait(instanceId, messageType, correlationValue)` at that time. `ExpireWait`
reconstitutes like `Resume` but fires the `TimedTransition` path instead (or, if the instance is no
longer waiting, no-ops). Modeling the timeout branch in the net (rather than as an engine status)
keeps it analyzable and lets the author decide what "timed out" does — escalate, decline, retry the
send, etc.

`TimedTransition` is honored by the engine no more than `MessageTransition` is today; Phase 2 wires
both: a `TimedTransition` is auto-fire-eligible **only** when its delay has elapsed relative to the
park time, which in practice means it fires on the `ExpireWait`-triggered step.

## 7. Idempotency, races, concurrency — the sharp edges

- **Duplicate delivery.** The same reply delivered twice: the first `Resume` consumes the
  registration and advances the instance; the second `ResolveAsync` finds no registration (or an
  instance no longer waiting) → no-op. The §4 guard is the backstop.
- **Reply before park is durable.** `SendEmail` completes, then the *next* step parks. A reply that
  races into that window finds no registration. Mitigations, in order of preference: (a) the inbound
  handler retries `Resume` with backoff (replies are rarely sub-second); (b) `ICorrelationStore`
  buffers an unmatched message briefly and the park step checks the buffer after registering.
  Phase 1 specifies (a) and documents the window; (b) is optional hardening.
- **Concurrent resumes of one instance.** Two messages for two waits on the same instance arriving
  at once would reconstitute two live objects with conflicting writes. **`Resume`/`ExpireWait` must
  serialize per instance id** (an async lock keyed by id, or optimistic concurrency on the
  snapshot/event stores). Specify the lock for Phase 1; optimistic concurrency is the multi-process
  upgrade.
- **Re-park grows the log.** Each resume appends `Resumed` + the fired transition's events and may
  append a fresh `Suspended` + snapshot. Like the recovery bracket, the log grows per message; the
  latest snapshot is always the resume point.

## 8. Interaction with recovery points and forks

- **A message-wait inside a `RecoveryPoint`.** If the resumed activity (`ProcessReply`) throws, the
  existing `RunRecoveryAsync` applies normally. If the scope rolls back to an entry *before* the
  wait, the snapshot restore wipes the parked token and the wait re-arms on the retry — so the
  rollback must **deregister** any correlation registered above the compensation floor, or the
  re-arm idempotently overwrites it. Specify deregistration on rollback.
- **A message-wait inside a `Fork` branch.** Parking is **whole-instance**: the engine parks only
  when *no* eligible transition remains, so all concurrently-fireable sibling work has already
  drained to its own resting place. Two branches each waiting on a message register **two**
  correlations; a reply to one resumes the instance, fires that branch, and (finding the other still
  waiting) re-parks. The instance is `Waiting` while any token rests before a message transition and
  nothing is eligible. No sequential-cut constraint is needed (unlike `RecoveryPoint`), because a
  whole-instance snapshot of a quiesced marking is always consistent.

## 9. Concrete changes (for implementation)

1. **`WorkflowInstanceStatus`** — add `Waiting`
   ([WorkflowInstance.cs](../src/VibeWorkflow.WorkflowNet/WorkflowInstance.cs#L141)). It is a *stop*
   state for `ExecuteToCompletion` (loop already gates on `Pending|Running`); `Resume` flips it back
   to `Running`.
2. **Transition kinds + capability** — the orchestration transition kinds (`Message`/`Manual`/
   `Timed`/`SubWorkflow`) and the `ITriggeredTransition` capability (`CanAutoFire` /
   `AugmentInputData` / `AwaitedMessage`) + `ITransitionFiringContext` + `CorrelatedWait` live in
   `WorkflowNet` ([WorkflowTransitions.cs](../src/VibeWorkflow.WorkflowNet/WorkflowTransitions.cs)).
   The PetriNet core keeps only abstract `Transition` and `AutomaticTransition`.
3. **`StepInstance`** — partition enabled transitions by `CanAutoFire` (§2); add the park branch
   (§3) where the deadlock check is today
   ([WorkflowEngine.cs](../src/VibeWorkflow.WorkflowNet/WorkflowEngine.cs#L131)). The engine dispatches
   through `ITriggeredTransition` via small private adapters (`CanAutoFire` / `AugmentInputData` /
   `AwaitedMessage`) — the single capability test per concern, with no concrete-type checks.
4. **`WorkflowEngine`** — inject `ICorrelationStore`; add `Resume(...)` and (Phase 2)
   `ExpireWait(...)`; `FindWaitingTransition` locates the waiting transition for a `(messageType,
   correlationValue)` via `AwaitedMessage`; reuse `TryReserveTransition` /
   `ExecuteReservedTransitionAsync` with the delivered payload staged as a pending message.
5. **`ICorrelationStore`** + `InMemoryCorrelationStore` + `NullCorrelationStore` — new file,
   mirroring `IWorkflowEventStore.cs`.
6. **Events** — `WorkflowSuspendedEvent`, `WorkflowResumedEvent`, and (Phase 2) `WaitTimedOutEvent`
   in [WorkflowEvents.cs](../src/VibeWorkflow.WorkflowNet/WorkflowEvents.cs).
7. **Builder** (Phase 3) — a `ReceiveOrTimeout(messageType, correlationKey, onMessage, timeout,
   onTimeout)` sugar that wires the §6 race; keep `MessageActivity` as the no-timeout form. The
   coding model should confirm `MessageActivity`'s current linear wiring is reused.
8. **`TimedTransition` honoring** (Phase 2) — implement `ITriggeredTransition` so it is
   auto-fire-eligible only once its delay has elapsed.
9. **Tests** — park→resume happy path; duplicate/stale delivery no-op; deadlock still `Failed`;
   resume after full reconstitution from a fresh engine instance (durability); multi-wait fork;
   (Phase 2) timeout race.
10. **Sample** — extend `samples/OrderFulfillment` with a "wait for shipping-confirmation reply"
    step, including an inbound-handler stand-in that calls `Resume`.
11. **README** — add suspension/resumption to the failure/feature sections once shipped.

## 10. Events and status vocabulary

New events (append-only):

- `WorkflowSuspendedEvent { WaitingTransitionId, MessageType, CorrelationValue, Deadline? }`
- `WorkflowResumedEvent { MessageType, CorrelationValue }`
- `WaitTimedOutEvent { WaitingTransitionId, MessageType, CorrelationValue }` (Phase 2)

New status: `Waiting` — parked on at least one message wait, no eligible transition. Distinct from
`Completed` (token reached sink), `Failed` (true deadlock or unhandled failure), and `Cancelled`.

## 11. Phasing

1. ✅ **Core suspend/resume (no timeout).** `Waiting` status; eligibility partition + park in
   `StepInstance`; `ICorrelationStore` (+ in-memory/null); `engine.Resume`; suspended/resumed
   events; per-instance resume serialization. 11 tests in `MessageWaitTests.cs`.
2. **Deadlines.** `WorkflowSuspendedEvent.Deadline`; `engine.ExpireWait`; the message/timed race
   (§6); `TimedTransition` honoring; `WaitTimedOutEvent`.
3. **Ergonomics.** `ReceiveOrTimeout` builder sugar; the OrderFulfillment sample; README updates.
   `ManualTransition` (human task) can fold onto the same machinery as a follow-on.

## 12. Open questions

- **Definition lookup on resume.** `RestartFromSnapshot` needs the `WorkflowNet` definition, but a
  reconstituting process has only `snapshot.WorkflowName`. Phase 1 assumes the host keeps a
  `name → WorkflowNet` registry (definitions are code, not data). Is an explicit
  `IWorkflowDefinitionRegistry` worth introducing, or is a host-supplied lookup enough?
- **Early-message buffering.** Is the §7 "reply before park" window tolerable with handler retry, or
  does the correlation store need a short-lived unmatched-message buffer in Phase 1?
- **Multi-process resume.** Phase 1 serializes resume with an in-process lock. The multi-node story
  (optimistic concurrency on the stores, or a per-instance leased lock) is deferred — note it before
  any distributed deployment.
- **Cancelling a wait without a message or timeout.** An external "abandon this instance" signal
  (BPMN message/cancel boundary) — likely a thin variant of `ExpireWait` routing to a cancel path;
  out of scope until needed.
