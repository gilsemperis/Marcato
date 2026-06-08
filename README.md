# Marcato Workflow Orchestration Library

A .NET workflow engine built on Petri net theory, providing a clean activity-based API for
defining and executing complex, long-running workflows — with support for sequential, parallel,
conditional, and looping execution, durable event sourcing, snapshot-based persistence, message
waits, and structured failure handling.

Workflows can be authored three ways against the same engine: the **C# fluent builder**,
hand-editable **YAML runbooks** loaded at runtime, or a **PowerShell DSL**.

## Features

- **Activity-Based Workflows**: Define workflows using custom activities; Petri net mechanics are an implementation detail
- **Parallel Execution**: Fork/join for concurrent branches; all enabled transitions fire in a single maximal step
- **Conditional Routing**: Decision points with guard-based XOR branching (first-match-wins)
- **Repeat (While Loop)**: Conditional iteration with a guard evaluated before each pass; body executes zero or more times
- **Sub-Workflows**: Run a whole workflow as a single step via `.SubWorkflow()`; nest to any depth
- **Message Waits**: `ReceiveOrTimeout` parks an instance for a correlated reply or a deadline — whichever arrives first
- **Token Data Flow**: Typed key-value payload carried by tokens through activities
- **Event Sourcing**: Every lifecycle change is appended to a per-instance event log via `IWorkflowEventLog`
- **Snapshot Persistence**: Pluggable `ISnapshotStore` + `ISnapshotPolicy`; combine with event replay for crash recovery
- **Compensation**: Override `Activity.Compensate()` to undo side effects; the engine replays the log in reverse on failure
- **Recovery Scopes**: `RecoveryPoint` wraps a workflow section with rollback-to-savepoint and configurable resume policy
- **Cancellation & Suspension**: Control-plane `CancelAsync` (drain + compensate → `Cancelled`) and `SuspendAsync` (resumable checkpoint); `CancelScope` for modeled in-net cancellation regions; plus a cooperative `CancellationToken` and per-step execution timeouts
- **Forward Cancellation**: Reset arcs drain in-flight tokens and route to an alternate path (timeouts, races, external signals)
- **YAML Authoring**: Load hand-editable runbooks at runtime through an allow-listed `ActivityRegistry` + sandboxed guard compiler
- **PowerShell Hosting**: Run steps as PowerShell scriptblocks on a runspace pool; author flows with the `Invoke-Workflow` DSL
- **Durable Adapters**: Postgres-backed event store + snapshots, and a Kafka message bridge for cross-service steps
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
var eventLog = new InMemoryWorkflowEventLog();
var engine = new WorkflowEngine(eventLog: eventLog);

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

### Sub-Workflow Composition

Run a fully independent workflow as a single step. The parent token's data is passed in as the
child's initial data, and the child's final token data flows back to the parent:

```csharp
var fraudCheck = new ActivityWorkflowBuilder("fraud-check")
    .Activity(new RunFraudModel())
    .Activity(new ApplyThresholds())
    .Build();

var order = new ActivityWorkflowBuilder("order-processing")
    .Activity(new ValidateOrder())
    .SubWorkflow(fraudCheck, engine)   // or: .Activity(new SubWorkflowActivity(fraudCheck, engine))
    .Activity(new FinalizeOrder())
    .Build();
```

Sub-workflows nest to any depth. If a child fails, the failure propagates and the parent
transitions to `Failed`.

### Message Wait (Receive / Timeout)

`ReceiveOrTimeout` parks the instance until a correlated message arrives **or** a deadline
elapses — a race modelled as an XOR split/join. The reply branch runs on the message; the
timeout branch runs if the deadline wins. Both rejoin and execution continues.

```csharp
.Activity(new PublishManagerReviewRequest())
.ReceiveOrTimeout(
    messageType: "manager-decision",
    correlationKey: "expenseId",          // token-data field holding this instance's correlation value
    onReply: reply => reply.Activity(new ApplyManagerDecision()),
    timeout: TimeSpan.FromHours(48),
    onTimeout: late => late.Activity(new EscalateToVp()))
.Activity(new PublishOutcome())
```

When parked, the instance is snapshotted and forgotten until woken. A host delivers the reply via
`engine.Resume(workflow, messageType, correlationValue, payload)`, and a scheduler fires the
deadline via `engine.ExpireWait(workflow, instanceId, transitionId)`. See
[docs/MessageWaitsAndSuspension.md](docs/MessageWaitsAndSuspension.md) and the ExpenseFlow sample.

## Authoring Options

The same engine runs workflows authored three ways — pick the on-ramp that fits the author.

### C# fluent builder (`ActivityWorkflowBuilder`)

The default, shown throughout this README: maximum type-safety and IDE support, for app
developers. Methods: `.Activity()` (with an optional per-step `TimeSpan` timeout overload),
`.Fork()`, `.Decision()`, `.Repeat()`, `.RecoveryPoint()`, `.SubWorkflow()`, `.ReceiveOrTimeout()`,
`.ManualActivity()`, `.MessageActivity()`, `.TimedActivity()`.

### YAML runbooks (`Marcato.WorkflowNet.Serialization`)

Define a workflow in a hand-editable file and load it at runtime — change a flow with no
recompile. The loader only instantiates activities the host pre-registered (an allow-list), so a
serialized definition (untrusted input) can never name an arbitrary type.

```csharp
var registry = new ActivityRegistry()
    .Register<LogActivity>()        // keyed under the class name
    .Register<AssignActivity>()
    .Register<NotifyActivity>();

var workflow = new WorkflowDefinitionLoader(registry).Load(yaml);
```

```yaml
name: ticket-triage
steps:
  - activity: LogActivity
    with: { message: "Ticket received" }
  - decision: route
    branches:
      - when: '(string)data["tier"] == "gold"'
        do:
          - activity: AssignActivity
            with: { queue: premium }
    else:
      do:
        - activity: AssignActivity
          with: { queue: standard }
```

Each step's `with:` block is surfaced to the activity as `IActivityContext.Config`; `when:` guards
are C# expressions compiled by a sandboxed guard compiler. See the YamlAuthoring sample.

### PowerShell DSL (`Marcato.WorkflowNet.PowerShell`)

Author and run a workflow entirely in PowerShell. Steps are scriptblocks; a `Fork` runs them as
genuinely concurrent PowerShell on a runspace pool. Token data arrives as `$data`; a step emits a
hashtable to merge onto the token.

```powershell
Import-Module ./src/Marcato.WorkflowNet.PowerShell/module/Marcato.Workflow.psd1
Invoke-Workflow -MaxConcurrency 4 {
    Fork {
        Branch { Step cpu  { @{ cpu  = 42 } } }
        Branch { Step disk { @{ disk = 88 } } }
    }
    Step assess {
        $worst = [Math]::Max($data['cpu'], $data['disk'])
        @{ status = if ($worst -gt 80) { 'alert' } else { 'ok' } }
    }
    Decision triage {
        When { $data['status'] -eq 'alert' } { Step page { @{ action = 'paged' } } }
        Otherwise { Step ok { @{ action = 'logged' } } }
    }
}
```

> The PowerShell-facing assemblies multi-target `net9.0;net10.0` because PowerShell 7.5 runs on
> .NET 9; the module loads the build matching the host. See the PowerShellOrchestration sample.

## Cancellation, Suspension & Timeouts

Marcato names cancellation as three distinct things, each with a clear contract, rather than
overloading one `CancellationToken`. See [docs/CancellationDesign.md](docs/CancellationDesign.md)
for the full rationale.

### Cancel — terminate the instance and undo

`CancelAsync` (or `RequestCancellation` from another task during a run) **drains to a step
boundary**, then compensates the whole case in reverse and ends in the terminal `Cancelled` status.
It reuses the same compensation spine as a failure, but the cause is intentional — distinct from
`Failed`.

```csharp
await engine.CancelAsync(instance, reason: "customer withdrew", compensate: true);
// instance.Status => Cancelled   (compensate: false = hard kill, no undo)
```

Cancelling a finished instance is a safe no-op. Raised from inside an active run, the request is
honoured at the next step boundary — so an in-flight AND-split first **drains** (all branches finish),
then every completed branch is compensated.

### Suspend — checkpoint now, resume later

`SuspendAsync` (or `RequestSuspend`) drains to a boundary, snapshots a **resumable** checkpoint, and
sets status `Suspended` — no compensation. Resume with the durable path:

```csharp
await engine.SuspendAsync(instance);                 // status => Suspended, snapshot saved
// ... later / after a restart ...
var snap     = await snapshotStore.LoadLatestAsync(instance.Id);
var resumed  = engine.RestartFromSnapshot(workflow, snap!);
await engine.ExecuteToCompletion(resumed);           // continues where it left off
```

### Modeled cancellation regions — `CancelScope`

When cancellation is part of the *workflow* (a customer cancels before fulfilment, a race resolves),
wrap a region in a `CancelScope`: a correlated cancel message drains every in-flight token in the
region and routes to the `onCancel` branch; both paths rejoin and flow continues.

```csharp
.CancelScope("booking", cancelMessageType: "cancel-booking", correlationKey: "bookingId",
    body:     b => b.Activity(new ReserveSeat()).MessageActivity(new AwaitPayment(), "paid", "bookingId"),
    onCancel: c => c.Activity(new ReleaseSeat()))
.Activity(new Confirm())
```

The cancel is delivered like any message (`engine.Resume`), so it takes effect while the region is
**parked** (its body is waiting) — the common shape for a long-running cancellable region.

### The `CancellationToken` and per-step timeouts

The `CancellationToken` on `ExecuteToCompletion` is the low-level **interrupt** — it stops the run
by throwing, and is the carrier for per-step execution timeouts. It is not the workflow-cancel API
(that's `CancelAsync` above). A step can carry a hard timeout; the engine cancels and fails a step
that overruns it:

```csharp
.Activity(new CallExternalApi(), timeout: TimeSpan.FromSeconds(30))
```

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

### Plugging in an event log

Implement `IWorkflowEventLog` and inject it into the engine:

```csharp
public interface IWorkflowEventLog
{
    Task<long> AppendAsync(WorkflowEvent evt, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WorkflowEvent>> ReadInstanceAsync(string instanceId,
        long afterSequenceNumber = 0, CancellationToken cancellationToken = default);
}
```

`AppendAsync` returns the assigned sequence number; the engine uses it to track which events a
snapshot covers. A `NullWorkflowEventLog` (the default) discards events; swap in
`InMemoryWorkflowEventLog` for tests, or `PostgresWorkflowEventLog`
(`Marcato.WorkflowNet.Postgres`) for production.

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
    eventLog:        new InMemoryWorkflowEventLog(),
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
    var recovered = engine.RestartFromSnapshot(workflow, snapshot);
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

Reset arcs drain in-flight tokens in a region and route forward to an alternate path — for
timeouts, races, and external cancellation signals, where restoring a prior state makes no sense.
The high-level `CancelScope` builder construct (see
[Cancellation, Suspension & Timeouts](#cancellation-suspension--timeouts) above and
[docs/CancellationDesign.md](docs/CancellationDesign.md)) wraps a region with exactly this: a
correlated cancel message drains the region and routes to an `onCancel` branch.

```csharp
.CancelScope("poll", cancelMessageType: "mfa-timeout", correlationKey: "sessionId",
    body:     b => b.Activity(new PollMfa()).MessageActivity(new AwaitApproval(), "approved", "sessionId"),
    onCancel: c => c.Activity(new MarkDeclined()))
```

Reset arcs never gate transition enabling (only the normal trigger arc does), so a
cancellation region is correct-by-construction. Reset arcs are also available directly on the
net-level `WorkflowBuilder` API — see [docs/API-Reference.md](docs/API-Reference.md).

## Project Structure

```text
Marcato/
├── src/
│   ├── Marcato.PetriNet/                # Core Petri net engine (implementation detail)
│   │   ├── Marking.cs                       # All per-instance mutable state (token distribution)
│   │   ├── Arc.cs                           # NormalArc, ResetArc, ReadArc, InhibitorArc
│   │   ├── PetriNet.cs                      # Net definition and structural checks
│   │   └── Transition.cs                    # Enabling and firing logic
│   ├── Marcato.WorkflowNet/             # Workflow abstractions (public API)
│   │   ├── Activity.cs                      # Activity base class (Execute + Compensate)
│   │   ├── ActivityWorkflowBuilder.cs       # Fluent workflow definition API
│   │   ├── WorkflowEngine.cs                # Execution; event sourcing; recovery; waits; cancellation
│   │   ├── WorkflowEvents.cs                # All WorkflowEvent subtypes
│   │   ├── WorkflowTransitions.cs           # Automatic/Manual/Message/Timed transition kinds
│   │   ├── SubWorkflowActivity.cs           # Run a workflow as a single step
│   │   ├── RecoveryPoint.cs / RecoveryPolicy.cs   # SESE recovery scope + resume policy
│   │   ├── RepeatBuilder.cs                 # While-loop repeat construct
│   │   ├── Snapshots.cs                     # ISnapshotStore, ISnapshotPolicy, WorkflowSnapshot
│   │   ├── ICorrelationStore.cs / IDeadlineStore.cs  # Message-wait indexes (correlation + timeout)
│   │   └── IWorkflowEventLog.cs             # IWorkflowEventLog + In-memory/Null implementations
│   ├── Marcato.WorkflowNet.Serialization/   # YAML runbooks: loader, ActivityRegistry, guard compiler
│   ├── Marcato.WorkflowNet.PowerShell/       # ScriptBlockActivity, runspace pool, Invoke-Workflow DSL
│   ├── Marcato.WorkflowNet.Postgres/         # Postgres event log + snapshot store (+ LISTEN/NOTIFY)
│   └── Marcato.WorkflowNet.Kafka/            # Inbound message bridge + outbound publisher + deadline poller
├── tests/                              # ~236 tests across 5 projects (see Build & Test)
│   ├── Marcato.PetriNet.Tests/             # Petri net internals
│   ├── Marcato.WorkflowNet.Tests/          # Workflow API: engine, compensation, recovery, repeat,
│   │                                       #   concurrency, message waits, cancellation, serialization
│   ├── Marcato.WorkflowNet.Postgres.Tests/ # Durable event log + snapshot round-trips
│   ├── Marcato.WorkflowNet.PowerShell.Tests/ # ScriptBlockActivity + DSL
│   └── Marcato.PackageSmoke/               # Packaged-module import smoke tests
├── docs/
│   ├── GettingStarted.md                   # Tutorial and examples
│   ├── API-Reference.md                    # Complete API documentation
│   ├── ClassDesign.md                      # Architecture and design decisions
│   ├── RecoveryAndCompensation.md          # Recovery, compensation, and cancellation design note
│   └── MessageWaitsAndSuspension.md        # Message-wait / suspension design note
├── SEMANTICS.md                            # WF-net theory cross-reference
└── samples/
    ├── PaymentRiskAssessment/              # Fork, Decision, and reset arcs (in-memory)
    ├── OrderFulfillment/                   # Snapshot save + RestartFromSnapshot recovery
    ├── ExpenseFlow/                        # End-to-end: Postgres + Kafka + ReceiveOrTimeout, role CLIs
    ├── WeekendPlanner/                     # Parallel REST calls against a live API
    ├── YamlAuthoring/                      # Runbook loaded from YAML via the ActivityRegistry allow-list
    └── PowerShellOrchestration/            # PowerShell-native dataflow + the Invoke-Workflow DSL
```

## Build & Test

### Prerequisites

- .NET 10 SDK (the `PetriNet`, `WorkflowNet`, and `PowerShell` projects also target .NET 9)
- PowerShell 7.5+ to run the PowerShell module / sample
- Docker (optional) for the ExpenseFlow sample's Postgres + Kafka stack

### Build

```bash
dotnet build          # builds the solution (Marcato.slnx)
```

### Run Tests

```bash
dotnet test
```

Test counts by project:

| Project | Tests | Covers |
| --- | --- | --- |
| `Marcato.PetriNet.Tests` | 57 | marking, arc semantics, enabling/firing, reset arcs |
| `Marcato.WorkflowNet.Tests` | 157 | builder, engine, compensation, recovery, repeat, concurrency, message waits, cancellation, serialization |
| `Marcato.WorkflowNet.Postgres.Tests` | 11 | durable event log + snapshot round-trips |
| `Marcato.WorkflowNet.PowerShell.Tests` | 5 | `ScriptBlockActivity` + DSL |

A separate `Marcato.PackageSmoke` project (6 tests, outside the solution) verifies the packaged
PowerShell module imports.

### Running the samples

Samples are example apps, not part of the test suite (`dotnet test` ignores them). They are all in
the solution, so a `dotnet build` compiles them and an API change that breaks a sample breaks the
build. Run any sample directly:

```bash
dotnet run --project samples/YamlAuthoring
dotnet run --project samples/PaymentRiskAssessment
pwsh samples/PowerShellOrchestration/dsl-demo.ps1
```

## Documentation

- **[Getting Started](docs/GettingStarted.md)** — Tutorial with examples
- **[API Reference](docs/API-Reference.md)** — Complete API documentation
- **[Recovery and Compensation](docs/RecoveryAndCompensation.md)** — Design note for failure handling
- **[Message Waits and Suspension](docs/MessageWaitsAndSuspension.md)** — Receive/timeout, correlation, and snapshot-based suspension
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
