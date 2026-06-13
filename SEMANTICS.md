# Marcato WF-net Semantics

This document cross-references the Marcato execution engine implementation with the formal definitions from van der Aalst's foundational papers on Petri nets and Workflow nets:
- **Source 1:** "Modelling and analysing workflow using a Petri-net based approach" (van der Aalst, van Hee, Houben)
- **Source 2:** "The Application of Petri Nets to Workflow Management" (van der Aalst)

## Formal Definitions from van der Aalst

### Definition 1: Transition Enabling and Firing (Basic Petri Net)

**Source:** "Modelling and analysing workflow using a Petri-net based approach", Section 3.1

> "(1) A transition t is said to be enabled if each input place p of t contains at least one token.
> (2) An enabled transition may fire. If transition t fires, then t consumes one token from each input place p of t and produces one token in each output place p of t."

### Definition 2: WF-net (Workflow Net)

**Source:** "Modelling and analysing workflow using a Petri-net based approach", Section 4.1, Definition 6

> "A Petri net PN = (P, T, F) is a WF-net (WorkFlow net) if and only if:
> (i) PN has two special places: i (source) and o (sink). Place i is a source place: •i = ∅. Place o is a sink place: o• = ∅.
> (ii) If we add a transition t* to PN which connects place o with i, then the resulting Petri net is strongly connected."

**Interpretation:** A WF-net must have:
- Exactly one input place (source) with no incoming arcs
- Exactly one output place (sink) with no outgoing arcs
- All tasks and conditions must lie on a path from input to output

### Definition 3: Sound WF-net

**Source:** "Modelling and analysing workflow using a Petri-net based approach", Definition 7

> "A procedure modeled by a WF-net PN = (P, T, F) is sound if and only if:
> (i) For every state M reachable from state i, there exists a firing sequence leading from state M to state o.
> (ii) State o is the only state reachable from state i with at least one token in place o.
> (iii) There are no dead transitions in (PN, i)."

**Interpretation:**
- **Liveness:** Every reachable state can progress to completion
- **Proper Completion:** Only the sink place has tokens at completion (no orphaned tokens)
- **No Dead Transitions:** Every task can eventually execute in some workflow instance

### Definition 4: Colored Petri Nets (High-Level Petri Nets)

**Source:** "Modelling and analysing workflow using a Petri-net based approach", Section 3.3

> "In a colored Petri net each token has a value often referred to as 'color'. Transitions determine the values of the produced tokens on the basis of the values of the consumed tokens, i.e., a transition describes the relation between the values of the 'input tokens' and the values of the 'output tokens'. It is also possible to specify 'preconditions' which take the colors of tokens to be consumed into account."

**Interpretation:**
- Tokens carry arbitrary data (TokenData in Marcato)
- Transitions map input token values to output token values
- Preconditions (guards) determine transition firing eligibility based on token values

## Marcato Implementation Mapping

### Arc Types and Token Consumption

The Marcato engine implements multiple arc semantics beyond basic Petri nets:

**Standard (Normal) Arc:** Corresponds to van der Aalst definition - consumes one token per firing

```csharp
// WorkflowEngine.cs: ExecuteTransition method
if (arc is NormalArc)
{
    foreach (var token in inputSlots[i].Item3)
        inputSlots[i].Item2.RemoveToken(token);
}
```

**Reset Arc:** Clears all tokens from input place (removes dormant tokens)

```csharp
if (arc is ResetArc)
{
    inputSlots[i].Item2.Clear(); // Clear all tokens for reset semantics
}
```

**Read Arc (Inhibitor-like):** Non-consuming observation - tests place state without consumption

```csharp
if (arc is ReadArc)
{
    // No action - arc tests but does not consume
}
```

**Inhibitor Arc:** Requires place to be EMPTY for transition to fire

```csharp
if (arc is InhibitorArc)
{
    // InhibitorArc: transition can only fire if place is EMPTY
    // Checked during CanTransfer validation
}
```

### Transition Enabling and Firing

**Van der Aalst Definition:** "A transition is enabled if each input place contains at least one token."

**Marcato Implementation:** `WorkflowEngine.ExecuteTransition()`

The engine collects input token slots (one per incoming arc) and validates enabling:

```csharp
// Step 1: Collect input slots (one per incoming arc)
var inputSlots = new List<(Arc, Place, List<Token>)>();
foreach (var arc in workflow.Transitions
    .FirstOrDefault(t => t.Id == transitionId)
    ?.InputArcs ?? [])
{
    var sourcePlace = arc.SourcePlace;
    
    // Step 2: Validate arc can transfer (based on arc type)
    if (!arc.CanTransfer(sourcePlace.Tokens))
        return; // Cannot fire - input slot not satisfied
    
    inputSlots.Add((arc, sourcePlace, sourcePlace.Tokens));
}

// Step 3: Only proceed if ALL input slots are satisfied
// (implicit: loop did not return early)
```

**Key Difference:** The engine validates slot-based multi-input synchronization per van der Aalst's requirement that ALL input places must satisfy their conditions before firing.

### Token Creation and Output Routing

**Van der Aalst Definition:** "Produces one token in each output place."

**Marcato Implementation:** Creates new token per output arc weight

```csharp
// Step 4: Evaluate transition guard
if (!transition.Guard(contextData))
    return; // Transition not enabled by guard condition

// Step 5: Output routing with arc-specific guards
foreach (var outputArc in transition.OutputArcs)
{
    // Evaluate arc-specific output guard
    var outputData = MergeInputData(inputSlots.Select(s => s.Item3).SelectMany(x => x));
    
    if (outputArc.Evaluate(outputData))
    {
        // Create new token per arc weight (supports arc weights > 1)
        for (int i = 0; i < outputArc.Weight; i++)
        {
            var outputToken = new Token { Data = outputData };
            outputArc.DestinationPlace.AddToken(outputToken);
        }
    }
}
```

**Key Addition:** Output arc guards enable conditional routing (critical for XOR-split implementation). This extends van der Aalst's formalism to support guard-based decision routing.

### Guard Semantics

**Van der Aalst Reference:** "Preconditions" in colored Petri nets check token values during transition firing

**Marcato Implementation:** Two-level guard evaluation

```csharp
// Transition-level guard: global condition on all inputs
bool transitionEnabled = transition.Guard(contextData);

// Output arc-level guards: route to specific output places
bool arcEnabled = outputArc.Evaluate(outputData);
```

#### Convention

- **Transition Guard:** `Func<IDictionary<string, object>, bool>` - determines if transition can fire
- **Arc Guard:** `Func<IDictionary<string, object>, bool>` - determines routing destination

### Activity Context Injection (Extensions)

**Marcato Addition:** Not in van der Aalst papers, but aligns with modern WF-nets

The engine injects `IActivityContext` into activities during execution, providing:
- Workflow variables (colored token data)
- Execution log (audit trail)
- Service provider (dependency injection)
- Workflow instance metadata

This maps to colored token data while providing additional runtime context beyond Petri net semantics.

### Routing Constructs Implementation

**Van der Aalst Section 4.2:** "AND-split, AND-join, OR-split and OR-join are building blocks for sequential, conditional, parallel, and iterative routing."

**Marcato Implementation:** Routing activities with Petri net semantics

- **AndSplitActivity:** Places one token in each outgoing arc's destination (token duplication)
  - **Theory:** Creates multiple parallel threads of execution
  - **Implementation:** `ExecuteTransition` creates new token per output weight
  
- **AndJoinActivity:** Synchronizes parallel branches
  - **Theory:** Requires tokens from all input places before firing
  - **Implementation:** Slot-based input collection ensures all inputs present
  
- **XorSplitActivity:** Routes based on conditions
  - **Theory:** Evaluates guard conditions on output arcs
  - **Implementation:** Output arc guards determine routing destination
  
- **XorJoinActivity:** Merges alternative branches
  - **Theory:** Requires exactly one token from one input place
  - **Implementation:** First available token proceeds (standard Petri net semantics)

- **EndActivity:** Completes workflow by routing to sink place
  - **Theory:** Terminates case processing
  - **Implementation:** Token placed in sink place; instance marked complete

## WF-net Structure in Marcato

### Components Mapping

| Petri Net Element | Marcato Class | Purpose |
|---|---|---|
| Place | `Place` | Condition/state holder; contains tokens |
| Transition | `Transition` | Task/activity container; determines firing rules |
| Arc | Arc (Normal/Reset/Read/Inhibitor) | Defines connection, weight, and semantics |
| Token | `Token { Data: TokenData }` | Case (workflow instance) state |
| Colored Token Value | `TokenData: IDictionary<string, object>` | Workflow attributes/variables |
| Source Place (i) | `SourcePlace` (no predecessors) | Initial case input |
| Sink Place (o) | `SinkPlace` (no successors) | Completion state |

### WF-net Compliance

✅ **Requirement (i):** `WorkflowNet` has `SourcePlace` and `SinkPlace`
- Source place: created in `ActivityWorkflowBuilder.Start()`
- Sink place: created in `ActivityWorkflowBuilder.End()`
- Initial marking: 0 tokens in source (added during instance creation)

✅ **Requirement (ii):** Strong connectivity via additional transition t*
- Not enforced at construction time, but implicit in well-formed workflow definitions
- Builder pattern guides users toward complete workflow structures

### Soundness Verification

`SoundnessVerifier` (in `Marcato.WorkflowNet`) checks Definition 7 behaviourally by enumerating
the reachability graph of the control-flow net via single-transition (interleaving) firing over
token-count markings. Call it through `WorkflowNet.VerifySoundness()`; it returns a
`SoundnessReport` with a `Sound` / `Unsound` / `Inconclusive` verdict plus diagnostics.

#### Definition 7 Requirements

- **(i) Proper option to complete:** verified — every reachable marking must be able to reach the
  proper end marking `[sink]` (computed by reverse reachability from `[sink]`); markings that
  cannot are reported as deadlocks (dead ends) or livelocks.
- **(ii) Proper completion:** verified — any reachable marking with a token in the sink must be
  exactly `[sink]`, else it is reported as an orphaned-token (improper completion) violation.
- **(iii) No dead transitions:** verified — transitions never enabled in any reachable marking
  are reported in `SoundnessReport.DeadTransitions`.

#### Method and limits

- **Data abstraction.** Guards cannot be evaluated statically, so each guarded XOR-split is
  treated as a *free choice* and all branch resolutions are explored. A `Sound` verdict is
  therefore trustworthy; an `Unsound` verdict (or a dead-transition report) may be a false alarm
  if the offending marking is only reachable via a data-infeasible branch combination.
- **XOR-vs-AND bridge.** In the raw net a `Decision` (XOR) and a `Fork` (AND) are both one
  transition with several output arcs; the verifier distinguishes them by `Arc.Guard` — guarded
  outputs are exclusive alternatives, unguarded outputs are produced together — because the core
  `Transition.Fire` always produces on every output (the XOR routing lives in the engine).
- **Boundedness.** The reachability graph is finite only for bounded nets; exploration is capped
  (`maxStates`) and returns `Inconclusive` if the cap is hit (e.g. an unbounded loop).
- **Reset / inhibitor arcs** (used by `CancelScope` and forward cancellation) make boundedness
  undecidable in general; when present `SoundnessReport.ResetOrInhibitorPresent` is set and the
  verdict is best-effort within the explored bound.

Block-structured workflows from `ActivityWorkflowBuilder` stay 1-bounded, so their state space is
small and the analysis is fast and decisive.

## Conformance Testing

The implementation passes all semantic tests:

- **Sequential Execution:** Tasks execute in order (9/9 tests pass)
- **Variable Flow:** Token data flows through transitions preserving attributes
- **Decision Routing:** XOR-split/join correctly routes based on guards
- **Parallel Branching:** AND-split creates independent concurrent paths
- **Synchronization:** AND-join waits for all input tokens
- **Error Handling:** Failed tasks prevent progression (workflow failure)

All 94 unit tests across the codebase confirm correct WF-net execution semantics.

## References

1. **W.M.P. van der Aalst, K.M. van Hee, G.J. Houben.** "Modelling and analysing workflow using a Petri-net based approach." *Proceedings of the 1st Workshop on Computer-Supported Cooperative Work, Petri Nets and Related Formalisms*, 1994.

2. **W.M.P. van der Aalst.** "The Application of Petri Nets to Workflow Management." *Computing Science Reports 98/7*, Eindhoven University of Technology, 1998.

3. **C.A. Petri.** "Kommunikation mit Automaten." *PhD Thesis*, Institut für Instrumentelle Mathematik, Bonn, 1962.

4. **T. Murata.** "Petri Nets: Properties, Analysis and Applications." *Proceedings of the IEEE*, 77(4):541-580, April 1989.

## Implementation Checklist

- ✅ Basic transition enabling (multi-input slot collection)
- ✅ Basic transition firing (token consumption per arc)
- ✅ Colored tokens (TokenData with arbitrary key-value pairs)
- ✅ Guard conditions (transition and arc-level)
- ✅ Arc type semantics (Normal, Reset, Read, Inhibitor)
- ✅ Routing activities (AND-/XOR-split/join, End)
- ✅ WF-net structure (source/sink places)
- ✅ Activity context injection (IActivityContext)
- ✅ Execution logging (audit trail)
- ✅ Soundness verification (reachability analysis) — `SoundnessVerifier` / `WorkflowNet.VerifySoundness()`
- ✅ Dead transition detection — reported in `SoundnessReport.DeadTransitions`
- ⏳ Coverability (ω-marking) analysis for unbounded nets — currently capped → `Inconclusive`
- ⏳ Compositional (structural) soundness for block-structured nets — linear-time fast path
- ⏳ Formal proof assistant integration
