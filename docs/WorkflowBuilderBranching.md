# ActivityWorkflowBuilder - Fork and Decision Patterns

## Overview

The `ActivityWorkflowBuilder` provides specialized builders for parallel (AND-split/join) and conditional (XOR-split/join) branching patterns. These patterns maintain van der Aalst's WF-net semantics while offering an intuitive fluent API.

---

## Parallel Pattern (Fork/AND-split)

### Semantic Definition

```
Activity A → AND-split → [Branch1 || Branch2 || Branch3] → AND-join → Activity B
```

- **AND-split**: Token is duplicated to N output places
- **Parallel execution**: All branches execute concurrently
- **AND-join (synchronization)**: Waits for tokens from ALL branches before proceeding
- Each branch can contain sequential activities or nested control structures

### Implementation

```csharp
public class ForkBuilder
{
    /// <summary>Define a parallel branch</summary>
    public ForkBuilder Branch(string name, Action<BranchBuilder> defineSteps)
    {
        // Creates an independent execution path
        // Token duplicated at AND-split
        return this;
    }

    /// <summary>Optional custom join activity</summary>
    public ForkBuilder DefineJoin(Activity? joinActivity = null)
    {
        // If not specified, uses default AndJoinActivity
        return this;
    }
}

public class BranchBuilder
{
    /// <summary>Add activities to this branch</summary>
    public BranchBuilder Activity(Activity activity) { ... }
    
    /// <summary>Nested decision within branch</summary>
    public BranchBuilder Decision(string name, Action<DecisionBuilder> branches) { ... }
    
    /// <summary>Nested parallel within branch</summary>
    public BranchBuilder Fork(Action<ForkBuilder> branches) { ... }
}
```

### Usage Example 1: Simple Parallel Processing

```csharp
var workflow = new ActivityWorkflowBuilder("parallel-tasks")
    .Activity(new PrepareDataActivity())
    .Fork(parallel =>
    {
        parallel
            .Branch("validation", validate =>
            {
                validate.Activity(new ValidateSchemaActivity());
            })
            .Branch("enrichment", enrich =>
            {
                enrich.Activity(new EnrichDataActivity());
            })
            .Branch("analysis", analyze =>
            {
                analyze.Activity(new AnalyzeQualityActivity());
            });
    })
    .Activity(new FinalizeProcessingActivity())
    .Build();
```

**Petri Net Structure:**
```
PrepareData → AND-split → 
    [validate-place → ValidateSchema → validate-done] 
    [enrich-place → EnrichData → enrich-done]
    [analyze-place → AnalyzeQuality → analyze-done]
    → AND-join(3) → FinalizeProcessing
```

### Usage Example 2: Sequential Steps in Parallel Branches

```csharp
var workflow = new ActivityWorkflowBuilder("complex-parallel")
    .Activity(new StartActivity())
    .Fork(parallel =>
    {
        parallel
            .Branch("path-a", pathA =>
            {
                pathA
                    .Activity(new Step1Activity())
                    .Activity(new Step2Activity())
                    .Activity(new Step3Activity());
            })
            .Branch("path-b", pathB =>
            {
                pathB
                    .Activity(new AltStep1Activity())
                    .Activity(new AltStep2Activity());
            });
    })
    .Activity(new MergeResultsActivity())
    .Build();
```

**Semantic Behavior:**
- Step1 → Step2 → Step3 (sequential in path-a)
- AltStep1 → AltStep2 (sequential in path-b)
- Both paths execute in parallel
- MergeResults only executes after BOTH paths complete

---

## Conditional Pattern (Decision/XOR-split)

### Semantic Definition

```
Activity A → XOR-split → [Branch1 || Branch2 || Branch3] → XOR-join → Activity B
```

- **XOR-split**: Token routed to exactly ONE output place based on guard conditions
- **Exclusive execution**: Only one branch executes
- **XOR-join (simple merge)**: Accepts token from any incoming branch
- Each branch can contain sequential activities or nested control structures

### Implementation

```csharp
public class DecisionBuilder
{
    /// <summary>Conditional branch with guard</summary>
    public DecisionBuilder When(
        Func<IDictionary<string, object>, bool> condition,
        Action<BranchBuilder> defineBranch)
    {
        // Creates guarded arc from decision place to branch
        return this;
    }

    /// <summary>Fallback branch if no conditions match</summary>
    public DecisionBuilder Otherwise(Action<BranchBuilder> defineBranch)
    {
        // Default branch with no guard (always enabled if no other branch taken)
        return this;
    }
}
```

### Usage Example 1: Simple Decision

```csharp
var workflow = new ActivityWorkflowBuilder("approval-decision")
    .Activity(new EvaluateRequestActivity())
    .Decision("approval-level", decision =>
    {
        decision
            .When(
                ctx => (decimal)ctx["amount"] < 1000,
                branch => branch.Activity(new AutoApproveActivity())
            )
            .When(
                ctx => (decimal)ctx["amount"] >= 1000 && (decimal)ctx["amount"] < 10000,
                branch => branch.Activity(new ManagerApprovalActivity())
            )
            .Otherwise(
                branch => branch.Activity(new DirectorApprovalActivity())
            );
    })
    .Activity(new NotifyApplicantActivity())
    .Build();
```

**Petri Net Structure:**
```
EvaluateRequest → XOR-split →
    [amount<1000: auto-approve-place → AutoApprove → auto-done]
    [1000≤amount<10000: manager-place → ManagerApproval → manager-done]
    [otherwise: director-place → DirectorApproval → director-done]
    → XOR-join → NotifyApplicant
```

### Usage Example 2: Sequential Steps in Decision Branches

```csharp
var workflow = new ActivityWorkflowBuilder("conditional-pipeline")
    .Activity(new ClassifyDataActivity())
    .Decision("data-type", decision =>
    {
        decision
            .When(
                ctx => ctx["type"] as string == "json",
                branch => branch
                    .Activity(new ParseJsonActivity())
                    .Activity(new ValidateJsonSchemaActivity())
                    .Activity(new TransformJsonActivity())
            )
            .When(
                ctx => ctx["type"] as string == "xml",
                branch => branch
                    .Activity(new ParseXmlActivity())
                    .Activity(new ValidateXmlSchemaActivity())
                    .Activity(new TransformXmlActivity())
            )
            .Otherwise(
                branch => branch.Activity(new HandleUnknownFormatActivity())
            );
    })
    .Activity(new StoreDataActivity())
    .Build();
```

---

## Nested Patterns

### Example 1: Parallel within Decision

```csharp
var workflow = new ActivityWorkflowBuilder("nested-pattern-1")
    .Activity(new ClassifyRequestActivity())
    .Decision("request-priority", decision =>
    {
        decision
            .When(
                ctx => ctx["priority"] as string == "high",
                branch => branch
                    .Fork(parallel =>
                    {
                        parallel
                            .Branch("notify-manager", mgr =>
                            {
                                mgr.Activity(new NotifyManagerActivity());
                            })
                            .Branch("escalate", esc =>
                            {
                                esc.Activity(new EscalateToDirectorActivity());
                            });
                    })
                    .Activity(new ExpediteProcessingActivity())
            )
            .Otherwise(
                branch => branch.Activity(new NormalProcessingActivity())
            );
    })
    .Build();
```

**Semantic:** High-priority requests trigger parallel notifications AND expedited processing.

### Example 2: Decision within Parallel

```csharp
var workflow = new ActivityWorkflowBuilder("nested-pattern-2")
    .Activity(new ReceiveOrderActivity())
    .Fork(parallel =>
    {
        parallel
            .Branch("payment", payment =>
            {
                payment
                    .Decision("payment-method", method =>
                    {
                        method
                            .When(
                                ctx => ctx["method"] as string == "credit",
                                cc => cc.Activity(new ProcessCreditCardActivity())
                            )
                            .When(
                                ctx => ctx["method"] as string == "paypal",
                                pp => pp.Activity(new ProcessPayPalActivity())
                            );
                    });
            })
            .Branch("inventory", inventory =>
            {
                inventory
                    .Activity(new ReserveInventoryActivity())
                    .Activity(new PrepareShipmentActivity());
            });
    })
    .Activity(new ConfirmOrderActivity())
    .Build();
```

**Semantic:** Payment processing (with method choice) and inventory preparation happen in parallel. Order confirmation waits for both.

---

## Petri Net Semantic Mappings

### AND-split/AND-join (Fork)

```mermaid
graph TD
    A[Activity A] --> Split[AND-split Transition]
    Split --> B1[Branch 1 Place]
    Split --> B2[Branch 2 Place]
    Split --> B3[Branch 3 Place]
    B1 --> T1[Branch 1 Activities]
    B2 --> T2[Branch 2 Activities]
    B3 --> T3[Branch 3 Activities]
    T1 --> E1[Branch 1 End Place]
    T2 --> E2[Branch 2 End Place]
    T3 --> E3[Branch 3 End Place]
    E1 --> Join[AND-join Transition]
    E2 --> Join
    E3 --> Join
    Join --> Next[Activity B]
```

**Key characteristics:**
- AND-split has 1 input arc, N output arcs (each producing a token)
- Each branch has its own place sequence
- AND-join has N input arcs (requires token from each), 1 output arc
- Implements synchronization: waits for ALL branches

### XOR-split/XOR-join (Decision)

```mermaid
graph TD
    A[Activity A] --> Split[XOR-split Place]
    Split -->|guard1| T1[Branch 1 Transition]
    Split -->|guard2| T2[Branch 2 Transition]
    Split -->|otherwise| T3[Branch 3 Transition]
    T1 --> B1[Branch 1 Activities]
    T2 --> B2[Branch 2 Activities]
    T3 --> B3[Branch 3 Activities]
    B1 --> Join[XOR-join Place]
    B2 --> Join
    B3 --> Join
    Join --> Next[Activity B]
```

**Key characteristics:**
- XOR-split is a place with multiple outgoing transitions
- Each transition has a guard condition (arc Evaluate function)
- Only ONE transition fires (first enabled transition with satisfied guard)
- XOR-join is a simple place (accepts token from any branch)
- Implements exclusive choice: exactly one branch executes

---

## Repetition Pattern (While Loop / XOR with Loop-back)

### Semantic Definition

```
Activity A → XOR-split → [Body Executes] → loop-back (while true) OR exit (while false)
```

- **XOR-split (condition check)**: Token routed based on loop condition
- **Loop body execution**: Activities execute sequentially
- **Loop-back arc**: Token returns to condition re-evaluation if condition is true
- **Exit path**: Token leaves loop when condition becomes false
- Loop may execute zero, one, or many times

### Implementation

```csharp
public class RepeatBuilder
{
    /// <summary>Define loop condition and body</summary>
    public RepeatBuilder While(
        Func<IDictionary<string, object>, bool> condition,
        Action<BranchBuilder> defineBody)
    {
        // Creates guarded arcs:
        // - condition true → body execution
        // - condition false → loop exit
        // - body output → back to condition re-evaluation
        return this;
    }
}

public class BranchBuilder
{
    /// <summary>Add a loop within this branch</summary>
    public BranchBuilder Repeat(string repeatId, Action<RepeatBuilder> configure)
    {
        // Allows nesting loops in any branch context
        return this;
    }
}
```

### Usage Example 1: Simple Retry Loop

```csharp
var workflow = new ActivityWorkflowBuilder("retry-operation")
    .Activity(new InitializeAttemptsActivity())
    .Repeat("retry-loop", repeat => repeat
        .While(
            ctx => (int)ctx.GetValueOrDefault("attempts", 0) < 3,
            body => body
                .Activity(new AttemptOperationActivity())
                .Activity(new IncrementAttemptsActivity())
        )
    )
    .Activity(new FinalizeActivity())
    .Build();
```

**Petri Net Structure:**
```
InitializeAttempts → condition-check (XOR-split) →
    [attempts<3: body-place → AttemptOperation → IncrementAttempts → condition-check (loop-back)]
    [attempts≥3: exit-place → FinalizeActivity]
```

### Usage Example 2: Accumulating Loop

```csharp
var workflow = new ActivityWorkflowBuilder("process-items")
    .Activity(new InitializeProcessActivity())
    .Repeat("item-loop", repeat => repeat
        .While(
            ctx => (int)ctx.GetValueOrDefault("itemIndex", 0) < (int)ctx.GetValueOrDefault("itemCount", 0),
            body => body
                .Activity(new FetchItemActivity())
                .Activity(new ProcessItemActivity())
                .Activity(new AppendResultActivity())  // Accumulates in token data
                .Activity(new IncrementIndexActivity())
        )
    )
    .Activity(new CompileResultsActivity())
    .Build();
```

**Semantic:** Iterates through items, processing each and accumulating results in token data.

### Usage Example 3: Nested Loop with Decision

```csharp
var workflow = new ActivityWorkflowBuilder("nested-control-flow")
    .Activity(new InitializeLoopsActivity())
    .Repeat("outer-loop", repeat => repeat
        .While(
            ctx => (int)ctx.GetValueOrDefault("batch", 0) < 5,
            outerBody => outerBody
                .Repeat("inner-loop", innerRepeat => innerRepeat
                    .While(
                        ctx => (int)ctx.GetValueOrDefault("itemInBatch", 0) < 10,
                        innerBody => innerBody
                            .Activity(new ProcessBatchItemActivity())
                            .Activity(new IncrementItemCountActivity())
                    )
                )
                .Activity(new FlushBatchActivity())
                .Activity(new IncrementBatchActivity())
                .Activity(new ResetItemCountActivity())
        )
    )
    .Activity(new CompleteAllBatchesActivity())
    .Build();
```

**Semantic:** Outer loop batches data in groups of 10; inner loop processes items within each batch; nested loops fully characterized.

### Usage Example 4: Loop within Decision

```csharp
var workflow = new ActivityWorkflowBuilder("conditional-retry")
    .Activity(new EvaluateStrategyActivity())
    .Decision("strategy", decision => decision
        .Then(
            ctx => ctx["strategy"] as string == "retry",
            retryBranch => retryBranch
                .Repeat("retry", repeat => repeat
                    .While(
                        ctx => (int)ctx.GetValueOrDefault("attempts", 0) < 5,
                        body => body
                            .Activity(new AttemptActivity())
                            .Activity(new IncrementAttemptsActivity())
                    )
                )
        )
        .Else(skipBranch => skipBranch
            .Activity(new SkipActivity())
        )
    )
    .Build();
```

**Semantic:** Retry strategy conditionally enables loop; skip strategy bypasses loop entirely.

### Usage Example 5: Loop within Fork

```csharp
var workflow = new ActivityWorkflowBuilder("parallel-processing")
    .Activity(new InitializeWorkActivity())
    .Fork(fork => fork
        .Branch("data-branch", dataBranch => dataBranch
            .Repeat("data-loop", repeat => repeat
                .While(
                    ctx => (int)ctx.GetValueOrDefault("dataIndex", 0) < (int)ctx.GetValueOrDefault("dataCount", 0),
                    body => body
                        .Activity(new ProcessDataActivity())
                        .Activity(new IncrementDataIndexActivity())
                )
            )
        )
        .Branch("validation-branch", validationBranch => validationBranch
            .Repeat("validation-loop", repeat => repeat
                .While(
                    ctx => (int)ctx.GetValueOrDefault("validationIndex", 0) < (int)ctx.GetValueOrDefault("validationCount", 0),
                    body => body
                        .Activity(new ValidateItemActivity())
                        .Activity(new IncrementValidationIndexActivity())
                )
            )
        )
    )
    .Activity(new MergeResultsActivity())
    .Build();
```

**Semantic:** Independent loops run in parallel; each branch processes its dataset independently; AND-join waits for both loops to complete.

### Petri Net Representation

```mermaid
graph TD
    A[Activity A] --> Split[Loop Condition<br/>XOR-split]
    Split -->|condition true| Body[Body Start Place]
    Split -->|condition false| Exit[Exit Place]
    Body --> T1[Body Activities]
    T1 --> End[Body End Place]
    End --> Split
    Exit --> Next[Activity B]
```

**Key characteristics:**
- XOR-split evaluates condition on arriving token
- Body executes ONLY if condition is true
- Loop-back arc from body output to XOR-split input
- Exit arc when condition is false
- Condition is re-evaluated after each body iteration
- Loop may execute zero times (if condition false initially)
- Loop exit carries token from final iteration

---

## Guard Condition Evaluation

Guards are evaluated on the workflow context (Variables dictionary):

```csharp
.When(
    ctx => ctx["user_role"] as string == "admin",
    branch => { ... }
)
```

Loop conditions similarly access token data:

```csharp
.While(
    ctx => (int)ctx.GetValueOrDefault("attempts", 0) < 3,
    body => { ... }
)
```

Internally translated to arc guards for loop-back and exit arcs.

---

## Design Benefits

| Pattern | Benefit |
|---------|---------|
| **Nested Builders** | Type-safe, discoverable fluent API |
| **Semantic Clarity** | Fork = parallel, Decision = exclusive, Repeat = loop |
| **Petri Net Mapping** | Direct correspondence to WF-net patterns |
| **Composability** | Arbitrary nesting of patterns (loops in decisions, forks, etc.) |
| **Guard Flexibility** | Lambda expressions for conditions and loop predicates |
| **Implicit Plumbing** | Builder manages places/transitions/arcs |
| **Loop Semantics** | Condition re-evaluation, explicit loop-back, exit path |
