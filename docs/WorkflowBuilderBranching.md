# WorkflowBuilder with Parallel and Conditional Branching

## Challenge

The sequential `.Step()` API doesn't capture branching:

```csharp
// This works for linear workflows
workflow.Step("A").Step("B").Step("C")

// But what about AND-split (parallel)?
// Or XOR-split (conditional)?
```

---

## Approach 1: Branch Builders (Recommended)

Return a specialized builder for parallel/conditional sections:

```csharp
public class WorkflowBuilder
{
    private string _currentPlace;
    private readonly List<string> _placesToMerge = new();

    /// <summary>
    /// Define parallel branches (AND-split).
    /// All branches execute concurrently; join waits for all to complete.
    /// </summary>
    public WorkflowBuilder Parallel(
        string branchName,
        Action<ParallelBranchBuilder> defineBranches)
    {
        var splitPlace = $"{branchName}_parallel_start";
        var mergePlace = $"{branchName}_parallel_merge";
        
        _netBuilder
            .WithPlace(splitPlace)
            .WithPlace(mergePlace)
            .WithArc(_currentPlace, splitPlace);
        
        var branchBuilder = new ParallelBranchBuilder(_netBuilder, splitPlace, mergePlace);
        defineBranches(branchBuilder);
        
        _currentPlace = mergePlace;
        return this;
    }

    /// <summary>
    /// Define conditional branches (XOR-split).
    /// Only ONE branch executes based on conditions; simple merge after.
    /// </summary>
    public WorkflowBuilder Decision(
        string decisionName,
        Action<DecisionBranchBuilder> defineBranches)
    {
        var decisionPlace = $"{decisionName}_decision";
        var mergePlace = $"{decisionName}_merge";
        
        _netBuilder
            .WithPlace(decisionPlace)
            .WithPlace(mergePlace)
            .WithArc(_currentPlace, decisionPlace);
        
        var branchBuilder = new DecisionBranchBuilder(_netBuilder, decisionPlace, mergePlace);
        defineBranches(branchBuilder);
        
        _currentPlace = mergePlace;
        return this;
    }

    /// <summary>Define OR-split (external choice).</summary>
    public WorkflowBuilder MultiChoice(
        string decisionName,
        Action<MultiChoiceBranchBuilder> defineBranches)
    {
        var splitPlace = $"{decisionName}_choice";
        var mergePlace = $"{decisionName}_merge";
        
        _netBuilder
            .WithPlace(splitPlace)
            .WithPlace(mergePlace)
            .WithArc(_currentPlace, splitPlace);
        
        var branchBuilder = new MultiChoiceBranchBuilder(_netBuilder, splitPlace, mergePlace);
        defineBranches(branchBuilder);
        
        _currentPlace = mergePlace;
        return this;
    }
}

/// <summary>Builder for parallel branches (AND-split/AND-join).</summary>
public class ParallelBranchBuilder
{
    private readonly PetriNetBuilder _net;
    private readonly string _splitPlace;
    private readonly string _mergePlace;

    public ParallelBranchBuilder(PetriNetBuilder net, string splitPlace, string mergePlace)
    {
        _net = net;
        _splitPlace = splitPlace;
        _mergePlace = mergePlace;
    }

    /// <summary>Add a parallel branch.</summary>
    public ParallelBranchBuilder Branch(
        string branchName,
        Action<BranchStepBuilder> defineSteps)
    {
        var branchStart = $"{branchName}_start";
        var branchEnd = $"{branchName}_end";
        
        _net
            .WithPlace(branchStart)
            .WithPlace(branchEnd)
            .WithArc(_splitPlace, branchStart);
        
        var stepBuilder = new BranchStepBuilder(_net, branchStart, branchEnd);
        defineSteps(stepBuilder);
        
        // Final arc from branch end to merge (AND-join waits for all)
        _net.WithArc(branchEnd, _mergePlace);
        
        return this;
    }
}

/// <summary>Builder for conditional branches (XOR-split/XOR-join).</summary>
public class DecisionBranchBuilder
{
    private readonly PetriNetBuilder _net;
    private readonly string _decisionPlace;
    private readonly string _mergePlace;

    public DecisionBranchBuilder(PetriNetBuilder net, string decisionPlace, string mergePlace)
    {
        _net = net;
        _decisionPlace = decisionPlace;
        _mergePlace = mergePlace;
    }

    /// <summary>Add a conditional branch (only ONE path executes).</summary>
    public DecisionBranchBuilder When(
        string condition,
        string branchName,
        Action<BranchStepBuilder> defineSteps)
    {
        var branchStart = $"{branchName}_start";
        var branchEnd = $"{branchName}_end";
        
        _net
            .WithPlace(branchStart)
            .WithPlace(branchEnd)
            .WithArc(_decisionPlace, branchStart, condition: condition);
        
        var stepBuilder = new BranchStepBuilder(_net, branchStart, branchEnd);
        defineSteps(stepBuilder);
        
        _net.WithArc(branchEnd, _mergePlace);
        
        return this;
    }

    /// <summary>Default branch (fallback if no conditions match).</summary>
    public DecisionBranchBuilder Otherwise(
        string branchName,
        Action<BranchStepBuilder> defineSteps)
    {
        // Default has no condition
        return When("", branchName, defineSteps);
    }
}

/// <summary>Builder for steps within a branch.</summary>
public class BranchStepBuilder
{
    private readonly PetriNetBuilder _net;
    private string _currentPlace;
    private int _stepCount = 0;

    public BranchStepBuilder(PetriNetBuilder net, string startPlace, string endPlace)
    {
        _net = net;
        _currentPlace = startPlace;
    }

    /// <summary>Add a step within the branch.</summary>
    public BranchStepBuilder Step(
        string stepName,
        Func<WorkflowContext, Task<TransitionResult>> handler)
    {
        var transitionId = $"step_{_stepCount++}";
        var nextPlace = $"{stepName}_done";
        
        _net
            .WithPlace(nextPlace)
            .WithTransition(transitionId, stepName, handler)
            .WithArc(_currentPlace, transitionId)
            .WithArc(transitionId, nextPlace);
        
        _currentPlace = nextPlace;
        return this;
    }

    /// <summary>Complete the branch and return end place.</summary>
    internal string Complete() => _currentPlace;
}

/// <summary>Builder for multi-choice (OR-split/OR-join).</summary>
public class MultiChoiceBranchBuilder
{
    private readonly PetriNetBuilder _net;
    private readonly string _splitPlace;
    private readonly string _mergePlace;

    public MultiChoiceBranchBuilder(PetriNetBuilder net, string splitPlace, string mergePlace)
    {
        _net = net;
        _splitPlace = splitPlace;
        _mergePlace = mergePlace;
    }

    /// <summary>Add a choice (zero or more branches can execute).</summary>
    public MultiChoiceBranchBuilder Option(
        string optionName,
        Action<BranchStepBuilder> defineSteps)
    {
        var branchStart = $"{optionName}_start";
        var branchEnd = $"{optionName}_end";
        
        _net
            .WithPlace(branchStart)
            .WithPlace(branchEnd)
            .WithArc(_splitPlace, branchStart); // No condition = can fire independently
        
        var stepBuilder = new BranchStepBuilder(_net, branchStart, branchEnd);
        defineSteps(stepBuilder);
        
        _net.WithArc(branchEnd, _mergePlace);
        
        return this;
    }
}
```

### Usage Example 1: AND-split (Parallel Processing)

```csharp
var workflow = WorkflowBuilder
    .CreateWorkflow("order-processing", "Order with Parallel Tasks")
    .Step("Validate Order", ValidateAsync)
    .Parallel("Process Order", parallel => parallel
        .Branch("inventory", branch => branch
            .Step("Reserve Inventory", ReserveAsync)
            .Step("Confirm Reservation", ConfirmAsync))
        .Branch("payment", branch => branch
            .Step("Process Payment", PayAsync)
            .Step("Send Receipt", SendReceiptAsync))
        .Branch("notification", branch => branch
            .Step("Send Confirmation Email", EmailAsync)
            .Step("Send SMS", SmsAsync)))
    .Step("Complete Order", CompleteAsync)
    .Build();
```

**Generated Structure:**
```
Validate -> [split] -> (branch1: Reserve, Confirm) \
                    -> (branch2: Pay, Receipt)    -> [join] -> Complete
                    -> (branch3: Email, Sms)     /
```

### Usage Example 2: XOR-split (Conditional)

```csharp
var workflow = WorkflowBuilder
    .CreateWorkflow("approval", "Request Approval")
    .Step("Submit Request", SubmitAsync)
    .Decision("Check Amount", decision => decision
        .When("amount < 1000", "auto-approve", branch => branch
            .Step("Auto Approve", AutoApproveAsync))
        .When("amount >= 1000 && amount < 10000", "manager-review", branch => branch
            .Step("Manager Review", ReviewAsync)
            .Step("Manager Decision", DecideAsync))
        .Otherwise("director-review", branch => branch
            .Step("Director Review", DirectorReviewAsync)
            .Step("Director Decision", DirectorDecideAsync)
            .Step("Board Notification", NotifyBoardAsync)))
    .Step("Send Notification", NotifyAsync)
    .Build();
```

**Generated Structure:**
```
Submit -> [decision] --(amount < 1000)-----------> Auto -> [merge] -> Notify
                     --(1000 <= amount < 10000)-> Mgr -> Decision -> [merge] -> Notify
                     --(else)---------------------> Dir -> Decision -> Board -> [merge] -> Notify
```

### Usage Example 3: OR-split (Multi-Choice)

```csharp
var workflow = WorkflowBuilder
    .CreateWorkflow("document-processing", "Document Review Routes")
    .Step("Receive Document", ReceiveAsync)
    .MultiChoice("Route Document", route => route
        .Option("legal-review", branch => branch
            .Step("Legal Review", LegalReviewAsync))
        .Option("financial-review", branch => branch
            .Step("Financial Review", FinancialReviewAsync))
        .Option("compliance-review", branch => branch
            .Step("Compliance Review", ComplianceReviewAsync)))
    .Step("Archive Document", ArchiveAsync)
    .Build();
```

**Generated Structure:**
```
Receive -> [split] -> (legal option)     \
                   -> (financial option)  -> [merge] -> Archive
                   -> (compliance option)/

Each option can execute 0 or 1 times; merge fires when at least one completes.
```

### Usage Example 4: Nested Branching

```csharp
var workflow = WorkflowBuilder
    .CreateWorkflow("complex-workflow", "Nested Branches")
    .Step("Start")
    .Parallel("Main Process", parallel => parallel
        .Branch("path-a", branch => branch
            .Step("A1")
            .Decision("A Decision", decision => decision
                .When("x > 10", "a-high", b => b.Step("A High"))
                .Otherwise("a-low", b => b.Step("A Low"))))
        .Branch("path-b", branch => branch
            .Step("B1")
            .Step("B2")))
    .Step("Final Step")
    .Build();
```

---

## Approach 2: Fluent Syntax with Nesting (Alternative)

Less code, more compact:

```csharp
workflow
    .Step("A")
    .SplitParallel(
        ("branch1", b => b.Step("B1").Step("B2")),
        ("branch2", b => b.Step("C1").Step("C2")))
    .Step("D")
    .Merge()
```

But less readable for complex scenarios.

---

## Approach 3: Graph-Based (Most Explicit)

For maximum control, users can drop to `PetriNetBuilder`:

```csharp
// Hybrid: use WorkflowBuilder for sequences, drop to PetriNetBuilder for complex structures
var net = PetriNetBuilder
    .Create("complex", "Complex Workflow")
    .AsSource("start")
    .WithSequence("start", 
        ("step1", "Step 1"),
        ("step2", "Step 2"))
    // Custom branching
    .WithParallelPattern("step2_done", "final_merge", "branch_a", "branch_b", "branch_c")
    .AsSink("end")
    .Build();
```

---

## Design Comparison

| Approach | Readability | Complexity | Nesting | Use Case |
|----------|-------------|-----------|---------|----------|
| **Branch Builders** | ⭐⭐⭐⭐ | Medium | Good | Business workflows, moderate complexity |
| **Fluent DSL** | ⭐⭐⭐ | Low | Limited | Simple to medium workflows |
| **PetriNetBuilder** | ⭐⭐ | High | Unlimited | Experts, complex/unusual patterns |
| **Hybrid** | ⭐⭐⭐⭐ | Medium | Good | Mix simple + complex sections |

---

## Key Design Decisions

1. **Separate builders per branching type:**
   - `ParallelBranchBuilder` for AND
   - `DecisionBranchBuilder` for XOR
   - `MultiChoiceBranchBuilder` for OR
   - Each encapsulates join semantics

2. **Return to main builder:**
   - After `.Parallel()`, `.Decision()`, or `.MultiChoice()`, control returns to `WorkflowBuilder`
   - Chain more steps after branching

3. **Condition syntax:**
   - Conditions are strings (evaluated at runtime)
   - Could be C# expressions, JavaScript, or custom DSL

4. **Nested branching support:**
   - Each `BranchStepBuilder` can contain `.Decision()` or `.Parallel()`
   - Arbitrary nesting depth

---

## Questions for Refinement

1. Should we support **looping** (while, repeat-until)?
2. **Named branches** or auto-generated IDs?
3. Should conditions be **strongly typed** (Func<Context, bool>) or **strings**?
4. How should **error paths** work? (compensate, retry, escalate)
5. **Timeouts** on individual steps or branch-level?
