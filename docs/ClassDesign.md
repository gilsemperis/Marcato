# VibeWorkflow - UML Class Design

## Overview

This document presents the class design for a C# .NET 10 implementation of Workflow-nets (WF-nets) based on van der Aalst's Petri net approach to workflow management.

## Core Design Principles

1. **Workflow-net Properties**: Implementation enforces WF-net structural requirements (unique source/sink, proper connectivity)
2. **Soundness**: Support for soundness verification (proper completion, option to complete, no dead transitions)
3. **Long-running Workflows**: State persistence and recovery mechanisms
4. **Developer-friendly**: Define workflows in C# code or YAML
5. **Workflow Patterns**: Support for common control-flow patterns (AND/XOR/OR splits and joins)

---

## Package Structure

```
VibeWorkflow.Core
├── Petri Net Foundation
├── Workflow Net Specialization
├── Workflow Engine
├── State Management
└── Definition & Configuration

VibeWorkflow.Service
├── Containerized Service
├── Multi-workflow Orchestration
└── API Layer
```

---

## Core Petri Net Classes

### 1. Fundamental Elements

```mermaid
classDiagram
    class PetriNet {
        +Guid Id
        +string Name
        +IReadOnlyCollection~Place~ Places
        +IReadOnlyCollection~Transition~ Transitions
        +IReadOnlyCollection~Arc~ Arcs
        +Place AddPlace(string id, int initialTokens)
        +Transition AddTransition(string id)
        +Arc AddArc(Node source, Node target, int weight)
        +bool RemovePlace(Place place)
        +bool RemoveTransition(Transition transition)
        +bool IsEnabled(Transition transition)
        +ValidationResult Validate()
    }

    class Node {
        <<abstract>>
        +string Id
        +string Name
        +PetriNet ParentNet
        +IReadOnlyCollection~Arc~ IncomingArcs
        +IReadOnlyCollection~Arc~ OutgoingArcs
    }

    class Place {
        <<abstract>>
        +int TokenCount
        +int Capacity
        +void AddTokens(int count)
        +void RemoveTokens(int count)
        +bool HasTokens()
        +IEnumerable~Token~ GetTokens()
        +bool CanAcceptTokens(int count)*
    }

    class NormalPlace {
        +bool CanAcceptTokens(int count)
    }

    class SourcePlace {
        +bool CanAcceptTokens(int count)
        +bool IsWFNetSource()
    }

    class SinkPlace {
        +bool CanAcceptTokens(int count)
        +bool IsWFNetSink()
    }

    class ImplicitPlace {
        +bool CanAcceptTokens(int count)
        +string PatternContext
    }

    class Transition {
        <<abstract>>
        +ITransitionHandler Handler
        +TimeSpan? Timeout
        +bool IsEnabled()
        +Task~TransitionResult~ FireAsync(WorkflowContext context)*
        +bool Guard(WorkflowContext context)
    }

    class AutomaticTransition {
        +Task~TransitionResult~ FireAsync(WorkflowContext context)
        +bool AutoExecute
    }

    class ManualTransition {
        +Task~TransitionResult~ FireAsync(WorkflowContext context)
        +string RequiredRole
        +Task WaitForUserAction()
    }

    class TimedTransition {
        +Task~TransitionResult~ FireAsync(WorkflowContext context)
        +TimeSpan Delay
        +DateTime? ScheduledTime
    }

    class MessageTransition {
        +Task~TransitionResult~ FireAsync(WorkflowContext context)
        +string MessageType
        +string CorrelationKey
    }

    class SubWorkflowTransition {
        +Task~TransitionResult~ FireAsync(WorkflowContext context)
        +string SubWorkflowId
        +bool WaitForCompletion
    }

    class Arc {
        <<abstract>>
        +Guid Id
        +Node Source
        +Node Target
        +int Weight
        +string? Condition
        +bool Evaluate(WorkflowContext context)
        +bool CanTransfer(Place place)*
        +void Transfer(Place source, Place target, int tokenCount)*
    }

    class NormalArc {
        +bool CanTransfer(Place place)
        +void Transfer(Place source, Place target, int tokenCount)
    }

    class InhibitorArc {
        +bool CanTransfer(Place place)
        +void Transfer(Place source, Place target, int tokenCount)
        +int InhibitorThreshold
    }

    class ResetArc {
        +bool CanTransfer(Place place)
        +void Transfer(Place source, Place target, int tokenCount)
        +bool PreserveTokenData
    }

    class ReadArc {
        +bool CanTransfer(Place place)
        +void Transfer(Place source, Place target, int tokenCount)
        +bool CreateCopy
    }

    class Token {
        +Guid Id
        +Guid WorkflowInstanceId
        +Place CurrentPlace
        +TokenData Data
        +DateTime CreatedAt
        +DateTime? UpdatedAt
    }

    class TokenData {
        +Dictionary~string,object~ Properties
        +string TypeName
        +T GetValue~T~(string key)
        +void SetValue(string key, object value)
        +bool HasValue(string key)
        +string ToJson()
        +TokenData FromJson(string json)
    }

    PetriNet "1" *-- "0..*" Place
    PetriNet "1" *-- "0..*" Transition
    PetriNet "1" *-- "0..*" Arc
    Node <|-- Place
    Node <|-- Transition
    Place <|-- NormalPlace
    Place <|-- SourcePlace
    Place <|-- SinkPlace
    Place <|-- ImplicitPlace
    Transition <|-- AutomaticTransition
    Transition <|-- ManualTransition
    Transition <|-- TimedTransition
    Transition <|-- MessageTransition
    Transition <|-- SubWorkflowTransition
    Arc <|-- NormalArc
    Arc <|-- InhibitorArc
    Arc <|-- ResetArc
    Arc <|-- ReadArc
    Place "1" *-- "0..*" Token
    Token "1" --> "1" TokenData
    Arc "1" --> "1" Node : source
    Arc "1" --> "1" Node : target
```

### 2. Type Hierarchies

#### Design Rationale: Subtypes vs Enumerations

This design uses **class hierarchies** instead of enumerations with type discriminators for several reasons:

#### Subtype Approach Benefits

- **Encapsulated Behavior**: Each subtype contains its specific logic (e.g., `InhibitorArc.CanTransfer()` checks threshold)
- **Type Safety**: Compiler ensures correct usage; can't accidentally call `MessageTransition`-specific methods on `AutomaticTransition`
- **Extensibility**: Add new types without modifying existing code (Open/Closed Principle)
- **Polymorphism**: Virtual methods enable customization without switch statements
- **Cleaner Code**: No `switch(type)` blocks scattered throughout the codebase

#### Alternative Approach (Not Used)

```csharp
// ❌ Enum-based approach (rejected)
class Transition {
    public TransitionType Type { get; set; }
    public async Task FireAsync() {
        switch (Type) {
            case TransitionType.Manual: /* ... */ break;
            case TransitionType.Timed: /* ... */ break;
            // Every operation needs a switch!
        }
    }
}
```

#### Implemented Approach

```csharp
// ✅ Subtype-based approach (implemented)
abstract class Transition {
    public abstract Task<TransitionResult> FireAsync(WorkflowContext context);
}

class ManualTransition : Transition {
    public override Task<TransitionResult> FireAsync(WorkflowContext context) {
        // Manual-specific logic here
        return Handler.WaitForUserAction();
    }
}
```

#### Place Subtypes

```mermaid
classDiagram
    class Place {
        <<abstract>>
        +int TokenCount
        +int Capacity
        +void AddTokens(int count)
        +void RemoveTokens(int count)
        +bool HasTokens()
        +IEnumerable~Token~ GetTokens()
        +bool CanAcceptTokens(int count)*
    }

    class NormalPlace {
        +bool CanAcceptTokens(int count)
    }

    class SourcePlace {
        +bool CanAcceptTokens(int count)
        +bool IsWFNetSource()
    }

    class SinkPlace {
        +bool CanAcceptTokens(int count)
        +bool IsWFNetSink()
    }

    class ImplicitPlace {
        +bool CanAcceptTokens(int count)
        +string PatternContext
    }

    Place <|-- NormalPlace
    Place <|-- SourcePlace
    Place <|-- SinkPlace
    Place <|-- ImplicitPlace
```

##### Place Types

- **NormalPlace**: Standard place for holding tokens
- **SourcePlace**: WF-net source (initial place, no incoming arcs)
- **SinkPlace**: WF-net sink (final place, no outgoing arcs)
- **ImplicitPlace**: Auto-generated for workflow patterns

#### Transition Subtypes

```mermaid
classDiagram
    class Transition {
        <<abstract>>
        +ITransitionHandler Handler
        +TimeSpan? Timeout
        +bool IsEnabled()
        +Task~TransitionResult~ FireAsync(WorkflowContext context)*
        +bool Guard(WorkflowContext context)
    }

    class AutomaticTransition {
        +Task~TransitionResult~ FireAsync(WorkflowContext context)
        +bool AutoExecute
    }

    class ManualTransition {
        +Task~TransitionResult~ FireAsync(WorkflowContext context)
        +string RequiredRole
        +Task WaitForUserAction()
    }

    class TimedTransition {
        +Task~TransitionResult~ FireAsync(WorkflowContext context)
        +TimeSpan Delay
        +DateTime? ScheduledTime
    }

    class MessageTransition {
        +Task~TransitionResult~ FireAsync(WorkflowContext context)
        +string MessageType
        +string CorrelationKey
    }

    class SubWorkflowTransition {
        +Task~TransitionResult~ FireAsync(WorkflowContext context)
        +string SubWorkflowId
        +bool WaitForCompletion
    }

    Transition <|-- AutomaticTransition
    Transition <|-- ManualTransition
    Transition <|-- TimedTransition
    Transition <|-- MessageTransition
    Transition <|-- SubWorkflowTransition
```

##### Transition Types

- **AutomaticTransition**: Fires immediately when enabled
- **ManualTransition**: Requires explicit user action/approval
- **TimedTransition**: Fires after delay or at scheduled time
- **MessageTransition**: Waits for external message/event
- **SubWorkflowTransition**: Executes nested workflow

#### Arc Subtypes

```mermaid
classDiagram
    class Arc {
        <<abstract>>
        +Guid Id
        +Node Source
        +Node Target
        +int Weight
        +string? Condition
        +bool Evaluate(WorkflowContext context)
        +bool CanTransfer(Place place)*
        +void Transfer(Place source, Place target, int tokenCount)*
    }

    class NormalArc {
        +bool CanTransfer(Place place)
        +void Transfer(Place source, Place target, int tokenCount)
    }

    class InhibitorArc {
        +bool CanTransfer(Place place)
        +void Transfer(Place source, Place target, int tokenCount)
        +int InhibitorThreshold
    }

    class ResetArc {
        +bool CanTransfer(Place place)
        +void Transfer(Place source, Place target, int tokenCount)
        +bool PreserveTokenData
    }

    class ReadArc {
        +bool CanTransfer(Place place)
        +void Transfer(Place source, Place target, int tokenCount)
        +bool CreateCopy
    }

    Arc <|-- NormalArc
    Arc <|-- InhibitorArc
    Arc <|-- ResetArc
    Arc <|-- ReadArc
```

##### Arc Types

- **NormalArc**: Standard arc, consumes tokens from source
- **InhibitorArc**: Enables transition only if source has ≤ threshold tokens, doesn't consume
- **ResetArc**: Removes all tokens from source place
- **ReadArc**: Checks for tokens but doesn't consume them (test arc)

#### Split/Join Patterns

```mermaid
classDiagram
    class SplitJoinPattern {
        <<abstract>>
        +string Name
        +Transition ControlTransition
        +IEnumerable~Place~ AssociatedPlaces
        +bool Validate()
    }

    class ANDSplitJoin {
        +bool Validate()
        +bool RequiresAllBranches
    }

    class XORSplitJoin {
        +bool Validate()
        +string DefaultBranch
    }

    class ORSplitJoin {
        +bool Validate()
        +int MinActiveBranches
        +int MaxActiveBranches
    }

    SplitJoinPattern <|-- ANDSplitJoin
    SplitJoinPattern <|-- XORSplitJoin
    SplitJoinPattern <|-- ORSplitJoin
```

##### Split/Join Types

- **ANDSplitJoin**: Parallel execution (all branches)
- **XORSplitJoin**: Exclusive choice (one branch)
- **ORSplitJoin**: Multi-choice (subset of branches)

---

## Workflow Net Specialization

```mermaid
classDiagram
    class WorkflowNet {
        +Place SourcePlace
        +Place SinkPlace
        +WorkflowDefinition Definition
        +bool IsSound()
        +SoundnessResult VerifySoundness()
        +bool IsWFNet()
        +IEnumerable~WorkflowPattern~ DetectPatterns()
        +WorkflowNet Clone()
    }

    class WorkflowDefinition {
        +string Id
        +string Name
        +SemanticVersion Version
        +string Description
        +Dictionary~string,object~ Metadata
        +IReadOnlyCollection~PlaceDefinition~ Places
        +IReadOnlyCollection~TransitionDefinition~ Transitions
        +IReadOnlyCollection~ArcDefinition~ Arcs
        +DateTime CreatedAt
        +string CreatedBy
        +bool IsLatest
        +string? ChangeLog
        +WorkflowNet Build()
        +string ToYaml()
        +WorkflowDefinition FromYaml(string yaml)
    }

    class SemanticVersion {
        +int Major
        +int Minor
        +int Patch
        +string? PreRelease
        +string? Build
        +string ToString()
        +bool IsCompatibleWith(SemanticVersion other)
        +int CompareTo(SemanticVersion other)
    }

    class SoundnessResult {
        +bool IsSound
        +bool CanComplete
        +bool ProperCompletion
        +bool NoDeadTransitions
        +IEnumerable~string~ Issues
        +IEnumerable~Transition~ DeadTransitions
        +IEnumerable~Place~ UnreachablePlaces
    }

    class WorkflowPattern {
        <<abstract>>
        +string Name
        +PatternType Type
        +IEnumerable~Node~ InvolvedNodes
        +bool Matches(WorkflowNet net)
    }

    class SequencePattern {
        +Transition Transition1
        +Place IntermediatePlace
        +Transition Transition2
    }

    class ParallelSplitPattern {
        +Transition SplitTransition
        +IEnumerable~Place~ OutputPlaces
    }

    class SynchronizationPattern {
        +IEnumerable~Place~ InputPlaces
        +Transition JoinTransition
    }

    class ExclusiveChoicePattern {
        +Transition ChoiceTransition
        +IEnumerable~Arc~ ConditionalArcs
    }

    class SimpleMergePattern {
        +IEnumerable~Transition~ InputTransitions
        +Place MergePlace
    }

    PetriNet <|-- WorkflowNet
    WorkflowNet "1" --> "1" WorkflowDefinition
    WorkflowNet ..> SoundnessResult
    WorkflowDefinition "1" --> "1" SemanticVersion
    WorkflowInstance "1" --> "1" SemanticVersion
    WorkflowPattern <|-- SequencePattern
    WorkflowPattern <|-- ParallelSplitPattern
    WorkflowPattern <|-- SynchronizationPattern
    WorkflowPattern <|-- ExclusiveChoicePattern
    WorkflowPattern <|-- SimpleMergePattern
```

---

## Workflow Net & Activity Layer

```mermaid
classDiagram
    class WorkflowNet {
        +SourcePlace SourcePlace
        +SinkPlace SinkPlace
        +void RegisterTransitionActivity(string transitionId, Activity activity)
        +Activity? GetTransitionActivity(string transitionId)
        +bool IsWorkflowNet()
        +WorkflowNetValidationResult ValidateWorkflowNet()
    }

    class Activity {
        <<abstract>>
        +string Id
        +string ActivityType
        +string? DisplayName
        +IActivityContext? Context
        +IToken? IncomingToken
        +Task~TokenData~ Execute()*
        +IActivityContext GetContext()
        +IToken? GetIncomingToken()
        +void Log(string message)
    }

    class AndSplitActivity {
        -string id
        +Task~TokenData~ Execute()
    }

    class AndJoinActivity {
        -string id
        +Task~TokenData~ Execute()
    }

    class XorSplitActivity {
        -string id
        +Task~TokenData~ Execute()
    }

    class XorJoinActivity {
        -string id
        +Task~TokenData~ Execute()
    }

    class EndActivity {
        -string id
        +Task~TokenData~ Execute()
    }

    class IActivityContext {
        <<interface>>
        +string WorkflowInstanceId
        +string? WorkflowName
        +IDictionary~string,object~ WorkflowVariables
        +IServiceProvider ServiceProvider
        +IList~string~ ExecutionLog
    }

    class ActivityContext {
        +string WorkflowInstanceId
        +string? WorkflowName
        +IDictionary~string,object~ WorkflowVariables
        +IServiceProvider ServiceProvider
        +IList~string~ ExecutionLog
    }

    class IToken {
        <<interface>>
        +IDictionary~string,object~ Data
    }

    class TokenData {
        +Dictionary~string,object~ Properties
        +string? TypeName
        +T GetValue~T~(string key)
        +void SetValue(string key, object value)
        +void Clear()
    }

    PetriNet <|-- WorkflowNet
    WorkflowNet "1" *-- "1" SourcePlace
    WorkflowNet "1" *-- "1" SinkPlace
    WorkflowNet "1" *-- "0..*" Activity
    Activity <|-- AndSplitActivity
    Activity <|-- AndJoinActivity
    Activity <|-- XorSplitActivity
    Activity <|-- XorJoinActivity
    Activity <|-- EndActivity
    Activity --> "0..1" IActivityContext
    IActivityContext <|.. ActivityContext
    Activity --> "0..1" IToken
    Token --> TokenData
```

## Workflow Engine & Execution

```mermaid
classDiagram
    class WorkflowEngine {
        +IServiceProvider ServiceProvider
        +Task StartAsync(WorkflowInstance instance)
        +Task ExecuteAsync(WorkflowInstance instance)
        +IEnumerable~Transition~ GetEnabledTransitions(WorkflowInstance instance)
        -bool IsTransitionEnabled(Transition transition, WorkflowInstance instance)
        -Task~TokenData~ ExecuteActivityAsync(Transition transition, WorkflowInstance instance)
    }

    class WorkflowInstance {
        +string Id
        +WorkflowNet Workflow
        +IDictionary~string,object~ Variables
        +IList~string~ ExecutionLog
        +WorkflowInstanceStatus Status
        +DateTime CreatedAt
        +DateTime? CompletedAt
        +Exception? Error
    }

    class WorkflowInstanceStatus {
        <<enumeration>>
        Pending
        Running
        Completed
        Failed
    }

    WorkflowEngine --> "many" WorkflowInstance
    WorkflowInstance --> "1" WorkflowNet
    WorkflowInstance --> "1" WorkflowInstanceStatus
```

---

## Activity Workflow Builder

The Activity-based fluent API provides a high-level abstraction for building workflows without explicit Petri net syntax:

```mermaid
classDiagram
    class ActivityWorkflowBuilder {
        -WorkflowNet _net
        -Place _currentOutput
        -Place? _sourcePlace
        -Activity? _customStartActivity
        -Activity? _customEndActivity
        +ActivityWorkflowBuilder(string name)
        +WithStartActivity(Activity activity)
        +WithEndActivity(Activity activity)
        +Start()
        +Activity(Activity activity)
        +Fork(Action~ForkBuilder~ defineBranches)
        +Decision(string decisionName, Action~DecisionBuilder~ defineBranches)
        +End()
        +WorkflowNet Build()
    }

    class ForkBuilder {
        +ForkBuilder Branch(string name, Action~BranchBuilder~ defineSteps)
        +ForkBuilder DefineJoin(Activity? joinActivity)
    }

    class DecisionBuilder {
        +DecisionBuilder When(Func~IDictionary~string,object~,bool~ condition, Action~BranchBuilder~ branch)
        +DecisionBuilder Otherwise(Action~BranchBuilder~ branch)
    }

    class BranchBuilder {
        +BranchBuilder Activity(Activity activity)
        +BranchBuilder Decision(string name, Action~DecisionBuilder~ branches)
        +BranchBuilder Parallel(Action~ForkBuilder~ branches)
    }

    ActivityWorkflowBuilder --> "1" WorkflowNet
    ActivityWorkflowBuilder --> "0..1" ForkBuilder
    ActivityWorkflowBuilder --> "0..1" DecisionBuilder
    ForkBuilder --> "many" BranchBuilder
    DecisionBuilder --> "many" BranchBuilder
```

---

## Class Hierarchy Summary

```mermaid
classDiagram
    class PetriNet {
        +Collection of Places, Transitions, Arcs
    }

    class Node {
        <<abstract>>
    }

    class Place {
        <<abstract>>
    }

    class Transition {
        <<abstract>>
    }

    class Arc {
        <<abstract>>
    }

    class Token {
        +Colored Token with Data
    }

    class WorkflowNet {
        +Specialized Petri Net for Workflows
    }

    class Activity {
        <<abstract>>
        +Business Logic Unit
    }

    class WorkflowEngine {
        +Execution Runtime
    }

    class ActivityWorkflowBuilder {
        +Fluent API for Workflow Definition
    }

    PetriNet --> Node
    Node --> Place
    Node --> Transition
    PetriNet --> Arc
    Place --> Token
    PetriNet <|-- WorkflowNet
    WorkflowNet --> Activity
    WorkflowEngine --> WorkflowNet
    ActivityWorkflowBuilder --> WorkflowNet
```

## Runtime Instance Classes

```mermaid
classDiagram
    class WorkflowContext {
        +Guid InstanceId
        +Dictionary~string,object~ Variables
        +Dictionary~string,object~ Metadata
        +IServiceProvider ServiceProvider
        +CancellationToken CancellationToken
        +void SetVariable(string key, object value)
        +T GetVariable~T~(string key)
        +bool TryGetVariable~T~(string key, out T value)
        +Task~object~ WaitForExternalEventAsync(string eventType, string correlationKey, TimeSpan? timeout)
    }

    class Marking {
        +Dictionary~string,int~ PlaceTokens
        +DateTime Timestamp
        +int GetTokenCount(string placeId)
        +void SetTokenCount(string placeId, int count)
        +Marking Clone()
        +bool Equals(Marking other)
    }

    class ExecutionResult {
        +bool Success
        +IEnumerable~string~ FiredTransitions
        +Marking NewMarking
        +string? ErrorMessage
        +Exception? Exception
        +ExecutionMetrics Metrics
    }

    class ExecutionHistory {
        +IReadOnlyList~ExecutionStep~ Steps
        +void AddStep(ExecutionStep step)
        +IEnumerable~ExecutionStep~ GetSteps(DateTime from, DateTime to)
        +IEnumerable~TStep~ GetSteps~TStep~() where TStep:ExecutionStep
        +ExecutionStep GetLastStep()
        +TStep GetLastStep~TStep~() where TStep:ExecutionStep
    }

    class ExecutionStep {
        <<abstract>>
        +Guid Id
        +Guid InstanceId
        +string TransitionId
        +Marking BeforeMarking
        +Marking AfterMarking
        +DateTime Timestamp
        +TimeSpan Duration
        +bool Success
        +string? ErrorMessage
        +Dictionary~string,object~ StepData
        +virtual string GetStepSummary()*
    }

    class DefaultExecutionStep {
        +string GetStepSummary()
    }

    class OrderProcessingStep {
        +string GetStepSummary()
        +string OrderId
        +decimal OrderAmount
        +string CustomerEmail
    }

    class ApprovalStep {
        +string GetStepSummary()
        +string ApprovedBy
        +string ApprovalComments
        +ApprovalDecision Decision
    }

    WorkflowEngine "1" --> "*" WorkflowInstance
    WorkflowInstance --> WorkflowNet
    WorkflowInstance --> WorkflowContext
    WorkflowInstance --> WorkflowState
    WorkflowInstance "1" *-- "1" Marking
    WorkflowInstance "1" *-- "1" ExecutionHistory
    ExecutionHistory "1" *-- "*" ExecutionStep
    ExecutionStep <|-- DefaultExecutionStep
    ExecutionStep <|-- OrderProcessingStep
    ExecutionStep <|-- ApprovalStep
    WorkflowEngine ..> ExecutionResult
```

---

## Transition Handlers

```mermaid
classDiagram
    class ITransitionHandler {
        <<interface>>
        +Task~TransitionResult~ ExecuteAsync(WorkflowContext context)
        +bool CanExecute(WorkflowContext context)
        +Task CompensateAsync(WorkflowContext context)
    }

    class TransitionResult {
        +bool Success
        +Dictionary~string,object~ OutputData
        +string? ErrorMessage
        +Exception? Exception
        +bool ShouldRetry
        +TimeSpan? RetryDelay
    }

    class TransitionHandlerBase {
        <<abstract>>
        +string TransitionId
        +ILogger Logger
        #Task~TransitionResult~ OnExecuteAsync(WorkflowContext context)*
        #bool OnCanExecute(WorkflowContext context)
        #Task OnCompensateAsync(WorkflowContext context)
    }

    class AutomaticTransitionHandler {
        +Func~WorkflowContext,Task~TransitionResult~~ Action
    }

    class ManualTransitionHandler {
        +TaskCompletionSource~TransitionResult~ CompletionSource
        +Task~TransitionResult~ WaitForCompletionAsync(TimeSpan? timeout)
        +void Complete(TransitionResult result)
    }

    class SubWorkflowTransitionHandler {
        +string SubWorkflowId
        +Func~WorkflowContext,WorkflowContext~ ContextMapper
        +Task~TransitionResult~ ExecuteSubWorkflowAsync(WorkflowContext context)
    }

    class TimedTransitionHandler {
        +TimeSpan Delay
        +bool UseSystemClock
    }

    class MessageTransitionHandler {
        +string MessageType
        +string? CorrelationKey
        +TimeSpan? Timeout
        +Task~TransitionResult~ WaitForMessageAsync(WorkflowContext context)
    }

    class ExternalEventDispatcher {
        +Task DeliverEventAsync(string eventType, string correlationKey, object payload)
        +Task RegisterWaitAsync(Guid instanceId, string transitionId, string eventType, string correlationKey)
        +Task UnregisterWaitAsync(Guid instanceId, string transitionId)
    }

    ITransitionHandler <|.. TransitionHandlerBase
    TransitionHandlerBase <|-- AutomaticTransitionHandler
    TransitionHandlerBase <|-- ManualTransitionHandler
    TransitionHandlerBase <|-- SubWorkflowTransitionHandler
    TransitionHandlerBase <|-- TimedTransitionHandler
    TransitionHandlerBase <|-- MessageTransitionHandler
    ITransitionHandler ..> TransitionResult
    WorkflowEngine --> ExternalEventDispatcher
```

### Transition Subtypes vs Handlers

The design uses **two parallel hierarchies** for transitions:

1. **Transition Subtypes** (AutomaticTransition, ManualTransition, etc.): Petri net nodes representing workflow steps
2. **TransitionHandler Subtypes** (AutomaticTransitionHandler, ManualTransitionHandler, etc.): Execution strategy for each transition type

#### Relationship

- Each `Transition` subtype has an `ITransitionHandler` instance that defines its execution behavior
- `AutomaticTransition` typically uses `AutomaticTransitionHandler`
- `ManualTransition` typically uses `ManualTransitionHandler`
- This separation allows flexible composition (e.g., a `MessageTransition` could use a custom handler)

#### Why Two Hierarchies

- **Petri Net Structure**: Transition subtypes define the workflow's control flow and topology
- **Execution Logic**: Handlers encapsulate the runtime behavior (compensation, retries, timeouts)
- **Extensibility**: New handler implementations can be created without changing transition types
- **Testing**: Handlers can be mocked/stubbed for unit testing workflows

#### Example

```csharp
// Create transition with specific handler
var approvalTransition = new ManualTransition {
    Id = "approve-order",
    Handler = new ManualTransitionHandler {
        RequiredRole = "Manager",
        Timeout = TimeSpan.FromHours(24)
    }
};

// Transition knows its structural role in the Petri net
// Handler knows how to execute and compensate the work
```

---

## State Management & Persistence

```mermaid
classDiagram
    class IStateStore {
        <<interface>>
        +Task SaveMarkingAsync(Guid instanceId, Marking marking)
        +Task~Marking~ LoadMarkingAsync(Guid instanceId)
        +Task SaveCheckpointAsync(Guid instanceId, Checkpoint checkpoint)
        +Task~Checkpoint~ LoadCheckpointAsync(Guid checkpointId)
        +Task SaveHistoryStepAsync(ExecutionStep step)
        +Task~IEnumerable~ExecutionStep~~ LoadHistoryAsync(Guid instanceId)
    }

    class IWorkflowRepository {
        <<interface>>
        +Task SaveWorkflowDefinitionAsync(WorkflowDefinition definition)
        +Task~WorkflowDefinition~ GetWorkflowDefinitionAsync(string id, SemanticVersion version)
        +Task~WorkflowDefinition~ GetLatestWorkflowDefinitionAsync(string id)
        +Task~IEnumerable~WorkflowDefinition~~ GetAllVersionsAsync(string id)
        +Task~bool~ WorkflowDefinitionExistsAsync(string id, SemanticVersion version)
        +Task MarkAsLatestAsync(string id, SemanticVersion version)
        +Task SaveWorkflowInstanceAsync(WorkflowInstance instance)
        +Task~WorkflowInstance~ GetWorkflowInstanceAsync(Guid instanceId)
        +Task~IEnumerable~WorkflowInstance~~ GetActiveInstancesAsync()
        +Task~IEnumerable~WorkflowInstance~~ GetInstancesByVersionAsync(string workflowId, SemanticVersion version)
        +Task UpdateInstanceStateAsync(Guid instanceId, WorkflowState state)
    }

    class Checkpoint {
        +Guid Id
        +Guid InstanceId
        +Marking Marking
        +WorkflowContext Context
        +DateTime CreatedAt
        +string Description
    }

    class InMemoryStateStore {
        -ConcurrentDictionary~Guid,Marking~ _markings
        -ConcurrentDictionary~Guid,Checkpoint~ _checkpoints
        -ConcurrentDictionary~Guid,List~ExecutionStep~~ _history
    }

    class SqlServerStateStore {
        -string _connectionString
        -IDbConnection _connection
    }

    class PostgreSqlStateStore {
        -string _connectionString
        -NpgsqlConnection _connection
    }

    class InMemoryWorkflowRepository {
        -ConcurrentDictionary~string,WorkflowDefinition~ _definitions
        -ConcurrentDictionary~Guid,WorkflowInstance~ _instances
    }

    class SqlServerWorkflowRepository {
        -string _connectionString
        -IDbConnection _connection
    }

    class PostgreSqlWorkflowRepository {
        -string _connectionString
        -NpgsqlConnection _connection
    }

    IStateStore <|.. InMemoryStateStore
    IStateStore <|.. SqlServerStateStore
    IStateStore <|.. PostgreSqlStateStore
    IWorkflowRepository <|.. InMemoryWorkflowRepository
    IWorkflowRepository <|.. SqlServerWorkflowRepository
    IWorkflowRepository <|.. PostgreSqlWorkflowRepository
    IStateStore ..> Checkpoint
```

---

## Workflow Definition (Code & YAML)

```mermaid
classDiagram
    class WorkflowBuilder {
        +string Id
        +string Name
        +WorkflowBuilder AddPlace~TPlace~(string id) where TPlace:Place
        +WorkflowBuilder AddSourcePlace(string id)
        +WorkflowBuilder AddSinkPlace(string id)
        +WorkflowBuilder AddTransition~TTransition~(string id) where TTransition:Transition
        +WorkflowBuilder AddTransition~TTransition,THandler~(string id, THandler handler) where TTransition:Transition where THandler:ITransitionHandler
        +WorkflowBuilder AddArc~TArc~(string sourceId, string targetId, int weight, string? condition) where TArc:Arc
        +WorkflowBuilder WithSource(string placeId)
        +WorkflowBuilder WithSink(string placeId)
        +WorkflowBuilder WithMetadata(string key, object value)
        +WorkflowNet Build()
        +WorkflowDefinition ToDefinition()
    }

    class YamlWorkflowLoader {
        +WorkflowDefinition LoadFromFile(string filePath)
        +WorkflowDefinition LoadFromString(string yaml)
        +WorkflowDefinition Parse(YamlWorkflowSpec spec)
        +void SaveToFile(WorkflowDefinition definition, string filePath)
    }

    class YamlWorkflowSpec {
        +string id
        +string name
        +string version
        +Dictionary~string,object~ metadata
        +List~YamlPlace~ places
        +List~YamlTransition~ transitions
        +List~YamlArc~ arcs
    }

    class YamlPlace {
        +string id
        +string name
        +string type
        +int initialTokens
        +int capacity
    }

    class YamlTransition {
        +string id
        +string name
        +string type
        +string handler
        +Dictionary~string,object~ parameters
        +string? guard
        +int? timeout
    }

    class YamlArc {
        +string from
        +string to
        +int weight
        +string? condition
        +string type
    }

    WorkflowBuilder ..> WorkflowNet
    WorkflowBuilder ..> WorkflowDefinition
    YamlWorkflowLoader ..> YamlWorkflowSpec
    YamlWorkflowLoader ..> WorkflowDefinition
    YamlWorkflowSpec *-- YamlPlace
    YamlWorkflowSpec *-- YamlTransition
    YamlWorkflowSpec *-- YamlArc
```

---

## Execution & Scheduling

```mermaid
classDiagram
    class ITransitionExecutor {
        <<interface>>
        +Task~ExecutionResult~ ExecuteAsync(WorkflowInstance instance, Transition transition)
        +Task~IEnumerable~Transition~~ GetEnabledTransitionsAsync(WorkflowInstance instance)
        +Task~bool~ FireTransitionAsync(WorkflowInstance instance, Transition transition)
    }

    class TransitionExecutor {
        +IStateStore StateStore
        +ILogger Logger
        +ExecutionOptions Options
    }

    class IWorkflowScheduler {
        <<interface>>
        +Task ScheduleAsync(Guid instanceId)
        +Task UnscheduleAsync(Guid instanceId)
        +Task ProcessScheduledWorkflowsAsync()
    }

    class WorkflowScheduler {
        +IWorkflowEngine Engine
        +IWorkflowRepository Repository
        +Timer SchedulerTimer
        +Task StartAsync()
        +Task StopAsync()
    }

    class ExecutionOptions {
        +int MaxConcurrentTransitions
        +TimeSpan DefaultTimeout
        +int MaxRetryAttempts
        +RetryPolicy RetryPolicy
        +bool EnableCompensation
        +bool EnableCheckpointing
        +TimeSpan CheckpointInterval
    }

    ITransitionExecutor <|.. TransitionExecutor
    IWorkflowScheduler <|.. WorkflowScheduler
    TransitionExecutor --> ExecutionOptions
```

---

## Analysis & Verification

```mermaid
classDiagram
    class IWorkflowAnalyzer {
        <<interface>>
        +SoundnessResult AnalyzeSoundness(WorkflowNet net)
        +ReachabilityGraph BuildReachabilityGraph(WorkflowNet net)
        +IEnumerable~WorkflowPath~ FindPaths(WorkflowNet net, Place from, Place to)
        +IEnumerable~Invariant~ FindInvariants(WorkflowNet net)
        +bool HasDeadlock(WorkflowNet net)
        +IEnumerable~Transition~ FindDeadTransitions(WorkflowNet net)
    }

    class WorkflowAnalyzer {
        +AnalysisOptions Options
    }

    class ReachabilityGraph {
        +IReadOnlyCollection~Marking~ Reachable Markings
        +IReadOnlyCollection~MarkingTransition~ Transitions
        +bool IsReachable(Marking from, Marking to)
        +IEnumerable~Marking~ FindPath(Marking from, Marking to)
    }

    class MarkingTransition {
        +Marking FromMarking
        +Marking ToMarking
        +Transition Transition
    }

    class WorkflowPath {
        +IReadOnlyList~Node~ Nodes
        +int Length
        +bool IsValid
    }

    class Invariant {
        +InvariantType Type
        +Dictionary~Place,int~ PlaceCoefficients
        +bool Holds(Marking marking)
    }

    class InvariantType {
        <<enumeration>>
        PlaceInvariant
        TransitionInvariant
    }

    IWorkflowAnalyzer <|.. WorkflowAnalyzer
    IWorkflowAnalyzer ..> ReachabilityGraph
    IWorkflowAnalyzer ..> WorkflowPath
    IWorkflowAnalyzer ..> Invariant
    ReachabilityGraph *-- MarkingTransition
```

---

## Service Layer (Containerized Multi-Workflow Service)

```mermaid
classDiagram
    class WorkflowService {
        +IWorkflowEngine Engine
        +IWorkflowRepository Repository
        +IWorkflowScheduler Scheduler
        +Task~Guid~ CreateWorkflowInstanceAsync(CreateWorkflowRequest request)
        +Task StartWorkflowAsync(Guid instanceId)
        +Task~WorkflowStatus~ GetWorkflowStatusAsync(Guid instanceId)
        +Task~IEnumerable~WorkflowStatus~~ ListActiveWorkflowsAsync()
        +Task PauseWorkflowAsync(Guid instanceId)
        +Task ResumeWorkflowAsync(Guid instanceId)
        +Task CancelWorkflowAsync(Guid instanceId)
        +Task~ExecutionResult~ ExecuteTransitionAsync(Guid instanceId, string transitionId)
    }

    class WorkflowOrchestrator {
        +IWorkflowService WorkflowService
        +int MaxConcurrentWorkflows
        +SemaphoreSlim ConcurrencySemaphore
        +Task ProcessMultipleWorkflowsAsync(IEnumerable~Guid~ instanceIds)
        +Task MonitorActiveWorkflowsAsync()
    }

    class CreateWorkflowRequest {
        +string WorkflowDefinitionId
        +SemanticVersion? Version
        +Dictionary~string,object~ InitialContext
        +Dictionary~string,object~ Metadata
        +bool UseLatestVersion
    }

    class WorkflowStatus {
        +Guid InstanceId
        +string WorkflowId
        +SemanticVersion WorkflowVersion
        +WorkflowState State
        +Marking CurrentMarking
        +IEnumerable~string~ EnabledTransitions
        +DateTime CreatedAt
        +DateTime? StartedAt
        +DateTime? CompletedAt
        +TimeSpan? Duration
        +ExecutionStatistics Statistics
    }

    class ExecutionStatistics {
        +int TotalTransitionsFired
        +int SuccessfulTransitions
        +int FailedTransitions
        +TimeSpan AverageTransitionDuration
        +DateTime LastActivityAt
    }

    WorkflowService --> IWorkflowEngine
    WorkflowService --> IWorkflowRepository
    WorkflowService --> IWorkflowScheduler
    WorkflowOrchestrator --> WorkflowService
    WorkflowService ..> CreateWorkflowRequest
    WorkflowService ..> WorkflowStatus
    WorkflowStatus --> ExecutionStatistics
```

---

## Event System

```mermaid
classDiagram
    class IWorkflowEventBus {
        <<interface>>
        +Task PublishAsync~TEvent~(TEvent event) where TEvent:WorkflowEvent
        +IDisposable Subscribe~TEvent~(Action~TEvent~ handler) where TEvent:WorkflowEvent
    }

    class WorkflowEvent {
        <<abstract>>
        +Guid EventId
        +Guid InstanceId
        +DateTime Timestamp
        +Dictionary~string,object~ Metadata
    }

    class WorkflowInstanceCreatedEvent {
        +string WorkflowId
        +string Version
    }

    class WorkflowInstanceStartedEvent {
    }

    class TransitionFiredEvent {
        +string TransitionId
        +Marking BeforeMarking
        +Marking AfterMarking
        +TimeSpan Duration
    }

    class WorkflowInstanceCompletedEvent {
        +bool Success
        +TimeSpan TotalDuration
    }

    class WorkflowInstanceFailedEvent {
        +string ErrorMessage
        +Exception Exception
    }

    WorkflowEvent <|-- WorkflowInstanceCreatedEvent
    WorkflowEvent <|-- WorkflowInstanceStartedEvent
    WorkflowEvent <|-- TransitionFiredEvent
    WorkflowEvent <|-- WorkflowInstanceCompletedEvent
    WorkflowEvent <|-- WorkflowInstanceFailedEvent
```

---

## Implementation Notes

### Collection Management Strategy (Option 1: Internal Mutable Collections)

All classes that expose read-only collections follow this pattern:

```csharp
public class PetriNet {
    // Internal mutable collections (private)
    private readonly List<Place> _places = new();
    private readonly List<Transition> _transitions = new();
    private readonly List<Arc> _arcs = new();
    
    // Public read-only exposure
    public IReadOnlyCollection<Place> Places => _places.AsReadOnly();
    public IReadOnlyCollection<Transition> Transitions => _transitions.AsReadOnly();
    public IReadOnlyCollection<Arc> Arcs => _arcs.AsReadOnly();
    
    // Mutation only through explicit methods
    public Place AddPlace(string id, int initialTokens) {
        var place = new Place(id, initialTokens) { ParentNet = this };
        _places.Add(place);
        return place;
    }
    
    public bool RemovePlace(Place place) {
        if (!_places.Remove(place)) return false;
        // Remove connected arcs
        _arcs.RemoveAll(a => a.Source == place || a.Target == place);
        return true;
    }
}
```

#### Collection Management Benefits

- Clean encapsulation: callers cannot bypass `Add`/`Remove` methods
- Efficient iteration: backing list provides O(1) random access
- Type safety: compile-time enforcement of immutable surface
- Event hooks: can add modification events/notifications if needed later
- Thread-safe exposure: `AsReadOnly()` provides thread-safe wrapper

#### Applied To

- `PetriNet`: Places, Transitions, Arcs
- `Node`: IncomingArcs, OutgoingArcs  
- `Place`: Tokens
- `ExecutionHistory`: Steps
- `ReachabilityGraph`: ReachableMarkings, Transitions
- `WorkflowNet`: Inherited from PetriNet
- `TokenData`: Properties (key-value store)

### Colored Tokens Implementation

Colored tokens carry typed data through the workflow:

```csharp
public class TokenData {
    private readonly Dictionary<string, object> _properties = new();
    
    public string? TypeName { get; set; }
    
    public T GetValue<T>(string key) {
        if (_properties.TryGetValue(key, out var value)) {
            return (T)value;
        }
        throw new KeyNotFoundException($"Property '{key}' not found");
    }
    
    public void SetValue(string key, object value) {
        _properties[key] = value;
    }
    
    public bool HasValue(string key) => _properties.ContainsKey(key);
    
    public string ToJson() => JsonSerializer.Serialize(_properties);
    
    public static TokenData FromJson(string json) {
        var data = new TokenData();
        var props = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
        foreach (var (key, element) in props) {
            data._properties[key] = element;
        }
        return data;
    }
}

// Usage example
var token = new Token {
    Data = new TokenData()
};
token.Data.SetValue("orderId", "ORD-12345");
token.Data.SetValue("amount", 99.99m);
token.Data.SetValue("customer", new Customer { Name = "Alice" });

// In a transition handler
var orderId = context.GetVariable<Token>("inputToken")
    .Data.GetValue<string>("orderId");
```

#### Token Implementation Benefits

- Type-safe data access with generics
- Serializable for persistence (JSON)
- Flexible schema (add properties dynamically)
- Supports complex objects
- Can distinguish token types via `TypeName`

### External Event Correlation

Workflows can pause and wait for external events (messages, callbacks, webhooks):

```csharp
// In a transition handler
public class WaitForPaymentHandler : TransitionHandlerBase {
    protected override async Task<TransitionResult> OnExecuteAsync(WorkflowContext context) {
        var orderId = context.GetVariable<string>("orderId");
        
        // Register wait for external event
        var payload = await context.WaitForExternalEventAsync(
            eventType: "payment.completed",
            correlationKey: orderId,
            timeout: TimeSpan.FromMinutes(15)
        );
        
        context.SetVariable("paymentDetails", payload);
        return TransitionResult.Success();
    }
}

// Later, external system delivers event
await workflowEngine.DeliverExternalEventAsync(
    eventType: "payment.completed",
    correlationKey: "ORD-12345",
    payload: new { transactionId = "tx_abc", amount = 100.00m }
);
```

#### Implementation: Hybrid Channel + TaskCompletionSource Pattern

The design uses .NET Channels combined with TaskCompletionSource for optimal performance and correlation:

```csharp
public class ExternalEventDispatcher {
    // Channel for incoming event stream (buffering layer)
    private readonly Channel<IncomingEvent> _incomingEvents;
    
    // TaskCompletionSource for individual workflow waits (correlation layer)
    private readonly ConcurrentDictionary<EventKey, List<EventWaiter>> _waiters = new();
    
    public ExternalEventDispatcher() {
        _incomingEvents = Channel.CreateUnbounded<IncomingEvent>(new UnboundedChannelOptions {
            SingleReader = true, // Background processor is sole consumer
            SingleWriter = false // Multiple external systems can produce
        });
        
        // Background processor matches events to waiters
        _ = ProcessIncomingEventsAsync();
    }
    
    // External systems call this to deliver events
    public async Task DeliverEventAsync(string eventType, string correlationKey, object payload) {
        await _incomingEvents.Writer.WriteAsync(new IncomingEvent {
            EventType = eventType,
            CorrelationKey = correlationKey,
            Payload = payload,
            Timestamp = DateTime.UtcNow
        });
    }
    
    // Workflow instances call this to wait for events
    public async Task<object> WaitForEventAsync(
        Guid instanceId, 
        string eventType, 
        string correlationKey, 
        TimeSpan? timeout) 
    {
        var waiter = new EventWaiter {
            InstanceId = instanceId,
            CompletionSource = new TaskCompletionSource<object>()
        };
        
        var key = new EventKey(eventType, correlationKey);
        _waiters.AddOrUpdate(key, 
            _ => new List<EventWaiter> { waiter },
            (_, list) => { list.Add(waiter); return list; });
        
        // Timeout handling
        if (timeout.HasValue) {
            using var cts = new CancellationTokenSource(timeout.Value);
            cts.Token.Register(() => {
                if (_waiters.TryGetValue(key, out var list)) {
                    list.Remove(waiter);
                    if (list.Count == 0) _waiters.TryRemove(key, out _);
                }
                waiter.CompletionSource.TrySetException(
                    new TimeoutException($"Event {eventType} with key {correlationKey} not received within {timeout}"));
            });
        }
        
        return await waiter.CompletionSource.Task;
    }
    
    private async Task ProcessIncomingEventsAsync() {
        await foreach (var evt in _incomingEvents.Reader.ReadAllAsync()) {
            var key = new EventKey(evt.EventType, evt.CorrelationKey);
            
            if (_waiters.TryRemove(key, out var waiters)) {
                // Broadcast to all waiting instances (OR use unicast for first only)
                foreach (var waiter in waiters) {
                    waiter.CompletionSource.TrySetResult(evt.Payload);
                }
            } else {
                // Optional: Buffer orphaned events (event arrived before workflow reached wait)
                // _orphanedEventBuffer.Add(key, evt);
            }
        }
    }
    
    public async Task UnregisterWaitAsync(Guid instanceId, string transitionId) {
        // Cleanup when workflow is canceled/completed
        foreach (var kvp in _waiters) {
            kvp.Value.RemoveAll(w => w.InstanceId == instanceId);
            if (kvp.Value.Count == 0) _waiters.TryRemove(kvp.Key, out _);
        }
    }
}

record EventKey(string EventType, string CorrelationKey);
record IncomingEvent {
    public string EventType { get; init; }
    public string CorrelationKey { get; init; }
    public object Payload { get; init; }
    public DateTime Timestamp { get; init; }
}
record EventWaiter {
    public Guid InstanceId { get; init; }
    public TaskCompletionSource<object> CompletionSource { get; init; }
}
```

#### Event Correlation Benefits

- **Channel** provides high-performance buffering and thread-safe event ingestion
- **TaskCompletionSource** enables precise per-workflow timeout and cancellation control
- **Broadcast support**: Multiple workflow instances can wait for the same event
- **Backpressure**: Bounded channels can apply backpressure to event producers if needed
- **Decoupled processing**: Background processor runs independently of event delivery
- **Testability**: Can mock either layer independently

#### Event Dispatcher Components

- `ExternalEventDispatcher`: Routes events to waiting workflow instances using Channel-based processing
- Correlation registry: Maps (eventType, correlationKey) → List<EventWaiter>
- Timeout handling: Per-workflow timeout via CancellationTokenSource
- Event buffering: Channel queues events; optional orphaned event buffer for early arrivals

### Compensation/Saga Pattern

When workflows fail, compensation logic undoes completed transitions:

```csharp
// WorkflowEngine compensation logic
public async Task CompensateAsync(Guid instanceId) {
    var instance = await GetInstanceAsync(instanceId);
    var completedSteps = instance.History.Steps
        .Where(s => s.Success)
        .OrderByDescending(s => s.Timestamp); // Reverse order
    
    foreach (var step in completedSteps) {
        var transition = instance.Net.Transitions.First(t => t.Id == step.TransitionId);
        if (transition.Handler != null) {
            try {
                await transition.Handler.CompensateAsync(instance.Context);
            } catch (Exception ex) {
                // Log compensation failure - may require manual intervention
                _logger.LogError(ex, "Compensation failed for {TransitionId}", transition.Id);
            }
        }
    }
}
```

**Pattern:** Execute forward; if failure occurs, compensate backward through completed steps.

### Extensible Execution Steps

Developers can create application-specific step types to capture domain-specific data:

```csharp
// Base class (framework-provided)
public abstract class ExecutionStep {
    public Guid Id { get; set; }
    public Guid InstanceId { get; set; }
    public string TransitionId { get; set; }
    public Marking BeforeMarking { get; set; }
    public Marking AfterMarking { get; set; }
    public DateTime Timestamp { get; set; }
    public TimeSpan Duration { get; set; }
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public Dictionary<string, object> StepData { get; set; } = new();
    
    // Optional: override for custom summary
    public virtual string GetStepSummary() 
        => $"{TransitionId} at {Timestamp} ({Duration.TotalMilliseconds}ms)";
}

// Default implementation (framework-provided)
public class DefaultExecutionStep : ExecutionStep {
    // Uses base implementation
}

// Developer-defined step for order processing
public class OrderProcessingStep : ExecutionStep {
    public string OrderId { get; set; }
    public decimal OrderAmount { get; set; }
    public string CustomerEmail { get; set; }
    
    public override string GetStepSummary() 
        => $"Order {OrderId}: ${OrderAmount} for {CustomerEmail}";
}

// Developer-defined step for approvals
public class ApprovalStep : ExecutionStep {
    public string ApprovedBy { get; set; }
    public string ApprovalComments { get; set; }
    public ApprovalDecision Decision { get; set; }
    
    public override string GetStepSummary()
        => $"{Decision} by {ApprovedBy}: {ApprovalComments}";
}

public enum ApprovalDecision { Approved, Rejected, Deferred }

// Usage in transition handlers
public class ProcessOrderHandler : TransitionHandlerBase {
    protected override async Task<TransitionResult> OnExecuteAsync(WorkflowContext context) {
        var orderId = context.GetVariable<string>("orderId");
        var amount = context.GetVariable<decimal>("amount");
        
        // Process order...
        
        // Custom step will be added to history
        context.SetVariable("currentStep", new OrderProcessingStep {
            OrderId = orderId,
            OrderAmount = amount,
            CustomerEmail = context.GetVariable<string>("customerEmail")
        });
        
        return TransitionResult.Success();
    }
}

// Querying typed steps from history
var orderSteps = instance.History.GetSteps<OrderProcessingStep>();
var approvalSteps = instance.History.GetSteps<ApprovalStep>();

foreach (var step in orderSteps) {
    Console.WriteLine($"Processed order {step.OrderId} for ${step.OrderAmount}");
}

// Pattern matching on steps
var lastStep = instance.History.GetLastStep();
switch (lastStep) {
    case OrderProcessingStep orderStep:
        Console.WriteLine($"Last order: {orderStep.OrderId}");
        break;
    case ApprovalStep approvalStep:
        Console.WriteLine($"Last approval: {approvalStep.Decision}");
        break;
    default:
        Console.WriteLine($"Generic step: {lastStep.TransitionId}");
        break;
}
```

#### Execution Step Benefits

- **Type Safety**: Strongly-typed access to domain-specific properties
- **Rich History**: Capture business context beyond generic step data
- **Pattern Matching**: Use C# pattern matching for step-specific logic
- **Extensibility**: Framework doesn't need to know about domain types
- **Querying**: Filter history by specific step types
- **Serialization**: Custom steps serialize to database with their properties

#### Execution Step Notes

- `ExecutionHistory.AddStep()` accepts any `ExecutionStep` subclass
- `GetSteps<TStep>()` provides type-safe filtering
- Persistence layer should handle polymorphic serialization (use discriminator column)
- Default implementation (`DefaultExecutionStep`) used when no custom step specified

### Workflow Versioning

Workflow definitions support semantic versioning for evolution and backward compatibility:

```csharp
public class SemanticVersion : IComparable<SemanticVersion> {
    public int Major { get; set; }      // Breaking changes
    public int Minor { get; set; }      // Backwards-compatible features
    public int Patch { get; set; }      // Bug fixes
    public string? PreRelease { get; set; }  // e.g., "alpha.1"
    public string? Build { get; set; }       // e.g., "20240225"
    
    public override string ToString() 
        => $"{Major}.{Minor}.{Patch}" +
           (PreRelease != null ? $"-{PreRelease}" : "") +
           (Build != null ? $"+{Build}" : "");
    
    public bool IsCompatibleWith(SemanticVersion other) {
        // Major version must match for compatibility
        return Major == other.Major;
    }
    
    public int CompareTo(SemanticVersion other) {
        // Standard semantic version comparison
        if (Major != other.Major) return Major.CompareTo(other.Major);
        if (Minor != other.Minor) return Minor.CompareTo(other.Minor);
        if (Patch != other.Patch) return Patch.CompareTo(other.Patch);
        // PreRelease versions are lower than release versions
        // ... (full implementation follows semver 2.0 spec)
        return 0;
    }
}

// Creating versioned workflow definitions
var v1 = new WorkflowDefinition {
    Id = "order-processing",
    Name = "Order Processing",
    Version = new SemanticVersion { Major = 1, Minor = 0, Patch = 0 },
    IsLatest = true,
    CreatedAt = DateTime.UtcNow,
    CreatedBy = "admin@company.com",
    ChangeLog = "Initial release"
};

var v1_1 = new WorkflowDefinition {
    Id = "order-processing",
    Name = "Order Processing",
    Version = new SemanticVersion { Major = 1, Minor = 1, Patch = 0 },
    IsLatest = true,  // This becomes the new latest
    CreatedAt = DateTime.UtcNow,
    CreatedBy = "admin@company.com",
    ChangeLog = "Added express shipping option"
};

// Repository automatically manages version history
await repository.SaveWorkflowDefinitionAsync(v1_1);
// v1 is automatically marked IsLatest = false

// Creating instances with specific versions
var request1 = new CreateWorkflowRequest {
    WorkflowDefinitionId = "order-processing",
    Version = new SemanticVersion { Major = 1, Minor = 0, Patch = 0 },  // Specific version
    UseLatestVersion = false
};

var request2 = new CreateWorkflowRequest {
    WorkflowDefinitionId = "order-processing",
    UseLatestVersion = true  // Uses v1.1.0
};

// Query instances by version
var v1Instances = await repository.GetInstancesByVersionAsync(
    "order-processing", 
    new SemanticVersion { Major = 1, Minor = 0, Patch = 0 }
);
```

#### Versioning Features

- **Semantic versioning**: Major.Minor.Patch[-PreRelease][+Build] format
- **Version history**: All versions retained; query by version or get latest
- **Instance pinning**: Each workflow instance locked to its definition version
- **Multiple versions running**: Different versions execute simultaneously
- **Version metadata**: ChangeLog, CreatedBy, CreatedAt tracking
- **Latest flag**: Quick access to current production version

#### Versioning Use Cases

- **Gradual rollout**: Deploy v2 while v1 instances complete
- **A/B testing**: Run different versions for comparison
- **Debugging**: Reproduce issues with specific version
- **Compliance**: Audit which version processed each transaction
- **Rollback**: Revert to previous version by marking as latest

#### Migration Limitations

- Upgrading running instances from v1 → v2
- Automatic state transformation between versions
- Version compatibility checking beyond major version
- In-place definition updates

---

## Next Steps

### Phase 1: Design Finalization (In Progress)

1. ✅ Validate class structure against van der Aalst's principles
2. ✅ Confirm design decisions (colored tokens, compensation, PostgreSQL, etc.)
3. ✅ Replace enums with subtypes (Places, Transitions, Arcs, Split/Join patterns)
4. ✅ Update ClassDesign.md with subtype diagrams and behavior

### Phase 2: Core Implementation

5. Create C# .NET 10 solution structure
6. Implement Petri Net foundation classes (Place, Transition, Arc, Token, TokenData)
7. Implement WorkflowNet specialization with WF-net validation
8. Implement soundness verification engine (reachability analysis)

### Phase 3: Workflow Engine

9. Implement workflow engine and execution
10. Implement state management (PostgreSQL + in-memory)
11. Implement transition handlers and execution options
12. Add external event correlation system
13. Add compensation/saga support

### Phase 4: Developer Experience

14. Implement fluent builder API (PetriNetBuilder, WorkflowBuilder)
15. Implement YAML workflow definition support
16. Add workflow pattern detection and analysis

### Phase 5: Service Layer

17. Create containerized workflow service
18. Implement multi-workflow orchestration
19. Add REST API endpoints
20. Add monitoring and observability

### Phase 6: Testing & Documentation

21. Comprehensive unit and integration tests
22. Example workflows and tutorials
23. API documentation
24. Performance benchmarks

**Status:** Design phase ≈90% complete. Ready to begin implementation after finalizing subtypes.

---

### Confirmed Features

1. **✅ Colored Tokens**: Support typed tokens with data payload (see TokenData class)
2. **✅ Compensation/Saga Pattern**: Fully supported via `ITransitionHandler.CompensateAsync()`
3. **✅ External Event Correlation**: Message-based transitions with correlation keys for long-running workflows
4. **✅ Database Backend**: PostgreSQL as primary persistence layer
5. **✅ Visual Workflow Designer API**: Export/import capabilities for visual tooling integration
6. **✅ Versioning & Migration**: Design accommodates future versioning support (not implemented in v1)

### Implementation Notes

- **Colored Tokens**: `Token.Data` property holds typed payload; transitions can read/write token data
- **Compensation**: Engine can walk backward through execution history and invoke compensations
- **Event Correlation**: `MessageTransitionHandler` + correlation infrastructure in workflow engine
- **PostgreSQL**: `PostgreSqlStateStore` and `PostgreSqlWorkflowRepository` implementations
- **Designer API**: WorkflowDefinition serialization/deserialization with visual metadata support
