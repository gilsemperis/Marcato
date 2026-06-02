# Marcato Workflow Orchestration Library

A .NET 10 workflow engine built on Petri net theory, providing a clean activity-based API for
defining and executing complex workflows with support for sequential, parallel, and conditional
execution patterns — plus durable event sourcing, snapshot-based persistence, and structured
failure handling.

## Features

- **Activity-Based Workflows**: Define workflows using custom activities; Petri net mechanics are an implementation detail
- **Parallel Execution**: Fork/join for concurrent branches; all enabled transitions fire in a single maximal step
- **Conditional Routing**: Decision points with guard-based XOR branching
- **Token Data Flow**: Typed key-value payload carried by tokens through activities
- **Event Sourcing**: Every lifecycle change is appended to a per-instance event log via `IWorkflowEventStore`
- **Snapshot Persistence**: Pluggable `ISnapshotStore` + `ISnapshotPolicy`; combine with event replay for crash recovery
- **Compensation**: Override `Activity.Compensate()` to undo side effects; the engine replays the log in reverse on failure
- **Recovery Scopes**: `RecoveryPoint` wraps a workflow section with rollback-to-savepoint and configurable resume policy
- **Repeat (While Loop)**: Conditional iteration with a guard evaluated before each pass; body executes zero or more times
- **Forward Cancellation**: Reset arcs drain in-flight tokens and route to an alternate path (timeouts, races, external signals)
- **WF-net Semantics**: Based on van der Aalst's workflow-nets theory — structural soundness, single source/sink, strong connectivity

## Quick Start

### 1. Define Activities

Activities are stateless. All per-execution data arrives as parameters, so a single instance
can be shared across concurrent workflow runs.

```csharp
using Marcato.WorkflowNet;
using Marcato.PetriNet;

public class ValidateOrderActivity : Activity
{
    public override async Task<TokenData> Execute(IActivityContext ctx, IToken incoming)
    {
        var orderId = incoming.Data["orderId"];
        Log(ctx, $"Validating order {orderId}");

        var isValid = await ValidateAsync(orderId);

        var result = CopyData(incoming);   // carry existing keys forward
        result.SetValue("isValid", isValid);
        return result;
    }
}

public class ChargeCardActivity : Activity
{
    public override async Task<TokenData> Execute(IActivityContext ctx, IToken incoming)
    {
        var chargeId = await ChargeAsync(incoming.Data["orderId"]);
        var result = CopyData(incoming);
        result.SetValue("chargeId", chargeId);
        return result;
    }

    // Undo the charge if the workflow aborts after this step.
    public override async Task Compensate(IActivityContext ctx, IToken ownOutput, WorkflowError cause)
    {
        var chargeId = ownOutput.Data["chargeId"];
        Log(ctx, $"Reversing charge {chargeId}");
        await RefundAsync(chargeId);
    }
}
```

### 2. Build a Workflow

```csharp
var workflow = new ActivityWorkflowBuilder("order-workflow")
    .Activity(new ValidateOrderActivity())
    .Decision("validation-result", decision => decision
        .Then(ctx => ctx.TryGetValue("isValid", out var v) && (bool)v,
            valid => valid
                .Activity(new ChargeCardActivity())
                .Activity(new ShipOrderActivity()))
        .Else(invalid => invalid
            .Activity(new NotifyRejectedActivity()))
    )
    .Build();
```

### 3. Execute

```csharp
var eventStore = new InMemoryWorkflowEventStore();
var engine = new WorkflowEngine(eventStore: eventStore);

var instance = engine.CreateInstance(workflow, initialData: new Dictionary<string, object>
{
    ["orderId"] = "ORD-12345"
});

await engine.ExecuteToCompletion(instance);

Console.WriteLine($"Status: {instance.Status}");
// Completed | Failed | Compensated | CompensationFailed
```

## Workflow Patterns

### Sequential

```csharp
.Activity(new StepOne())
.Activity(new StepTwo())
.Activity(new StepThree())
```

### Parallel (Fork/Join)

All branches fire concurrently in a single engine step; the join waits for all.

```csharp
.Fork(fork => fork
    .Branch(b => b.Activity(new FetchInventory()))
    .Branch(b => b.Activity(new FetchPricing()))
    .Branch(b => b.Activity(new FetchShipping()))
)
.Activity(new MergeResults())
```

### Conditional (Decision / XOR)

```csharp
.Decision("fraud-check", d => d
    .Then(ctx => (bool)ctx["isSuspicious"],
        branch => branch.Activity(new HoldForReview()))
    .Else(branch => branch.Activity(new ApproveOrder()))
)
```

### Repeat (While Loop)

The guard is evaluated **before** each pass. If the condition is false on entry the body is
skipped entirely (zero iterations). The loop back-edge feeds into the same guard check, so
token data updated inside the body is visible to the next condition evaluation.

```csharp
.Activity(new InitializeCounterActivity(initialValue: 0))
.Repeat("retry-loop", loop => loop
    .While(
        ctx => ctx.TryGetValue("attempts", out var n)
            && (int)n < maxAttempts
            && !ctx.TryGetValue("succeeded", out var ok)
            || !(bool)ok,
        body => body
            .Activity(new AttemptPaymentActivity())
            .Activity(new IncrementAttemptsActivity())
    )
)
.Activity(new NotifyResultActivity())
```

`Repeat` composes freely with `Fork`, `Decision`, and other `Repeat` blocks — loops can be
nested, placed inside decision branches, or run in parallel fork branches.

## Execution Log

Every lifecycle change is appended to a per-instance ordered event log. The log is the
authoritative audit trail and the source of truth for recovery.

Key event types (all extend `WorkflowEvent`):

| Event | When published |
| --- | --- |
| `WorkflowStartedEvent` | Instance created, initial token placed |
| `TransitionStartedEvent` | Just before `Activity.Execute()` is called |
| `TransitionCompletedEvent` | After `Execute()` returns; includes output data |
| `TransitionFailedEvent` | After `Execute()` throws |
| `WorkflowCompletedEvent` | Token reached the sink place |
| `WorkflowFailedEvent` | Unhandled failure with no compensators |
| `CompensationStartedEvent` | Engine begins the backward undo pass |
| `CompensatedEvent` | A single activity's `Compensate()` succeeded |
| `CompensationFailedEvent` | A compensator threw; instance needs intervention |
| `RecoveryPointEnteredEvent` | Engine captured a rollback savepoint |
| `RecoveryPointExitedEvent` | Scope completed cleanly |
| `RecoveryPointRolledBackEvent` | Rolled back and resumed (includes attempt number, backoff) |
| `RecoveryPointEscalatedEvent` | Retry budget exhausted; failure escalated outward |

### Plugging in an event store

Implement `IWorkflowEventStore` and inject it into the engine:

```csharp
public interface IWorkflowEventStore
{
    Task<long> AppendAsync(WorkflowEvent evt, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WorkflowEvent>> LoadAsync(string instanceId,
        long afterSequenceNumber = 0, CancellationToken cancellationToken = default);
}
```

`AppendAsync` returns the assigned sequence number; the engine uses it to track which events a
snapshot covers. A `NullWorkflowEventStore` (the default) discards events; swap in
`InMemoryWorkflowEventStore` for tests, or your own SQL/Kafka implementation for production.

## State Persistence

Snapshots let a long-running workflow survive process restarts without replaying its entire
history.

### How it works

1. After a configurable number of steps the engine calls `ISnapshotStore.SaveAsync()` with the
   current marking, variables, and event sequence number.
2. On restart, load the latest snapshot with `ISnapshotStore.LoadLatestAsync()`, then call
   `WorkflowEngine.RestartFromSnapshot()` to reconstruct the instance.
3. The engine replays only events with `SequenceNumber > snapshot.EventSequenceNumber` to bring
   it fully up to date before resuming.

### Configuring snapshots

```csharp
var engine = new WorkflowEngine(
    eventStore:      new InMemoryWorkflowEventStore(),
    snapshotStore:   new InMemorySnapshotStore(),
    snapshotPolicy:  new EveryNStepsSnapshotPolicy(10)  // snapshot every 10 transitions
);
```

Built-in policies:

| Policy | Behaviour |
| --- | --- |
| `NeverSnapshotPolicy` | No snapshots (default) |
| `AlwaysSnapshotPolicy` | Snapshot after every transition |
| `EveryNStepsSnapshotPolicy(n)` | Snapshot every N transitions |

Implement `ISnapshotPolicy` for custom triggers (e.g. after specific activity types).

### Crash recovery

```csharp
var snapshot = await snapshotStore.LoadLatestAsync(instanceId);
if (snapshot != null)
{
    var recovered = await engine.RestartFromSnapshot(snapshot, workflow);
    await engine.ExecuteToCompletion(recovered);
}
```

A `TransitionStartedEvent` with no matching `TransitionCompletedEvent` identifies the crash
point. Because activities are expected to be idempotent, the engine can safely re-fire that
transition on resume.

## Failure Handling

Marcato separates failure handling into two orthogonal concerns:

| Concern | Direction | Mechanism |
| --- | --- | --- |
| **Compensation** | Backward — undo completed work | `Activity.Compensate()` replayed from the event log |
| **Recovery scopes** | Backward — restore marking to a savepoint | `RecoveryPoint` with entry snapshot + retry policy |
| **Cancellation** | Forward — drain in-flight tokens, route elsewhere | Reset arcs |

### Compensation

Override `Activity.Compensate()` on any activity with external side effects. When an unhandled
failure occurs the engine scans the completed event log in reverse and invokes each overridden
compensator with the output data the activity originally produced.

```csharp
public class SendEmailActivity : Activity
{
    public override async Task<TokenData> Execute(IActivityContext ctx, IToken incoming)
    {
        var msgId = await SendAsync(incoming.Data["recipient"], incoming.Data["body"]);
        var result = CopyData(incoming);
        result.SetValue("messageId", msgId);
        return result;
    }

    public override async Task Compensate(IActivityContext ctx, IToken ownOutput, WorkflowError cause)
    {
        // ownOutput carries the exact token data produced by Execute
        await RecallMessageAsync(ownOutput.Data["messageId"]);
    }
}
```

Terminal statuses after total abort:

- `Compensated` — at least one compensator ran and all succeeded
- `CompensationFailed` — a compensator threw; manual intervention required
- `Failed` — no activity defined a compensator (pre-compensation behaviour; existing workflows unchanged)

### Recovery scopes (`RecoveryPoint`)

A `RecoveryPoint` wraps a **single-entry / single-exit (SESE)** section of the workflow. On
entry the engine captures a marking snapshot. On failure inside the scope it:

1. Compensates completed activities back to the entry snapshot (external undo)
2. Restores the marking from the entry snapshot (internal repair)
3. Resumes from scope entry if the policy allows; otherwise escalates to the enclosing scope (or total abort)

```csharp
var policy = RecoveryPolicy.ExponentialBackoff(maxAttempts: 3, baseDelay: TimeSpan.FromSeconds(1));

var workflow = new ActivityWorkflowBuilder("payment-workflow")
    .Activity(new ValidateOrderActivity())
    .RecoveryPoint("charge-scope", scope => scope
        .Activity(new ReserveInventoryActivity())
        .Activity(new ChargeCardActivity())
        .Activity(new ConfirmOrderActivity()),
        policy)
    .Activity(new NotifyCustomerActivity())
    .Build();
```

If `ChargeCardActivity` fails on the first attempt, the engine rolls back `ReserveInventory` and
`ChargeCard`, restores the marking, waits 1 s, then retries. On the second attempt: 2 s backoff.
On the third: 4 s. After three failures it escalates (total abort).

Built-in policies:

| Factory | Behaviour |
| --- | --- |
| `RecoveryPolicy.EscalateImmediately` | Roll back, then escalate (default) |
| `RecoveryPolicy.Retry(n)` | Retry up to n times with no delay |
| `RecoveryPolicy.FixedDelay(n, delay)` | Retry up to n times, waiting `delay` before each |
| `RecoveryPolicy.ExponentialBackoff(n, base)` | Retry up to n times; delay = base × 2^(attempt−1) |
| `RecoveryPolicy.Retry(n, backoff, isRetryable)` | Custom backoff + predicate to skip retries on permanent errors |

The `isRetryable` predicate receives a `WorkflowError` describing the failure. Return `false` to
escalate immediately even with retries remaining:

```csharp
RecoveryPolicy.Retry(3, isRetryable: err =>
    err.Exception is not PaymentDeclinedException)
```

Recovery scopes are nestable. Escalation propagates outward through the stack until an enclosing
scope with remaining retries absorbs it, or the outermost scope escalates to a total abort.

> **Constraint:** a `RecoveryPoint` must be a sequential cut — its entry point must carry a
> single token with no concurrent siblings active. The builder enforces this at build time.
> This constraint exists because a global snapshot restore would otherwise roll back sibling
> branches that have already committed effects.

### Forward cancellation (reset arcs)

Reset arcs drain in-flight tokens in a region and route forward to an alternate path. Use them
for timeouts, races, and external cancellation signals — situations where restoring a prior
state makes no sense.

```csharp
// MFA poll times out → drain the pending-poll branch, route to "declined"
var net = builder.Build();  // net-level API; see docs/API-Reference.md
```

Reset arcs never gate transition enabling (only the normal trigger arc does), so a
cancellation region is correct-by-construction.

## Project Structure

```text
Marcato/
├── src/
│   ├── Marcato.PetriNet/           # Core Petri net engine (implementation detail)
│   │   ├── Marking.cs                   # All per-instance mutable state (token distribution)
│   │   ├── Arc.cs                       # NormalArc, ResetArc, ReadArc, InhibitorArc
│   │   ├── PetriNet.cs                  # Net definition and structural checks
│   │   └── Transition.cs               # Enabling and firing logic
│   └── Marcato.WorkflowNet/        # Workflow abstractions (public API)
│       ├── Activity.cs                  # Activity base class (Execute + Compensate)
│       ├── ActivityWorkflowBuilder.cs   # Fluent workflow definition API
│       ├── WorkflowEngine.cs            # Execution engine; event sourcing; recovery
│       ├── WorkflowEvents.cs            # All WorkflowEvent subtypes
│       ├── WorkflowInstance.cs          # Runtime instance (marking + variables + status)
│       ├── WorkflowError.cs             # WorkflowError record; ActivityFailureException
│       ├── RecoveryPoint.cs             # RecoveryPoint SESE scope internals
│       ├── RecoveryPolicy.cs            # Resume policy (backoff, isRetryable)
│       ├── RepeatBuilder.cs             # While-loop repeat construct
│       ├── Snapshots.cs                 # ISnapshotStore, ISnapshotPolicy, WorkflowSnapshot
│       └── IWorkflowEventStore.cs       # IWorkflowEventStore + built-in implementations
├── tests/
│   ├── Marcato.PetriNet.Tests/     # 57 tests (Petri net internals)
│   └── Marcato.WorkflowNet.Tests/  # 84 tests (Workflow API)
│       ├── WorkflowEngineTests.cs       # Execution and restart scenarios
│       ├── CompensationTests.cs         # Activity.Compensate + total-abort paths
│       ├── RecoveryPointTests.cs        # RecoveryPoint scopes and RecoveryPolicy
│       ├── RepeatWorkflowBuilderTests.cs # Repeat/while-loop iteration
│       ├── ResetArcTests.cs             # Forward cancellation via reset arcs
│       └── ConcurrencyTests.cs          # Fork/join and maximal concurrent step
├── docs/
│   ├── GettingStarted.md               # Tutorial and examples
│   ├── API-Reference.md                # Complete API documentation
│   ├── ClassDesign.md                  # Architecture and design decisions
│   ├── RecoveryAndCompensation.md      # Recovery, compensation, and cancellation design note
│   └── SEMANTICS.md                    # WF-net theory cross-reference
└── samples/
    └── PaymentRiskAssessment/          # End-to-end example with Fork, Decision, and reset arcs
```

## Build & Test

### Prerequisites

- .NET 10 SDK

### Build

```bash
dotnet build
```

### Run Tests

```bash
dotnet test
```

**141 tests** across two projects:

- Petri net internals (57 tests): marking, arc semantics, enabling/firing, reset arcs
- Workflow API (84 tests): builder patterns, engine execution, compensation, recovery scopes, concurrency

## Documentation

- **[Getting Started](docs/GettingStarted.md)** — Tutorial with examples
- **[API Reference](docs/API-Reference.md)** — Complete API documentation
- **[Recovery and Compensation](docs/RecoveryAndCompensation.md)** — Design note for failure handling
- **[Semantics](SEMANTICS.md)** — WF-net theory and implementation mapping

## Theoretical Foundation

Marcato implements **Workflow-nets (WF-nets)** as defined by W.M.P. van der Aalst:

- "Modelling and analysing workflow using a Petri-net based approach" (1994)
- "The Application of Petri Nets to Workflow Management" (1998)

Key properties:

- **Single source / sink**: one initial place, one final place
- **Strong connectivity**: every node lies on a path from source to sink
- **Maximal concurrent step**: all enabled transitions fire in one atomic step (AND-split semantics)
- **Soundness**: a sound WF-net always completes and never deadlocks

## License

MIT
