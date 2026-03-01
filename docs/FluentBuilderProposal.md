# Activity Workflow Builder - Fluent API Design

## Overview

The `ActivityWorkflowBuilder` provides a fluent, activity-focused interface for defining workflows in C#. Instead of directly constructing Petri nets, developers define workflows using business logic units (Activities) that are automatically mapped to Petri net transitions.

---

## Core Builder Design

The ActivityWorkflowBuilder hides Petri net complexity while maintaining full van der Aalst WF-net semantics:

```csharp
public class ActivityWorkflowBuilder
{
    private readonly WorkflowNet _net;
    private Place? _currentOutput;
    private Place? _sourcePlace;
    private Activity? _customStartActivity;
    private Activity? _customEndActivity;
    
    /// <summary>Create a new builder for a workflow</summary>
    public ActivityWorkflowBuilder(string name)
    {
        _net = new WorkflowNet { Name = name };
        _sourcePlace = _net.AddPlace<SourcePlace>("start", initialTokens: 0);
        _currentOutput = _sourcePlace;
    }

    /// <summary>Specify a custom activity to execute at workflow start</summary>
    public ActivityWorkflowBuilder WithStartActivity(Activity activity) { ... }

    /// <summary>Specify a custom activity to execute at workflow end</summary>
    public ActivityWorkflowBuilder WithEndActivity(Activity activity) { ... }

    /// <summary>Mark workflow start (implicit: source place created automatically)</summary>
    public ActivityWorkflowBuilder Start() { ... } // No-op, source place already created

    /// <summary>Add a sequential activity</summary>
    public ActivityWorkflowBuilder Activity(Activity activity) { ... }

    /// <summary>Define parallel branches (AND-split/AND-join)</summary>
    public ActivityWorkflowBuilder Fork(Action<ForkBuilder> defineBranches) { ... }

    /// <summary>Define conditional branches (XOR-split/XOR-join)</summary>
    public ActivityWorkflowBuilder Decision(string decisionName, Action<DecisionBuilder> defineBranches) { ... }

    /// <summary>Mark workflow end (implicit: sink place created in Build if needed)</summary>
    public ActivityWorkflowBuilder End() { ... }

    /// <summary>Build the WorkflowNet</summary>
    public WorkflowNet Build() { ... }
}

public class ForkBuilder
{
    public ForkBuilder Branch(string name, Action<BranchBuilder> defineSteps) { ... }
    public ForkBuilder DefineJoin(Activity? joinActivity = null) { ... }
}

public class DecisionBuilder
{
    public DecisionBuilder When(
        Func<IDictionary<string, object>, bool> condition,
        Action<BranchBuilder> defineBranch) { ... }
    
    public DecisionBuilder Otherwise(Action<BranchBuilder> defineBranch) { ... }
}

public class BranchBuilder
{
    public BranchBuilder Activity(Activity activity) { ... }
    public BranchBuilder Decision(string name, Action<DecisionBuilder> branches) { ... }
    public BranchBuilder Fork(Action<ForkBuilder> branches) { ... }
}
```

## Usage Examples

### Example 1: Simple Sequential Workflow

```csharp
var workflow = new ActivityWorkflowBuilder("order-processing")
    .Activity(new ValidateOrderActivity())
    .Activity(new ReserveInventoryActivity())
    .Activity(new ProcessPaymentActivity())
    .Activity(new ScheduleShipmentActivity())
    .Build();

var instance = new WorkflowInstance("order-123", workflow);
var engine = new WorkflowEngine();
await engine.StartAsync(instance);
```

Semantic equivalent:
- Start → ValidateOrder → ReserveInventory → ProcessPayment → ScheduleShipment → End

### Example 2: Parallel Branches (AND-split/AND-join)

```csharp
var workflow = new ActivityWorkflowBuilder("user-registration")
    .Activity(new ValidateEmailActivity())
    .Fork(branches =>
    {
        branches
            .Branch("verify-email", verify =>
            {
                verify.Activity(new SendVerificationEmailActivity());
            })
            .Branch("check-username", check =>
            {
                check.Activity(new CheckUsernameAvailabilityActivity());
            })
            .Branch("validate-address", validate =>
            {
                validate.Activity(new ValidateAddressActivity());
            });
    })
    .Activity(new CreateUserAccountActivity())
    .Build();
```

Semantic equivalent:
```
ValidateEmail → AND-split(3) → [Branch1: VerifyEmail || Branch2: CheckUsername || Branch3: ValidateAddress] → AND-join(3) → CreateAccount
```

All branches execute in parallel. The AND-join (synchronization) waits for all branches to complete before proceeding.

### Example 3: Conditional Branches (XOR-split/XOR-join)

```csharp
var workflow = new ActivityWorkflowBuilder("approval-workflow")
    .Activity(new EvaluateExpenseActivity())
    .Decision("approval-decision", decision =>
    {
        decision
            .When(
                context => (decimal)context["amount"] < 1000,
                branch => branch.Activity(new QuickApproveActivity())
            )
            .When(
                context => (decimal)context["amount"] >= 1000 && (decimal)context["amount"] < 5000,
                branch => branch.Activity(new ManagerApprovalActivity())
            )
            .Otherwise(
                branch => branch.Activity(new DirectorApprovalActivity())
            );
    })
    .Activity(new NotifyApprovalActivity())
    .Build();
```

Semantic equivalent:
```
EvaluateExpense → XOR-split → 
  [amount<1000: QuickApprove || 1000≤amount<5000: ManagerApproval || amount≥5000: DirectorApproval] → 
  XOR-join → NotifyApproval
```

Only ONE branch executes based on the evaluated conditions. All branches then merge before proceeding.

### Example 4: Nested Parallel & Sequential

```csharp
var workflow = new ActivityWorkflowBuilder("data-processing")
    .Activity(new FetchDataActivity())
    .Fork(parallel =>
    {
        parallel
            .Branch("validation-pipeline", validate =>
            {
                validate
                    .Activity(new ValidateSchemaActivity())
                    .Activity(new ValidateDataTypesActivity());
            })
            .Branch("enrichment-pipeline", enrich =>
            {
                enrich
                    .Activity(new FetchGeoActivity())
                    .Activity(new FetchMetadataActivity());
            })
            .Branch("cleanup-pipeline", cleanup =>
            {
                cleanup
                    .Activity(new RemoveDuplicatesActivity())
                    .Activity(new NormalizeFormatsActivity());
            });
    })
    .Decision("quality-check", decision =>
    {
        decision
            .When(
                ctx => (double)ctx["quality_score"] > 0.9,
                branch => branch.Activity(new PublishDataActivity())
            )
            .Otherwise(
                branch => branch.Activity(new RejectionActivity())
            );
    })
    .Build();
```

This example demonstrates:
- Parallel branches with internal sequential steps
- Decision point after synchronization
- Nested control flow structures

### Example 5: Complex Multi-Path Workflow

```csharp
var workflow = new ActivityWorkflowBuilder("api-request-processing")
    .Activity(new ParseRequestActivity())
    .Decision("request-type", decision =>
    {
        decision
            .When(
                ctx => ctx["type"] as string == "GET",
                branch => branch
                    .Activity(new FetchDataActivity())
                    .Activity(new FormatResponseActivity())
            )
            .When(
                ctx => ctx["type"] as string == "POST",
                branch => branch
                    .Activity(new ValidatePayloadActivity())
                    .Fork(parallel =>
                    {
                        parallel
                            .Branch("save-primary", save =>
                            {
                                save.Activity(new SaveToPrimaryDbActivity());
                            })
                            .Branch("save-cache", cache =>
                            {
                                cache.Activity(new SaveToCacheActivity());
                            });
                    })
                    .Activity(new SendAcknowledgmentActivity())
            );
    })
    .Activity(new LogResponseActivity())
    .Build();
```

This pattern demonstrates:
- Initial decision based on request type
- Different sequential paths for GET vs POST
- Parallel operations within the POST branch
- Final logging step after all alternatives merge

### Example 6: With Custom Start/End Activities

```csharp
public class CustomStartActivity : Activity
{
    public override Task<TokenData> Execute()
    {
        Console.WriteLine("Workflow Started!");
        return Task.FromResult(new TokenData());
    }
}

public class CustomEndActivity : Activity
{
    public override Task<TokenData> Execute()
    {
        Console.WriteLine("Workflow Completed Successfully!");
        return Task.FromResult(new TokenData());
    }
}

var workflow = new ActivityWorkflowBuilder("custom-workflow")
    .WithStartActivity(new CustomStartActivity())
    .Activity(new MyBusinessActivity())
    .WithEndActivity(new CustomEndActivity())
    .Build();
```

---

## Key Design Benefits

| Benefit | Description |
|---------|-------------|
| **Abstraction** | Activities hide Petri net internal details |
| **Readability** | Fluent API reads like business process description |
| **Type Safety** | Compiler validates method chains and activity types |
| **Composability** | Activities and builders can be nested and combined |
| **Reusability** | Activities defined once, used in any workflow |
| **Testability** | Activities testable independently without engine |
| **Extensibility** | Custom activities extend without framework changes |
| **Semantics** | Full van der Aalst WF-net semantics maintained |

---

## Activity Implementation Pattern

```csharp
public class ValidateOrderActivity : Activity
{
    public override async Task<TokenData> Execute()
    {
        // Get incoming token data
        var incomingData = GetIncomingToken();
        var orderId = incomingData?.Data["orderId"] as string;
        
        // Access workflow context
        var context = GetContext();
        var logger = context.ServiceProvider
            .GetRequiredService<ILogger<ValidateOrderActivity>>();
        
        // Execute business logic
        logger.LogInformation($"Validating order {orderId}");
        
        // Return output token data
        var result = new TokenData();
        result.SetValue("orderId", orderId);
        result.SetValue("validated", true);
        
        context.ExecutionLog.Add($"Order {orderId} validated successfully");
        
        return result;
    }
}
```

---

## Implicit Start/End Pattern

The builder automatically manages source and sink places:

```csharp
// Implicit source place created in constructor
var workflow = new ActivityWorkflowBuilder("my-workflow")
    .Activity(firstActivity)
    // ... more activities ...
    .Build(); // Implicit sink place created if not already present

// Explicit source/sink (optional, for clarity)
var workflow2 = new ActivityWorkflowBuilder("explicit-workflow")
    .Start() // No-op, already created
    .Activity(firstActivity)
    // ... more activities ...
    .End() // Marks explicit end
    .Build();
```

Both patterns produce identical WF-nets with:
- Unique source place (SourcePlace) with no incoming arcs
- Unique sink place (SinkPlace) with no outgoing arcs
- Token starts in source, must reach sink for proper completion
