# VibeWorkflow

A .NET 10 workflow engine built on Petri net theory, providing a clean activity-based API for defining and executing complex workflows with support for sequential, parallel, and conditional execution patterns.

## Features

- **Activity-Based Workflows**: Define workflows using custom activities (not Petri net primitives)
- **Parallel Execution**: Fork/join pattern for concurrent operations
- **Conditional Routing**: Decision points with guard-based branching
- **Token Data Flow**: Workflow state flows through activities as typed token data
- **Execution Logging**: Built-in activity execution tracing
- **WF-net Semantics**: Based on van der Aalst's workflow-nets theory
- **Type Safe**: Strongly typed C# API with compile-time safety

## Quick Start

### 1. Define Activities

```csharp
using VibeWorkflow.WorkflowNet;
using VibeWorkflow.PetriNet;

public class ValidateOrderActivity : Activity
{
    public override async Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var orderId = token.Data["orderId"];
        
        Log($"Validating order: {orderId}");
        
        // Validation logic here
        var isValid = await ValidateAsync(orderId);
        
        var result = new TokenData();
        result.SetValue("orderId", orderId);
        result.SetValue("isValid", isValid);
        return result;
    }
}

public class ProcessPaymentActivity : Activity
{
    public override async Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var orderId = token.Data["orderId"];
        
        Log($"Processing payment for order: {orderId}");
        
        // Payment processing logic
        await ProcessPaymentAsync(orderId);
        
        var result = new TokenData();
        result.SetValue("orderId", orderId);
        result.SetValue("paymentProcessed", true);
        return result;
    }
}
```

### 2. Build Workflow

```csharp
var workflow = new ActivityWorkflowBuilder("order-workflow")
    .Start()
    .Activity(new ValidateOrderActivity())
    .Decision("validation-result", decision => decision
        .Then(ctx => ctx.TryGetValue("isValid", out var valid) && (bool)valid,
            validBranch => validBranch
                .Activity(new ProcessPaymentActivity())
                .Activity(new ShipOrderActivity()))
        .Else(invalidBranch => invalidBranch
            .Activity(new NotifyCustomerActivity()))
    )
    .End()
    .Build();
```

### 3. Execute Workflow

```csharp
var engine = new WorkflowEngine();

var initialData = new Dictionary<string, object>
{
    ["orderId"] = "ORD-12345",
    ["customerId"] = "CUST-001"
};

var instance = engine.CreateInstance(workflow, null, initialData);
await engine.ExecuteToCompletion(instance);

// Check results
Console.WriteLine($"Status: {instance.Status}");
Console.WriteLine($"Execution Log:\n{string.Join("\n", instance.ExecutionLog)}");
```

## Workflow Patterns

### Sequential

```csharp
.Start()
.Activity(new StepOne())
.Activity(new StepTwo())
.Activity(new StepThree())
.End()
```

### Parallel (Fork/Join)

```csharp
.Start()
.Fork(fork => fork
    .Branch(b => b.Activity(new TaskA()))
    .Branch(b => b.Activity(new TaskB()))
    .Branch(b => b.Activity(new TaskC()))
)
.Activity(new MergeResults())  // Waits for all branches
.End()
```

### Conditional (Decision)

```csharp
.Start()
.Activity(new EvaluateData())
.Decision("check-condition", decision => decision
    .Then(ctx => SomeCondition(ctx),
        thenBranch => thenBranch.Activity(new HandleTrue()))
    .Else(elseBranch => elseBranch.Activity(new HandleFalse()))
)
.End()
```

## Project Structure

```
VibeWorkflow/
├── src/
│   ├── VibeWorkflow.PetriNet/      # Core Petri net engine (implementation detail)
│   └── VibeWorkflow.WorkflowNet/   # Workflow abstractions (public API)
│       ├── Activity.cs              # Activity base class
│       ├── ActivityWorkflowBuilder.cs  # Workflow definition API
│       └── WorkflowEngine.cs        # Execution engine
├── tests/
│   ├── VibeWorkflow.PetriNet.Tests/     # 52 tests (Petri net internals)
│   └── VibeWorkflow.WorkflowNet.Tests/  # 24 tests (Workflow API)
│       ├── ActivityWorkflowBuilderTests.cs  # Builder patterns
│       └── WorkflowEngineTests.cs          # Execution scenarios
└── docs/
    ├── GettingStarted.md           # Tutorial and examples
    ├── API-Reference.md            # Complete API documentation
    ├── SEMANTICS.md                # WF-net theory cross-reference
    └── examples/
        └── ParallelRestApiWorkflow.cs  # REST API workflow example
```

## Build & Test

### Prerequisites

- .NET 10 SDK
- C# 10 or higher

### Build

```bash
dotnet build
```

### Run Tests

```bash
dotnet test
```

**76 tests** covering:
- Petri net internals (52 tests)
- Activity workflow builder patterns (15 tests)
- Workflow engine execution (9 tests)

## Documentation

- **[Getting Started](docs/GettingStarted.md)** - Tutorial with examples
- **[API Reference](docs/API-Reference.md)** - Complete API documentation
- **[Semantics](SEMANTICS.md)** - WF-net theory and implementation mapping
- **[Example: Parallel REST API Workflow](docs/examples/ParallelRestApiWorkflow.cs)** - Real-world scenario

## Theoretical Foundation

VibeWorkflow implements **Workflow-nets (WF-nets)** as defined by W.M.P. van der Aalst in:
- "Modelling and analysing workflow using a Petri-net based approach" (1994)
- "The Application of Petri Nets to Workflow Management" (1998)

Key concepts:
- **Transition Enabling**: All input places must have tokens
- **Transition Firing**: Consume input tokens, execute activity, produce output tokens
- **Token Data**: Colored tokens carry workflow state (TokenData)
- **WF-net Structure**: Single source place, single sink place, strong connectivity
- **Soundness**: Workflows can always complete without deadlock

See [SEMANTICS.md](SEMANTICS.md) for detailed cross-reference between implementation and theory.

## License

[Your license here]

## Contributing

[Your contribution guidelines here]
    net.FireTransition(t1);
}

Console.WriteLine($"p1 tokens: {p1.TokenCount}"); // 0
Console.WriteLine($"p2 tokens: {p2.TokenCount}"); // 1
```

### Using Colored Tokens

```csharp
// Create token with data
var token = new Token("OrderToken");
token.Data.SetValue("orderId", "ORD-12345");
token.Data.SetValue("amount", 99.99m);
token.Data.SetValue("customer", "Alice");

// Add to place
place.AddToken(token);

// Query tokens by type
var orderTokens = place.GetTokensOfType("OrderToken");

// Filter tokens by data
var highValueOrders = place.GetTokensWhere(t => 
    t.Data.TryGetValue<decimal>("amount", out var amt) && amt > 100);
```

### Using Arc Guards

```csharp
var net = new PetriNet();
var validate = net.AddTransition<AutomaticTransition>("validate");
var approved = net.AddPlace<NormalPlace>("approved");
var rejected = net.AddPlace<NormalPlace>("rejected");

// Add conditional arcs using lambda guards
var approvalArc = net.AddArc<NormalArc>(validate, approved);
approvalArc.Guard = ctx => 
    ctx.TryGetValue("score", out int score) && score > 700;

var rejectionArc = net.AddArc<NormalArc>(validate, rejected);
rejectionArc.Guard = ctx => 
    ctx.TryGetValue("score", out int score) && score <= 700;
```

## Architecture Highlights

### Type Hierarchies Over Enums

Instead of using enums with type discriminators, we use class hierarchies:

```csharp
// ✅ Type-safe, extensible
public abstract class Place : Node { ... }
public class NormalPlace : Place { ... }
public class SourcePlace : Place { ... }

// ❌ NOT using this approach
public class Place {
    public PlaceType Type { get; set; } // enum
}
```

**Benefits:**
- Compile-time type safety
- Behavior encapsulation in subclasses
- Open/Closed Principle (extensible without modification)
- No switch statements

### Internal Mutable Collections

Collections use internal mutable lists with read-only public exposure:

```csharp
private readonly List<Place> _places = new();
public IReadOnlyList<Place> Places => _places.AsReadOnly();
```

This ensures proper encapsulation while maintaining performance.

### Colored Token Data

Tokens carry arbitrary typed data in a flexible key-value store:

```csharp
public class TokenData {
    private readonly Dictionary<string, object> _properties;
    
    public T GetValue<T>(string key) { /* type-safe access */ }
    public void SetValue(string key, object value) { /* ... */ }
}
```

## What's Next

- [ ] Implement WorkflowNet specialization
- [ ] Implement soundness verification engine
- [ ] Implement workflow engine and state management
- [ ] Implement YAML workflow definition support
- [ ] Create VibeWorkflow.Service project (containerized multi-workflow service)

## License

MIT

## References

- W.M.P. van der Aalst, "Workflow Verification: Finding Control-Flow Errors Using Petri-Net-Based Techniques"
- W.M.P. van der Aalst, "The Application of Petri Nets to Workflow Management"
