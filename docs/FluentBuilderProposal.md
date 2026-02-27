# Fluent PetriNet Builder Proposal

## Overview

A fluent, method-chaining interface for defining Petri nets and workflows in C#. This enables clean, readable definitions while maintaining type safety.

---

## Core Builder Design

```csharp
/// <summary>
/// Fluent builder for constructing PetriNets with method chaining.
/// </summary>
public class PetriNetBuilder
{
    private readonly string _id;
    private readonly string _name;
    private readonly Dictionary<string, Place> _places = new();
    private readonly Dictionary<string, Transition> _transitions = new();
    private readonly List<(string source, string target, int weight, string? condition)> _arcs = new();
    private string? _sourceId;
    private string? _sinkId;

    /// <summary>Create a new builder for a Petri net.</summary>
    public static PetriNetBuilder Create(string id, string name) 
        => new(id, name);

    private PetriNetBuilder(string id, string name) 
    {
        _id = id;
        _name = name;
    }

    /// <summary>Add a place to the net.</summary>
    public PetriNetBuilder WithPlace(string placeId, string? name = null, int initialTokens = 0, int capacity = int.MaxValue)
    {
        _places[placeId] = new Place 
        { 
            Id = placeId, 
            Name = name ?? placeId,
            TokenCount = initialTokens,
            Capacity = capacity
        };
        return this;
    }

    /// <summary>Add a transition to the net.</summary>
    public PetriNetBuilder WithTransition(string transitionId, string? name = null)
    {
        _transitions[transitionId] = new Transition 
        { 
            Id = transitionId, 
            Name = name ?? transitionId
        };
        return this;
    }

    /// <summary>Add a transition with a handler.</summary>
    public PetriNetBuilder WithTransition<THandler>(string transitionId, string? name = null) 
        where THandler : ITransitionHandler, new()
    {
        _transitions[transitionId] = new Transition 
        { 
            Id = transitionId, 
            Name = name ?? transitionId,
            Handler = new THandler()
        };
        return this;
    }

    /// <summary>Add a transition with an inline handler.</summary>
    public PetriNetBuilder WithTransition(
        string transitionId, 
        Func<WorkflowContext, Task<TransitionResult>> handler,
        string? name = null)
    {
        _transitions[transitionId] = new Transition 
        { 
            Id = transitionId, 
            Name = name ?? transitionId,
            Handler = new AutomaticTransitionHandler { Action = handler }
        };
        return this;
    }

    /// <summary>Connect two nodes with an arc.</summary>
    public PetriNetBuilder WithArc(string from, string to, int weight = 1, string? condition = null)
    {
        _arcs.Add((from, to, weight, condition));
        return this;
    }

    /// <summary>Connect a place to a transition (shorthand).</summary>
    public PetriNetBuilder From(string placeId) => WithArc(placeId, "");

    /// <summary>Connect a transition to a place (shorthand).</summary>
    public PetriNetBuilder To(string placeId) => WithArc("", placeId);

    /// <summary>Set the source (start) place.</summary>
    public PetriNetBuilder AsSource(string placeId)
    {
        _sourceId = placeId;
        WithPlace(placeId, "Source", 1);
        return this;
    }

    /// <summary>Set the sink (end) place.</summary>
    public PetriNetBuilder AsSink(string placeId)
    {
        _sinkId = placeId;
        WithPlace(placeId, "Sink", 0);
        return this;
    }

    /// <summary>Build the PetriNet.</summary>
    public PetriNet Build()
    {
        var net = new PetriNet(_id, _name);
        
        // Add all places
        foreach (var place in _places.Values)
            net.AddPlace(place.Id, place.TokenCount);
        
        // Add all transitions
        foreach (var transition in _transitions.Values)
            net.AddTransition(transition.Id);
        
        // Add all arcs
        foreach (var (from, to, weight, condition) in _arcs)
        {
            var sourceNode = (Node)(object?)_places[from] ?? _transitions[from];
            var targetNode = (Node)(object?)_places[to] ?? _transitions[to];
            net.AddArc(sourceNode, targetNode, weight);
        }

        // Mark source/sink if specified
        if (_sourceId != null)
            net.SourcePlace = net.Places.FirstOrDefault(p => p.Id == _sourceId);
        if (_sinkId != null)
            net.SinkPlace = net.Places.FirstOrDefault(p => p.Id == _sinkId);

        return net;
    }
}
```

---

## Usage Examples

### Example 1: Simple Sequential Workflow

```csharp
// Workflow: Start -> Task1 -> Task2 -> End

var net = PetriNetBuilder
    .Create("simple-workflow", "Simple Workflow")
    .AsSource("start")
    .WithPlace("after-task1")
    .WithPlace("after-task2")
    .AsSink("end")
    .WithTransition("task1", "Execute Task 1")
    .WithTransition("task2", "Execute Task 2")
    .WithArc("start", "task1")
    .WithArc("task1", "after-task1")
    .WithArc("after-task1", "task2")
    .WithArc("task2", "after-task2")
    .WithArc("after-task2", "end")
    .Build();
```

### Example 2: Parallel Split and Join (AND)

```csharp
// Workflow: Start -> Split -> Task1 & Task2 & Task3 -> Join -> End

var net = PetriNetBuilder
    .Create("parallel-workflow", "Parallel Workflow")
    .AsSource("start")
    .WithPlace("parallel-tasks")
    .WithPlace("task1-done")
    .WithPlace("task2-done")
    .WithPlace("task3-done")
    .WithPlace("all-done")
    .AsSink("end")
    .WithTransition("split", "Parallel Split")
    .WithTransition("task1")
    .WithTransition("task2")
    .WithTransition("task3")
    .WithTransition("join", "Synchronization")
    .WithArc("start", "split")
    .WithArc("split", "parallel-tasks", 3) // Creates 3 tokens
    .WithArc("parallel-tasks", "task1")
    .WithArc("parallel-tasks", "task2")
    .WithArc("parallel-tasks", "task3")
    .WithArc("task1", "task1-done")
    .WithArc("task2", "task2-done")
    .WithArc("task3", "task3-done")
    .WithArc("task1-done", "join")
    .WithArc("task2-done", "join")
    .WithArc("task3-done", "join")
    .WithArc("join", "all-done")
    .WithArc("all-done", "end")
    .Build();
```

### Example 3: Exclusive Choice (XOR)

```csharp
// Workflow: Start -> ApprovalAmount? -> ExpensePath or ProcurementPath -> End

var net = PetriNetBuilder
    .Create("approval-workflow", "Approval Decision")
    .AsSource("request")
    .WithPlace("decision-point")
    .WithPlace("expense-approved")
    .WithPlace("procurement-approved")
    .WithPlace("completed")
    .AsSink("end")
    .WithTransition("check-amount", "Check Amount")
    .WithTransition("approve-expense", "Approve Expense", new ExpenseApprovalHandler())
    .WithTransition("approve-procurement", "Approve Procurement", new ProcurementApprovalHandler())
    .WithTransition("finalize", "Finalize")
    .WithArc("request", "check-amount")
    .WithArc("check-amount", "decision-point")
    // Choice arcs with conditions
    .WithArc("decision-point", "approve-expense", condition: "amount < 1000")
    .WithArc("decision-point", "approve-procurement", condition: "amount >= 1000")
    .WithArc("approve-expense", "expense-approved")
    .WithArc("approve-procurement", "procurement-approved")
    .WithArc("expense-approved", "finalize")
    .WithArc("procurement-approved", "finalize")
    .WithArc("finalize", "completed")
    .WithArc("completed", "end")
    .Build();
```

### Example 4: With Stateful Handlers

```csharp
var net = PetriNetBuilder
    .Create("order-workflow", "Order Processing")
    .AsSource("order_placed")
    .WithPlace("inventory_reserved")
    .WithPlace("payment_processed")
    .WithPlace("shipment_scheduled")
    .AsSink("completed")
    .WithTransition<ReserveInventoryHandler>("reserve_inventory")
    .WithTransition<ProcessPaymentHandler>("process_payment")
    .WithTransition<ScheduleShipmentHandler>("schedule_shipment")
    .WithArc("order_placed", "reserve_inventory")
    .WithArc("reserve_inventory", "inventory_reserved")
    .WithArc("inventory_reserved", "process_payment")
    .WithArc("process_payment", "payment_processed")
    .WithArc("payment_processed", "schedule_shipment")
    .WithArc("schedule_shipment", "shipment_scheduled")
    .WithArc("shipment_scheduled", "completed")
    .Build();
```

### Example 5: With Inline Async Handlers

```csharp
var net = PetriNetBuilder
    .Create("notification-workflow", "Send Notifications")
    .AsSource("triggered")
    .WithPlace("sent")
    .AsSink("done")
    .WithTransition(
        "send_email",
        async context => 
        {
            var emailService = context.ServiceProvider.GetRequiredService<IEmailService>();
            var recipient = context.GetVariable<string>("email");
            await emailService.SendAsync(recipient, "Hello!");
            return TransitionResult.Success();
        },
        "Send Email"
    )
    .WithTransition(
        "send_sms",
        async context =>
        {
            var smsService = context.ServiceProvider.GetRequiredService<ISmsService>();
            var phone = context.GetVariable<string>("phone");
            await smsService.SendAsync(phone, "Hello!");
            return TransitionResult.Success();
        },
        "Send SMS"
    )
    .WithArc("triggered", "send_email")
    .WithArc("triggered", "send_sms")
    .WithArc("send_email", "sent")
    .WithArc("send_sms", "sent")
    .WithArc("sent", "done")
    .Build();
```

---

## Extension Methods for Common Patterns

```csharp
public static class PetriNetBuilderExtensions
{
    /// <summary>Add a sequence of transitions with automatic intermediate places.</summary>
    public static PetriNetBuilder WithSequence(
        this PetriNetBuilder builder,
        string fromPlace,
        params (string transitionId, string transitionName)[] transitions)
    {
        var current = fromPlace;
        
        foreach (var (tid, tname) in transitions)
        {
            builder.WithTransition(tid, tname);
            var nextPlace = $"{tid}_done";
            builder.WithPlace(nextPlace);
            builder.WithArc(current, tid).WithArc(tid, nextPlace);
            current = nextPlace;
        }
        
        return builder;
    }

    /// <summary>Add a parallel split and join pattern.</summary>
    public static PetriNetBuilder WithParallelPattern(
        this PetriNetBuilder builder,
        string fromPlace,
        string toPlace,
        params string[] parallelTransitionIds)
    {
        var splitId = $"{fromPlace}_split";
        var mergePlace = $"{fromPlace}_merged";
        
        builder
            .WithTransition(splitId)
            .WithPlace(mergePlace)
            .WithArc(fromPlace, splitId);

        foreach (var tid in parallelTransitionIds)
        {
            var resultPlace = $"{tid}_result";
            builder
                .WithPlace(resultPlace)
                .WithArc(fromPlace, tid)
                .WithArc(tid, resultPlace)
                .WithArc(resultPlace, toPlace);
        }

        return builder;
    }

    /// <summary>Add a decision pattern with guard conditions.</summary>
    public static PetriNetBuilder WithDecision(
        this PetriNetBuilder builder,
        string decisionTransitionId,
        string fromPlace,
        params (string branchTransitionId, string branchName, string condition)[] branches)
    {
        var decisionPlace = $"{decisionTransitionId}_point";
        
        builder
            .WithPlace(decisionPlace)
            .WithTransition(decisionTransitionId)
            .WithArc(fromPlace, decisionTransitionId)
            .WithArc(decisionTransitionId, decisionPlace);

        foreach (var (btid, bname, condition) in branches)
        {
            builder
                .WithTransition(btid, bname)
                .WithArc(decisionPlace, btid, condition: condition);
        }

        return builder;
    }
}
```

## Usage with Extensions

```csharp
var net = PetriNetBuilder
    .Create("approval-workflow", "Approval with Extensions")
    .AsSource("request")
    .AsSink("done")
    .WithSequence("request", 
        ("validate", "Validate Request"),
        ("review", "Review Details"),
        ("approve", "Approve"),
        ("notify", "Send Notification"))
    .Build();
```

---

## WorkflowBuilder (Higher-Level, Business-Oriented)

The `PetriNetBuilder` is low-level (explicit about places and transitions). For business developers, a higher-level `WorkflowBuilder` abstracts away Petri net details:

```csharp
public class WorkflowBuilder
{
    private readonly PetriNetBuilder _netBuilder;
    private string _currentPlace;
    private int _transitionCount = 0;

    public static WorkflowBuilder CreateWorkflow(string id, string name)
        => new(PetriNetBuilder.Create(id, name));

    public WorkflowBuilder Step(
        string name,
        Func<WorkflowContext, Task<TransitionResult>> handler)
    {
        var transitionId = $"step_{_transitionCount++}";
        var nextPlace = $"{transitionId}_done";
        
        _netBuilder
            .WithTransition(transitionId, name, handler)
            .WithPlace(nextPlace)
            .WithArc(_currentPlace, transitionId)
            .WithArc(transitionId, nextPlace);
        
        _currentPlace = nextPlace;
        return this;
    }

    public WorkflowBuilder Parallel(
        string name,
        Action<WorkflowBuilder> defineParallelBranches)
    {
        // Implementation for parallel branches
        return this;
    }

    public WorkflowBuilder Decision(
        string name,
        Action<DecisionBuilder> defineChoices)
    {
        // Implementation for decision branches
        return this;
    }

    public WorkflowNet Build()
    {
        _netBuilder.AsSink(_currentPlace);
        return _netBuilder.Build();
    }
}
```

### Business-Level Usage

```csharp
var workflow = WorkflowBuilder
    .CreateWorkflow("order-processing", "Order Processing")
    .Step("Validate Order", ValidateOrderAsync)
    .Step("Reserve Inventory", ReserveInventoryAsync)
    .Step("Process Payment", ProcessPaymentAsync)
    .Step("Schedule Shipment", ScheduleShipmentAsync)
    .Step("Send Confirmation", SendConfirmationAsync)
    .Build();
```

---

## Design Benefits

| Aspect | Benefit |
|--------|---------|
| **Readability** | Code reads like workflow definition |
| **Type Safety** | Compile-time validation of handler types |
| **Flexibility** | Mix high-level (WorkflowBuilder) and low-level (PetriNetBuilder) |
| **Composability** | Extension methods for common patterns |
| **Discoverability** | IntelliSense guides users through API |
| **Testability** | Easy to construct test workflows |

---

## Comparison: Enum vs Subtype Approach

With the **subtype-based Arc approach** (replacing ArcType enum):

```csharp
public class PetriNetBuilder
{
    // Supporting inhibitor arcs
    public PetriNetBuilder WithInhibitorArc(string from, string to)
    {
        _arcBuilders.Add(new InhibitorArcBuilder(from, to));
        return this;
    }

    // Supporting reset arcs
    public PetriNetBuilder WithResetArc(string from, string to)
    {
        _arcBuilders.Add(new ResetArcBuilder(from, to));
        return this;
    }

    // Supporting read arcs
    public PetriNetBuilder WithReadArc(string from, string to)
    {
        _arcBuilders.Add(new ReadArcBuilder(from, to));
        return this;
    }
}

// Usage
var net = PetriNetBuilder
    .Create("guarded-workflow", "With Guard Conditions")
    .AsSource("start")
    .WithPlace("resource")
    .WithResource(1) // Doesn't consume
    .WithPlace("task_ready")
    .AsSink("end")
    .WithTransition("check_resource")
    .WithTransition("execute_task")
    .WithReadArc("resource", "check_resource")  // Test without consuming
    .WithInhibitorArc("resource", "execute_task", weight: 1)  // Prevent if resource busy
    .WithArc("task_ready", "execute_task")
    .WithArc("execute_task", "end")
    .Build();
```

---

## Questions

1. Do you prefer **method names** like `WithArc()` or shorter alternatives like `Arc()`, `To()`, `From()`?
2. Should we chain **from** and **to** in a single call or separately?
3. For **WorkflowBuilder**, should steps automatically create intermediate places, or should users control that?
4. Should there be **validation** at build time (checks soundness)?
5. Support for **versioning** in the builder?
