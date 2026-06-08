# Getting Started with Marcato

## Overview

Marcato is a .NET workflow engine built on Petri net theory (specifically WF-nets as defined by van der Aalst). It provides a high-level activity-based API for defining and executing workflows with support for sequential, parallel, conditional, and looping execution patterns.

## Core Concepts

### 1. Activities

Activities are the basic units of work in a workflow. Each activity:

- Extends the `Activity` base class
- Implements `Execute(IActivityContext context, IToken incomingToken)` returning `Task<TokenData>`
- Is **stateless** — context and token data arrive as parameters, not injected fields
- Can be safely shared across concurrent workflow instances

```csharp
public class SendEmailActivity : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var email = incomingToken.Data["email"].ToString();

        Log(context, $"Sending email to {email}");

        await SendEmailAsync(email);

        // Start from a copy of incoming data, then add/overwrite your keys
        var result = CopyData(incomingToken);
        result.SetValue("emailSent", true);
        result.SetValue("sentAt", DateTime.UtcNow);
        return result;
    }
}
```

#### Key Helpers Inside Execute

- `CopyData(incomingToken)` — returns a copy of the incoming token data as a `TokenData` starting point
- `Log(context, message)` — appends a timestamped entry to the workflow execution log

### 2. Workflow Definition

Use `ActivityWorkflowBuilder` to define workflows with a fluent API (source and sink places are created automatically):

```csharp
var workflow = new ActivityWorkflowBuilder("order-workflow")
    .Activity(new ValidateOrderActivity())
    .Activity(new ProcessPaymentActivity())
    .Activity(new ShipOrderActivity())
    .Build();
```

### 3. Workflow Execution

Use `WorkflowEngine` to create and execute workflow instances:

```csharp
var engine = new WorkflowEngine();

var initialData = new Dictionary<string, object>
{
    ["orderId"] = "12345",
    ["customerId"] = "cust-001"
};

var instance = engine.CreateInstance(workflow, null, initialData);
await engine.ExecuteToCompletion(instance);

Console.WriteLine($"Status: {instance.Status}");
Console.WriteLine($"Execution Log:\n{string.Join("\n", instance.ExecutionLog)}");
```

### 4. Event Log (Audit Trail & Recovery)

Every lifecycle change is published as a structured event through `IWorkflowEventLog`.
The ordered event log is both the audit trail and the source of truth for recovery.

```csharp
var eventLog = new InMemoryWorkflowEventLog();   // swap with PostgresWorkflowEventLog, etc.

var engine = new WorkflowEngine(eventLog: eventLog);
var instance = engine.CreateInstance(workflow, "order-001", initialData);
await engine.ExecuteToCompletion(instance);

var events = await eventLog.ReadInstanceAsync("order-001");
// Events: WorkflowStartedEvent, TransitionStartedEvent, TransitionCompletedEvent, ..., WorkflowCompletedEvent
```

Published event types:

| Event | When |
| --- | --- |
| `WorkflowStartedEvent` | Instance created |
| `TransitionStartedEvent` | Before each activity executes |
| `TransitionCompletedEvent` | After each activity succeeds |
| `TransitionFailedEvent` | When an activity throws |
| `WorkflowCompletedEvent` | Instance reaches sink place |
| `WorkflowFailedEvent` | Unrecoverable failure or deadlock |

**Recovery:** A `TransitionStarted` with no matching `TransitionCompleted` identifies the crash point. Because activities are idempotent, the transition is safe to re-fire on restart.

### 5. Snapshots

Snapshots capture the full runtime state (marking + variables) so recovery can start from a recent checkpoint instead of replaying the entire event log.

```csharp
var snapshotStore = new InMemorySnapshotStore();   // swap with RedisSnapshotStore, etc.

var engine = new WorkflowEngine(
    eventLog: eventLog,
    snapshotStore: snapshotStore,
    snapshotPolicy: new EveryNStepsSnapshotPolicy(10));  // snapshot every 10 steps

var instance = engine.CreateInstance(workflow, "order-001", initialData);
await engine.ExecuteToCompletion(instance);
```

Built-in snapshot policies:

| Policy | Behaviour |
| --- | --- |
| `NeverSnapshotPolicy` | No snapshots (default) |
| `AlwaysSnapshotPolicy` | After every step |
| `EveryNStepsSnapshotPolicy(n)` | After every N steps |

Implement `ISnapshotPolicy` for custom logic (e.g. snapshot at decision points, or after elapsed time).

## Workflow Patterns

### Sequential Execution

```csharp
var workflow = new ActivityWorkflowBuilder("sequential")
    .Activity(new StepOne())
    .Activity(new StepTwo())
    .Activity(new StepThree())
    .Build();
```

### Parallel Execution (Fork/Join)

Multiple activities execute concurrently, then synchronize:

```csharp
var workflow = new ActivityWorkflowBuilder("parallel")
    .Fork(fork => fork
        .Branch(b => b.Activity(new FetchUserData()))
        .Branch(b => b.Activity(new FetchPermissions()))
        .Branch(b => b.Activity(new FetchPreferences()))
    )
    .Activity(new MergeResults())
    .Build();
```

**Token merging across branches:** when parallel branches both set the same key, the last branch processed wins. Each branch should only set keys it owns.

### Conditional Execution (Decision)

Route based on data conditions:

```csharp
var workflow = new ActivityWorkflowBuilder("conditional")
    .Activity(new CheckInventory())
    .Decision("stock-check", decision => decision
        .Then(ctx => ctx.TryGetValue("inStock", out var stock) && (bool)stock,
            inStockBranch => inStockBranch
                .Activity(new ProcessOrder())
                .Activity(new ShipOrder()))
        .Else(outOfStockBranch => outOfStockBranch
            .Activity(new NotifyCustomer())
            .Activity(new BackorderItem()))
    )
    .Build();
```

### Repetition (While Loop)

Execute activities repeatedly while a condition is true:

```csharp
var workflow = new ActivityWorkflowBuilder("with-loop")
    .Activity(new InitializeCounter())
    .Repeat("process-items", repeat => repeat
        .While(
            ctx => (int)ctx.GetValueOrDefault("count", 0) < 5,
            body => body
                .Activity(new ProcessItem())
                .Activity(new IncrementCounter())
        )
    )
    .Activity(new FinalizeProcessing())
    .Build();
```

Condition is checked before each iteration (may execute zero times). Token data from the final iteration flows to the next activity.

### Sub-Workflow Composition

Run a fully independent workflow as a single step. The parent's token data is passed in as initial data; the child's output token data flows back to the parent:

```csharp
var fraudCheckWorkflow = new ActivityWorkflowBuilder("fraud-check")
    .Activity(new RunFraudModel())
    .Activity(new ApplyThresholds())
    .Build();

var orderWorkflow = new ActivityWorkflowBuilder("order-processing")
    .Activity(new ValidateOrder())
    .SubWorkflow(fraudCheckWorkflow, engine)
    .Activity(new FinalizeOrder())
    .Build();
```

Or equivalently, using `.Activity()` directly:

```csharp
.Activity(new SubWorkflowActivity(fraudCheckWorkflow, engine))
```

Sub-workflows can be nested to any depth. If a child workflow fails, the failure propagates and the parent transitions to `Failed`.

## Token Data Flow

Token data (workflow state) flows through activities as `TokenData` key-value payloads. Use `CopyData(incomingToken)` to carry existing data forward, then set only the keys your activity owns:

```csharp
// Activity 1: produces userId
public class ActivityOne : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var result = CopyData(incomingToken);
        result.SetValue("userId", "user123");
        result.SetValue("timestamp", DateTime.UtcNow);
        return result;
    }
}

// Activity 2: reads userId, adds processed flag
public class ActivityTwo : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var userId = incomingToken.Data["userId"];
        Log(context, $"Processing user {userId}");

        var result = CopyData(incomingToken);  // carries userId and timestamp forward
        result.SetValue("processed", true);
        return result;
    }
}
```

## Activity Context

`IActivityContext` provides access to workflow-level metadata:

```csharp
public class MyActivity : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var workflowName = context.WorkflowName;
        var instanceId   = context.WorkflowInstanceId;
        var variables    = context.WorkflowVariables;   // shared mutable workflow variables
        var services     = context.ServiceProvider;     // optional DI

        Log(context, "Processing");

        var result = CopyData(incomingToken);
        result.SetValue("processed", true);
        return result;
    }
}
```

## Error Handling

Workflow execution stops on activity failure:

```csharp
public class RiskyActivity : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        try
        {
            await PerformRiskyOperation();
            var result = CopyData(incomingToken);
            result.SetValue("success", true);
            return result;
        }
        catch (Exception ex)
        {
            Log(context, $"ERROR: {ex.Message}");
            throw;  // engine catches this, sets instance.Status = Failed, publishes TransitionFailedEvent
        }
    }
}

if (instance.Status == WorkflowInstanceStatus.Failed)
{
    Console.WriteLine($"Workflow failed: {instance.Error?.Message}");
}
```

## Cancellation & Suspension

Marcato distinguishes three operations (full rationale in
[CancellationDesign.md](CancellationDesign.md)):

- **Cancel** — `engine.CancelAsync(instance, reason)` drains to a step boundary, compensates the
  whole case in reverse, and ends in the terminal `Cancelled` status (`compensate: false` for a hard
  kill with no undo). Raised mid-run with `RequestCancellation`, an in-flight AND-split drains first,
  then both branches are compensated. Cancelling a finished instance is a no-op.
- **Suspend** — `engine.SuspendAsync(instance)` drains to a boundary, snapshots a resumable
  checkpoint, and sets `Suspended`. Resume with `RestartFromSnapshot` + `ExecuteToCompletion`.
- **`CancelScope`** — modeled in the workflow: wrap a region so a correlated cancel message drains it
  and routes to an `onCancel` branch.

```csharp
// Terminate and undo
await engine.CancelAsync(instance, reason: "customer withdrew");   // => Cancelled

// Pause and resume later
await engine.SuspendAsync(instance);                                // => Suspended
var snap    = await snapshotStore.LoadLatestAsync(instance.Id);
var resumed = engine.RestartFromSnapshot(workflow, snap!);
await engine.ExecuteToCompletion(resumed);

// Modeled cancellation region
var workflow = new ActivityWorkflowBuilder("booking")
    .CancelScope("seat", cancelMessageType: "cancel-booking", correlationKey: "bookingId",
        body:     b => b.Activity(new ReserveSeat())
                        .MessageActivity(new AwaitPayment(), "paid", "bookingId"),
        onCancel: c => c.Activity(new ReleaseSeat()))
    .Activity(new Confirm())
    .Build();
```

The `CancellationToken` on `ExecuteToCompletion` is the low-level interrupt (and per-step-timeout
carrier), not the workflow-cancel API.

## Best Practices

1. **Stateless activities** — never store per-execution state in fields; use the `context` and `incomingToken` parameters
2. **Own your keys** — each activity should set only the token data keys it produces; use `CopyData` to carry the rest forward unchanged
3. **Idempotency** — design activities so re-running them on recovery produces the same result
4. **Log meaningfully** — use `Log(context, message)` for execution tracing; messages appear in `instance.ExecutionLog` and in `TransitionCompletedEvent.OutputData`
5. **Event log in production** — wire up a durable `IWorkflowEventLog` (e.g. `PostgresWorkflowEventLog`) for audit and recovery; `InMemoryWorkflowEventLog` is for tests only
6. **Snapshot policy** — choose `EveryNStepsSnapshotPolicy` for long-running workflows to bound recovery replay time

## Next Steps

- See [examples/ParallelRestApiWorkflow.cs](examples/ParallelRestApiWorkflow.cs) for a complete example
- Check [SEMANTICS.md](../SEMANTICS.md) for theoretical foundations
- Review test cases in `tests/Marcato.WorkflowNet.Tests/` for more patterns
