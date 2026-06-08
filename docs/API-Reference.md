# Marcato API Reference

## Activity Base Class

All workflow activities extend `Activity` and implement `Execute`.

```csharp
public abstract class Activity
{
    public string Id { get; set; }

    public abstract Task<TokenData> Execute(IActivityContext context, IToken incomingToken);

    protected static TokenData CopyData(IToken incomingToken);
    protected void Log(IActivityContext context, string message);
}
```

### Execute(IActivityContext context, IToken incomingToken)

The sole method to implement. Receives workflow metadata via `context` and the incoming token via `incomingToken`. Returns a `TokenData` representing the outgoing token.

Activities are **stateless** — all per-execution state arrives as parameters, not injected fields. The same activity instance can safely be shared across concurrent workflow executions.

**`CopyData(incomingToken)`** — returns a copy of all key-value pairs from the incoming token's data. Use as the starting point for the result, then set only the keys this activity owns.

**`Log(context, message)`** — appends a timestamped `[yyyy-MM-dd HH:mm:ss.fff] <ActivityId>: <message>` entry to `context.ExecutionLog`. Entries are visible in `instance.ExecutionLog` and in `TransitionCompletedEvent.OutputData`.

#### Example

```csharp
public class SendEmailActivity : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var email = incomingToken.Data["email"].ToString();
        Log(context, $"Sending email to {email}");
        await SendEmailAsync(email);

        var result = CopyData(incomingToken);
        result.SetValue("emailSent", true);
        return result;
    }
}
```

---

## IActivityContext

Provides workflow-level metadata to a running activity.

```csharp
public interface IActivityContext
{
    string WorkflowName { get; }
    string WorkflowInstanceId { get; }
    IDictionary<string, object> WorkflowVariables { get; }
    IServiceProvider? ServiceProvider { get; }
    IList<string> ExecutionLog { get; }
}
```

| Property | Description |
| --- | --- |
| `WorkflowName` | Name supplied to `ActivityWorkflowBuilder` |
| `WorkflowInstanceId` | Instance identifier from `engine.CreateInstance` |
| `WorkflowVariables` | Shared mutable dictionary scoped to the instance |
| `ServiceProvider` | Optional DI container (passed to `WorkflowEngine`) |
| `ExecutionLog` | Live log; `Log(context, msg)` appends here |

---

## WorkflowEngine

Executes workflow instances.

```csharp
public class WorkflowEngine
{
    public WorkflowEngine(
        IServiceProvider? serviceProvider = null,
        IWorkflowEventLog? eventLog = null,
        ISnapshotStore? snapshotStore = null,
        ISnapshotPolicy? snapshotPolicy = null,
        ICorrelationStore? correlationStore = null,
        IDeadlineStore? deadlineStore = null,
        TimeProvider? timeProvider = null);

    public WorkflowInstance CreateInstance(
        WorkflowNet workflow,
        string? instanceId = null,
        IDictionary<string, object>? initialData = null);

    public Task<WorkflowInstance> ExecuteToCompletion(
        WorkflowInstance instance,
        int maxSteps = 1000,
        CancellationToken cancellationToken = default);

    public WorkflowInstance RestartFromSnapshot(WorkflowNet workflow, WorkflowSnapshot snapshot);

    // ── Control plane (see docs/CancellationDesign.md) ──
    public void RequestSuspend(WorkflowInstance instance);
    public void RequestCancellation(WorkflowInstance instance, string reason = "", bool compensate = true);
    public Task<WorkflowInstance> SuspendAsync(WorkflowInstance instance);
    public Task<WorkflowInstance> CancelAsync(WorkflowInstance instance, string reason = "", bool compensate = true);
}
```

**Constructor parameters** (all optional):

| Parameter | Default | Purpose |
| --- | --- | --- |
| `serviceProvider` | `null` | DI container forwarded via `IActivityContext.ServiceProvider` |
| `eventLog` | `NullWorkflowEventLog` | Receives lifecycle events for audit / recovery |
| `snapshotStore` | `NullSnapshotStore` | Stores periodic marking snapshots |
| `snapshotPolicy` | `NeverSnapshotPolicy` | Controls when snapshots are taken |
| `correlationStore` | `NullCorrelationStore` | Index of parked instances by message correlation value (message waits) |
| `deadlineStore` | `NullDeadlineStore` | Index of pending wait deadlines (timeout branch) |
| `timeProvider` | `TimeProvider.System` | Clock source (override for deterministic tests) |

**`CreateInstance`** — deep-copies the workflow definition so the definition's marking is never mutated. Each instance gets its own copy of the Petri net with a token on the source place. `instanceId` defaults to a new GUID when `null`.

**`ExecuteToCompletion`** — fires enabled transitions repeatedly until the workflow reaches a completed or failed state. Returns the same instance for fluent chaining. Publishes `WorkflowStartedEvent` on entry and `WorkflowCompletedEvent` / `WorkflowFailedEvent` on exit.

**Control plane** — `RequestSuspend` / `RequestCancellation` raise a `volatile` signal honoured at the next `ExecuteToCompletion` step boundary (drain), for an instance another task is actively running. `SuspendAsync` / `CancelAsync` drive the operation directly on an instance that is **not** currently being stepped. `CancelAsync` compensates the whole case (unless `compensate: false`) and ends `Cancelled`; cancelling a terminal instance is a no-op. `SuspendAsync` snapshots a resumable checkpoint and ends `Suspended` (resume via `RestartFromSnapshot` + `ExecuteToCompletion`). Statuses added: `Suspended`, `Cancelling`, `Cancelled`. Events: `WorkflowCancellationRequestedEvent`, `WorkflowCancelledEvent`.

### Usage with event store and snapshots

```csharp
var eventLog = new InMemoryWorkflowEventLog();
var snapshotStore = new InMemorySnapshotStore();

var engine = new WorkflowEngine(
    eventLog: eventLog,
    snapshotStore: snapshotStore,
    snapshotPolicy: new EveryNStepsSnapshotPolicy(10));

var instance = engine.CreateInstance(workflow, "order-001", initialData);
await engine.ExecuteToCompletion(instance);
```

---

## IWorkflowEventLog

Persistent ordered log of workflow lifecycle events (audit trail and recovery source of truth).

```csharp
public interface IWorkflowEventLog
{
    // Returns the assigned per-instance sequence number (0 for non-persisting stores).
    Task<long> AppendAsync(WorkflowEvent evt, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WorkflowEvent>> ReadInstanceAsync(
        string instanceId,
        long afterSequenceNumber = 0,
        CancellationToken cancellationToken = default);
}
```

### Built-in implementations

| Class | Use |
| --- | --- |
| `InMemoryWorkflowEventLog` | Tests and development |
| `NullWorkflowEventLog` | Default no-op (no-arg `WorkflowEngine` constructor) |
| `PostgresWorkflowEventLog` | Durable production store (`Marcato.WorkflowNet.Postgres`) |

#### Event types

| Event | When published |
| --- | --- |
| `WorkflowStartedEvent` | Instance begins execution |
| `TransitionStartedEvent` | Immediately before `activity.Execute()` |
| `TransitionCompletedEvent` | After `Execute()` returns successfully |
| `TransitionFailedEvent` | When `Execute()` throws |
| `WorkflowCompletedEvent` | Instance reaches sink place |
| `WorkflowFailedEvent` | Unrecoverable failure or deadlock |

**Recovery pattern:** a `TransitionStartedEvent` with no matching `TransitionCompletedEvent` identifies the crash point. Because activities are idempotent, re-firing that transition on restart is safe.

---

## WorkflowEvent (base record)

```csharp
public abstract record WorkflowEvent
{
    public string WorkflowInstanceId { get; init; }
    public string WorkflowName { get; init; }
    public DateTime Timestamp { get; init; }
    public long SequenceNumber { get; init; }
}
```

`TransitionCompletedEvent` additionally carries `Duration` (a `TimeSpan`) and `OutputData` (the returned `TokenData`). `TransitionFailedEvent` carries `Duration`, `ErrorMessage`, and `ErrorType`.

---

## ISnapshotStore

Stores periodic point-in-time captures of the full workflow marking and variables.

```csharp
public interface ISnapshotStore
{
    Task SaveAsync(WorkflowSnapshot snapshot);
    Task<WorkflowSnapshot?> LoadLatestAsync(string workflowInstanceId);
}
```

### Implementations

| Class | Use |
| --- | --- |
| `InMemorySnapshotStore` | Tests and development |
| `NullSnapshotStore` | Default no-op |

---

## ISnapshotPolicy

Controls when snapshots are taken.

```csharp
public interface ISnapshotPolicy
{
    bool ShouldSnapshot(WorkflowInstance instance, int stepsSinceLastSnapshot);
}
```

### Built-in policies

| Class | Behaviour |
| --- | --- |
| `NeverSnapshotPolicy` | Never snapshots (default) |
| `AlwaysSnapshotPolicy` | After every step |
| `EveryNStepsSnapshotPolicy(n)` | After every N steps |

Implement `ISnapshotPolicy` for custom logic (e.g. snapshot at specific decision points, after elapsed wall-clock time, or when token data satisfies a predicate).

---

## ActivityWorkflowBuilder

Fluent API for defining workflow structure.

```csharp
public class ActivityWorkflowBuilder
{
    public ActivityWorkflowBuilder(string name);
}
```

### Start()

Optional — source place is created automatically by the constructor.

```csharp
public ActivityWorkflowBuilder Start()
```

### Activity()

Adds a sequential automatic activity.

```csharp
public ActivityWorkflowBuilder Activity(Activity activity)
```

Activities execute in the order added. Each receives the outgoing token of the previous activity.

### ManualActivity()

Adds an activity requiring manual intervention (backed by a `ManualTransition`).

```csharp
public ActivityWorkflowBuilder ManualActivity(Activity activity, string requiredRole)
```

```csharp
.ManualActivity(new ApproveRequestActivity(), "manager")
```

### TimedActivity()

Adds an activity with a configurable delay before execution (backed by a `TimedTransition`).

```csharp
public ActivityWorkflowBuilder TimedActivity(Activity activity, TimeSpan delay)
```

```csharp
.TimedActivity(new RetryActivity(), TimeSpan.FromMinutes(5))
```

### MessageActivity()

Adds an activity triggered by an external message or event (backed by a `MessageTransition`).

```csharp
public ActivityWorkflowBuilder MessageActivity(
    Activity activity,
    string messageType,
    string correlationKey)
```

```csharp
.MessageActivity(new ProcessWebhookActivity(), "PaymentReceived", "orderId")
```

### Fork()

AND-split: all branches execute concurrently and synchronize at the implicit join.

```csharp
public ActivityWorkflowBuilder Fork(Action<ForkBuilder> configureFork)
```

```csharp
.Fork(fork => fork
    .Branch(b => b.Activity(new FetchDataA()))
    .Branch(b => b.Activity(new FetchDataB()))
)
```

Token data from all branches is merged at the join using last-write-wins. Each branch should set only the keys it owns.

### Decision()

XOR-split: exactly one branch executes based on guard conditions evaluated in order.

```csharp
public ActivityWorkflowBuilder Decision(
    string decisionId,
    Action<DecisionBuilder> configureDecision)
```

```csharp
.Decision("check-status", decision => decision
    .Then(ctx => ctx.TryGetValue("status", out var s) && s.ToString() == "approved",
        approved => approved.Activity(new ProcessApproval()))
    .Else(other => other.Activity(new HandleRejection()))
)
```

### Repeat()

While-loop: body executes repeatedly while the condition is true. Condition is checked before each iteration (may execute zero times).

```csharp
public ActivityWorkflowBuilder Repeat(
    string repeatId,
    Action<RepeatBuilder> configure)
```

```csharp
.Repeat("process-items", repeat => repeat
    .While(
        ctx => (int)ctx.GetValueOrDefault("count", 0) < 5,
        body => body
            .Activity(new ProcessItem())
            .Activity(new IncrementCounter())
    )
)
```

### SubWorkflow()

Embeds a complete child workflow as a single step. The child runs synchronously to completion; its output token data becomes the input for the next step in the parent workflow.

```csharp
public ActivityWorkflowBuilder SubWorkflow(
    WorkflowNet childWorkflow,
    WorkflowEngine engine)
```

| Parameter       | Description                                                            |
|-----------------|------------------------------------------------------------------------|
| `childWorkflow` | A fully-built `WorkflowNet` definition to execute as the sub-workflow  |
| `engine`        | The `WorkflowEngine` instance to use for the child execution           |

```csharp
var fraudCheckWorkflow = new ActivityWorkflowBuilder("fraud-check")
    .Activity(new RunFraudModel())
    .Activity(new ApplyThresholds())
    .Build();

var parent = new ActivityWorkflowBuilder("order-processing")
    .Activity(new ValidateOrder())
    .SubWorkflow(fraudCheckWorkflow, engine)   // child runs here
    .Activity(new FinalizeOrder())
    .Build();
```

Equivalent to `.Activity(new SubWorkflowActivity(childWorkflow, engine))` — use the latter when you need to configure `Id` or `DisplayName` directly.

If the child workflow fails, the exception propagates and the parent transitions to `Failed`.

### End()

Optional — sink place is created automatically by `Build()` when not explicitly provided.

```csharp
public ActivityWorkflowBuilder End()
```

### Build()

Constructs and returns the `WorkflowNet` instance.

```csharp
public WorkflowNet Build()
```

### BuildAndValidate()

Builds and validates the workflow as a proper WF-net. Throws `InvalidOperationException` if validation fails.

```csharp
public WorkflowNet BuildAndValidate()
```

### WithStartActivity() / WithEndActivity()

Replace the implicit no-op start/end transitions with real activities.

```csharp
public ActivityWorkflowBuilder WithStartActivity(Activity activity)
public ActivityWorkflowBuilder WithEndActivity(Activity activity)
```

---

## SubWorkflowActivity

Runs a complete child workflow as an `Activity`. Produced by `.SubWorkflow()` on the builder, or instantiated directly for more control.

```csharp
public class SubWorkflowActivity : Activity
{
    public SubWorkflowActivity(WorkflowNet childWorkflow, WorkflowEngine engine)
}
```

### Behaviour

- Passes the parent's incoming token data as `initialData` to the child workflow.
- On success, returns the token sitting in the child's sink place as output — downstream parent steps see the child's results.
- On child failure (`WorkflowInstanceStatus.Failed`), throws `InvalidOperationException` wrapping the child's `Error`, causing the parent to fail.

**Nesting:** `SubWorkflowActivity` instances may themselves contain `SubWorkflowActivity` steps, enabling arbitrarily deep composition.

---

## DecisionBuilder

### Then()

Adds a guarded branch. First matching guard wins.

```csharp
public DecisionBuilder Then(
    Func<IDictionary<string, object>, bool> guard,
    Action<ActivityWorkflowBuilder> configureBranch)
```

### Else()

Default branch when no guards match.

```csharp
public DecisionBuilder Else(Action<ActivityWorkflowBuilder> configureBranch)
```

---

## ForkBuilder

### Branch()

Adds one parallel branch. Call multiple times for multiple concurrent branches.

```csharp
public ForkBuilder Branch(Action<ActivityWorkflowBuilder> configureBranch)
```

---

## RepeatBuilder

### While()

Defines the loop condition and body.

```csharp
public RepeatBuilder While(
    Func<IDictionary<string, object>, bool> condition,
    Action<BranchBuilder> configureBody)
```

`condition` receives current token data; `configureBody` is a `BranchBuilder` supporting all normal builder operations including nested `Fork`, `Decision`, and `Repeat`.

---

## Complete Example

```csharp
using Marcato.WorkflowNet;
using Marcato.PetriNet;

// Define workflow
var workflow = new ActivityWorkflowBuilder("order-fulfillment")
    .Activity(new ValidateOrderActivity())
    .Decision("inventory-check", decision => decision
        .Then(ctx => ctx.TryGetValue("inStock", out var s) && (bool)s,
            inStock => inStock
                .Fork(fork => fork
                    .Branch(b => b.Activity(new ProcessPaymentActivity()))
                    .Branch(b => b.Activity(new ReserveInventoryActivity()))
                )
                .Activity(new ShipOrderActivity()))
        .Else(outOfStock => outOfStock
            .Activity(new NotifyCustomerActivity()))
    )
    .Build();

// Execute with event log and snapshots
var eventLog = new InMemoryWorkflowEventLog();
var snapshotStore = new InMemorySnapshotStore();

var engine = new WorkflowEngine(
    eventLog: eventLog,
    snapshotStore: snapshotStore,
    snapshotPolicy: new EveryNStepsSnapshotPolicy(5));

var instance = engine.CreateInstance(workflow, "order-001", new Dictionary<string, object>
{
    ["orderId"] = "ORD-12345",
    ["inStock"] = true
});

await engine.ExecuteToCompletion(instance);

Console.WriteLine($"Status: {instance.Status}");
Console.WriteLine($"Log:\n{string.Join("\n", instance.ExecutionLog)}");

// Inspect events
var events = await eventLog.ReadInstanceAsync("order-001");
Console.WriteLine($"Events: {events.Count}");
```

---

## See Also

- [Getting Started Guide](GettingStarted.md)
- [Example: Parallel REST API Workflow](examples/ParallelRestApiWorkflow.cs)
