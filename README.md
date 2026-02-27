# VibeWorkflow - Colored Petri Net Implementation

A .NET 10 implementation of colored Petri nets based on van der Aalst's workflow-nets approach.

## Project Structure

```
VibeWorkflow/
├── src/
│   └── VibeWorkflow.PetriNet/      # Core Petri net library
├── tests/
│   └── VibeWorkflow.PetriNet.Tests/ # Unit tests (xUnit + FluentAssertions)
└── docs/
    ├── ClassDesign.md               # Comprehensive UML class design
    └── examples/                    # Example workflows
```

## VibeWorkflow.PetriNet Library

### Features Implemented ✅

- **Core Petri Net Elements**
  - `Node` - Abstract base for places and transitions
  - `Place` subtypes: `NormalPlace`, `SourcePlace`, `SinkPlace`, `ImplicitPlace`
  - `Transition` subtypes: `AutomaticTransition`, `ManualTransition`, `TimedTransition`, `MessageTransition`, `SubWorkflowTransition`
  - `Arc` subtypes: `NormalArc`, `InhibitorArc`, `ResetArc`, `ReadArc`

- **Colored Tokens**
  - `Token` - Carries unique ID and data payload
  - `TokenData` - Type-safe key-value storage with optional type name
  - Token movement tracking (CurrentPlace, CreatedAt, UpdatedAt)

- **Arc Guards**
  - Lambda-based guards: `Func<IDictionary<string, object>, bool>`
  - String-based conditions (for YAML workflows - not yet implemented)
  - Conditional routing for XOR-splits

- **Petri Net Operations**
  - Add/remove places, transitions, and arcs
  - Token manipulation (add, remove, clear)
  - Transition firing with enablement checks
  - Marking (token distribution) get/set
  - Basic structural validation

### Test Coverage

**44 passing tests** covering:
- TokenData operations (get/set, type conversion, cloning)
- Place token management (add, remove, capacity limits)
- Place subtypes (Source/Sink detection, type filtering)
- Petri net construction (add nodes, arcs)
- Arc validation (must connect Place↔Transition)
- Transition enablement and firing
- Marking operations
- Structural validation

## Getting Started

### Prerequisites

- .NET 10 SDK installed
- C# 10 or higher

### Build

```bash
dotnet build
```

### Run Tests

```bash
dotnet test
```

All 44 tests should pass.

### Basic Usage

```csharp
using VibeWorkflow.PetriNet;

// Create a Petri net
var net = new PetriNet { Name = "Simple Workflow" };

// Add places
var p1 = net.AddPlace<NormalPlace>("start", initialTokens: 1);
var p2 = net.AddPlace<NormalPlace>("end");

// Add transition
var t1 = net.AddTransition<AutomaticTransition>("process");

// Connect with arcs
net.AddArc<NormalArc>(p1, t1);  // Place → Transition
net.AddArc<NormalArc>(t1, p2);  // Transition → Place

// Check if transition is enabled
if (t1.IsEnabled())
{
    // Fire transition (moves token from p1 to p2)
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
