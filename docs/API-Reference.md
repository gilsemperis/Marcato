# ActivityWorkflowBuilder API Reference

## Overview

`ActivityWorkflowBuilder` provides a fluent API for defining workflow structures using high-level activity patterns. It hides the underlying Petri net implementation details.

## Class Signature

```csharp
public class ActivityWorkflowBuilder
{
    public ActivityWorkflowBuilder(string name);
    // ... methods
}
```

## Methods

### Start()

Optionally initializes the workflow with an explicit source place. A source place is created automatically by the constructor, so this method is optional.

```csharp
public ActivityWorkflowBuilder Start()
```

**Usage:**
```csharp
var builder = new ActivityWorkflowBuilder("my-workflow")
    .Start()  // Optional - source place already created
    // ... other methods
```

**Notes:**
- Source place is created automatically in the constructor
- Calling `Start()` is optional for backward compatibility
- Useful when explicitly showing workflow intent
- Has no effect - provided for code clarity and backward compatibility

---

### Activity()

Adds a sequential activity to the workflow.

```csharp
public ActivityWorkflowBuilder Activity(Activity activity)
```

**Parameters:**
- `activity`: An instance of a class extending `Activity`

**Usage:**
```csharp
.Activity(new ProcessOrderActivity())
.Activity(new SendEmailActivity())
```

**Notes:**
- Activities execute in the order added
- Each activity receives token data from the previous activity

---

### Fork()

Creates parallel branches (AND-split pattern). All branches execute concurrently and synchronize at the join.

```csharp
public ActivityWorkflowBuilder Fork(Action<ForkBuilder> configureFork)
```

**Parameters:**
- `configureFork`: Configuration action receiving a `ForkBuilder`

**Usage:**
```csharp
.Fork(fork => fork
    .Branch(b => b
        .Activity(new FetchDataA()))
    .Branch(b => b
        .Activity(new FetchDataB())
        .Activity(new ProcessDataB()))
    .Branch(b => b
        .Activity(new FetchDataC()))
)
```

**Notes:**
- All branches must complete before workflow continues
- Token data from all branches is merged at the join point
- Use for concurrent operations (parallel API calls, simultaneous processing)

---

### Decision()

Creates conditional branches (XOR-split pattern). Only one branch executes based on guard conditions.

```csharp
public ActivityWorkflowBuilder Decision(
    string decisionId,
    Action<DecisionBuilder> configureDecision)
```

**Parameters:**
- `decisionId`: Unique identifier for this decision point
- `configureDecision`: Configuration action receiving a `DecisionBuilder`

**Usage:**
```csharp
.Decision("check-status", decision => decision
    .Then(ctx => ctx.TryGetValue("status", out var s) && s.ToString() == "approved",
        approvedBranch => approvedBranch
            .Activity(new ProcessApproval())
            .Activity(new NotifyUser()))
    .Then(ctx => ctx.TryGetValue("status", out var s) && s.ToString() == "pending",
        pendingBranch => pendingBranch
            .Activity(new WaitForReview()))
    .Else(rejectedBranch => rejectedBranch
        .Activity(new HandleRejection()))
)
```

**Notes:**
- Guards are evaluated in order; first matching branch executes
- `.Else()` provides default branch if no guards match
- Only ONE branch executes (exclusive choice)

---

### End()

Optionally completes the workflow definition with an explicit sink place. A sink place is created automatically by `Build()` if not explicitly set, so this method is optional.

```csharp
public ActivityWorkflowBuilder End()
```

**Usage:**
```csharp
.Activity(new FinalStep())
.End()  // Optional - sink place created automatically by Build()
.Build();
```

**Notes:**
- Sink place is created automatically by `Build()` if needed
- Calling `End()` is optional for backward compatibility
- Useful when explicitly showing workflow intent

---

### Build()

Constructs and returns the `WorkflowNet` instance.

```csharp
public WorkflowNet Build()
```

**Returns:**
- `WorkflowNet`: The complete workflow definition ready for execution

**Usage:**
```csharp
var workflow = new ActivityWorkflowBuilder("my-workflow")
    .Start()
    .Activity(new StepOne())
    .End()
    .Build();
```

---

### BuildAndValidate()

Builds the workflow and validates it as a proper WF-net.

```csharp
public WorkflowNet BuildAndValidate()
```

**Returns:**
- `WorkflowNet`: The validated workflow definition

**Throws:**
- `InvalidOperationException`: If workflow is not a valid WF-net

**Usage:**
```csharp
var workflow = new ActivityWorkflowBuilder("my-workflow")
    .Start()
    .Activity(new StepOne())
    .End()
    .BuildAndValidate();  // Throws if invalid
```

---

## DecisionBuilder Methods

### Then()

Adds a conditional branch that executes when the guard evaluates to true.

```csharp
public DecisionBuilder Then(
    Func<IDictionary<string, object>, bool> guard,
    Action<ActivityWorkflowBuilder> configureBranch)
```

**Parameters:**
- `guard`: Condition function evaluating token data
- `configureBranch`: Branch definition

**Usage:**
```csharp
.Then(ctx => ctx["amount"] is int amt && amt > 1000,
    branch => branch
        .Activity(new RequireApproval()))
```

---

### Else()

Adds a default branch that executes when no other guards match.

```csharp
public DecisionBuilder Else(Action<ActivityWorkflowBuilder> configureBranch)
```

**Parameters:**
- `configureBranch`: Default branch definition

**Usage:**
```csharp
.Else(branch => branch
    .Activity(new DefaultHandling()))
```

---

## ForkBuilder Methods

### Branch()

Adds a parallel branch to the fork.

```csharp
public ForkBuilder Branch(Action<ActivityWorkflowBuilder> configureBranch)
```

**Parameters:**
- `configureBranch`: Branch definition

**Usage:**
```csharp
.Branch(b => b
    .Activity(new ParallelTask1())
    .Activity(new ParallelTask2()))
```

**Notes:**
- Add multiple branches by calling `Branch()` multiple times
- All branches execute concurrently

---

## Complete Example

```csharp
using VibeWorkflow.WorkflowNet;
using VibeWorkflow.PetriNet;

var workflow = new ActivityWorkflowBuilder("order-fulfillment")
    .Start()
    
    // Sequential validation
    .Activity(new ValidateOrderActivity())
    .Activity(new CheckInventoryActivity())
    
    // Decision point
    .Decision("inventory-check", decision => decision
        .Then(ctx => ctx.TryGetValue("inStock", out var stock) && (bool)stock,
            inStock => inStock
                // Parallel processing
                .Fork(fork => fork
                    .Branch(b => b.Activity(new ProcessPaymentActivity()))
                    .Branch(b => b.Activity(new ReserveInventoryActivity()))
                    .Branch(b => b.Activity(new GenerateShippingLabelActivity()))
                )
                .Activity(new ShipOrderActivity()))
        .Else(outOfStock => outOfStock
            .Activity(new NotifyCustomerActivity())
            .Activity(new CreateBackorderActivity()))
    )
    
    .Activity(new SendConfirmationActivity())
    .End()
    .BuildAndValidate();

// Execute
var engine = new WorkflowEngine();
var instance = engine.CreateInstance(workflow, null, new Dictionary<string, object>
{
    ["orderId"] = "ORD-12345",
    ["customerId"] = "CUST-001"
});

await engine.ExecuteToCompletion(instance);

Console.WriteLine($"Status: {instance.Status}");
Console.WriteLine($"Log:\n{string.Join("\n", instance.ExecutionLog)}");
```

## Activity-Specific Methods

In addition to the standard `Activity()` method, there are specialized variants for different transition types:

### ManualActivity()

Adds an activity requiring manual intervention (e.g., approval).

```csharp
public ActivityWorkflowBuilder ManualActivity(Activity activity, string requiredRole)
```

**Usage:**
```csharp
.ManualActivity(new ApproveRequestActivity(), "manager")
```

---

### TimedActivity()

Adds an activity with a delay before execution.

```csharp
public ActivityWorkflowBuilder TimedActivity(Activity activity, TimeSpan delay)
```

**Usage:**
```csharp
.TimedActivity(new RetryActivity(), TimeSpan.FromMinutes(5))
```

---

### MessageActivity()

Adds an activity triggered by a message/event.

```csharp
public ActivityWorkflowBuilder MessageActivity(
    Activity activity, 
    string messageType, 
    string correlationKey)
```

**Usage:**
```csharp
.MessageActivity(new ProcessWebhookActivity(), "PaymentReceived", "orderId")
```

---

## See Also

- [Getting Started Guide](GettingStarted.md)
- [Activity Base Class Documentation](Activity.md)
- [Workflow Engine Documentation](WorkflowEngine.md)
- [Example: Parallel REST API Workflow](examples/ParallelRestApiWorkflow.cs)
