# Getting Started with VibeWorkflow

## Overview

VibeWorkflow is a .NET workflow engine built on Petri net theory (specifically WF-nets as defined by van der Aalst). It provides a high-level activity-based API for defining and executing workflows with support for sequential, parallel, and conditional execution patterns.

## Core Concepts

### 1. Activities

Activities are the basic units of work in a workflow. Each activity:
- Extends the `Activity` base class
- Implements `Execute()` returning `Task<TokenData>`
- Has access to workflow context and incoming token data
- Can log execution details

```csharp
public class SendEmailActivity : Activity
{
    public override async Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var email = token.Data["email"].ToString();
        
        Log($"Sending email to {email}");
        
        // Perform work
        await SendEmailAsync(email);
        
        // Return updated token data
        var result = new TokenData();
        result.SetValue("emailSent", true);
        result.SetValue("sentAt", DateTime.UtcNow);
        return result;
    }
}
```

### 2. Workflow Definition

Use `ActivityWorkflowBuilder` to define workflows with a fluent API (source and sink places are created automatically):

```csharp
var workflow = new ActivityWorkflowBuilder("order-workflow")
    .Activity(new ValidateOrderActivity())
    .Activity(new ProcessPaymentActivity())
    .Activity(new ShipOrderActivity())
    .Build();
```

### 3. Workflow Execution

Use `WorkflowEngine` to create and execute workflow instances:

```csharp
var engine = new WorkflowEngine();

// Create instance with initial data
var initialData = new Dictionary<string, object>
{
    ["orderId"] = "12345",
    ["customerId"] = "cust-001"
};

var instance = engine.CreateInstance(workflow, null, initialData);

// Execute to completion
await engine.ExecuteToCompletion(instance);

// Check results
Console.WriteLine($"Status: {instance.Status}");
Console.WriteLine($"Execution Log:\n{string.Join("\n", instance.ExecutionLog)}");
```

## Workflow Patterns

### Sequential Execution

Activities execute one after another:

```csharp
var workflow = new ActivityWorkflowBuilder("sequential")
    .Activity(new StepOne())
    .Activity(new StepTwo())
    .Activity(new StepThree())
    .Build();
```

### Parallel Execution (Fork/Join)

Multiple activities execute concurrently, then synchronize:

```csharp
var workflow = new ActivityWorkflowBuilder("parallel")
    .Fork(fork => fork
        .Branch(b => b.Activity(new FetchUserData()))
        .Branch(b => b.Activity(new FetchPermissions()))
        .Branch(b => b.Activity(new FetchPreferences()))
    )
    .Activity(new MergeResults())  // Waits for all branches
    .Build();
```

### Conditional Execution (Decision)

Route based on data conditions:

```csharp
var workflow = new ActivityWorkflowBuilder("conditional")
    .Activity(new CheckInventory())
    .Decision("stock-check", decision => decision
        .Then(ctx => ctx.TryGetValue("inStock", out var stock) && (bool)stock,
            inStockBranch => inStockBranch
                .Activity(new ProcessOrder())
                .Activity(new ShipOrder()))
        .Else(outOfStockBranch => outOfStockBranch
            .Activity(new NotifyCustomer())
            .Activity(new BackorderItem()))
    )
    .Build();
```

### Repetition (While Loop)

Execute activities repeatedly while a condition is true:

```csharp
var workflow = new ActivityWorkflowBuilder("with-loop")
    .Activity(new InitializeCounter())
    .Repeat("process-items", repeat => repeat
        .While(
            ctx => (int)ctx.GetValueOrDefault("count", 0) < 5,
            body => body
                .Activity(new ProcessItem())
                .Activity(new IncrementCounter())
        )
    )
    .Activity(new FinalizeProcessing())
    .Build();
```

**Notes:**
- Condition is checked before each iteration (may execute zero times)
- Body can be any activities, decisions, or nested loops
- Token data from final iteration is passed to next activity
- Use for iterative processing: retry logic, batching, accumulation

### Complex Patterns

Combine patterns for sophisticated workflows:

```csharp
var workflow = new ActivityWorkflowBuilder("complex")
    .Activity(new ReceiveOrder())
    .Decision("order-type", decision => decision
        .Then(ctx => IsUrgent(ctx),
            urgentBranch => urgentBranch
                .Fork(fork => fork
                    .Branch(b => b.Activity(new ExpressShipping()))
                    .Branch(b => b.Activity(new PriorityNotification()))
                )
        )
        .Else(normalBranch => normalBranch
            .Activity(new StandardProcessing())
        )
    )
    .Activity(new FinalizeOrder())
    .Build();
```

## Activity Context

Activities have access to workflow context during execution:

```csharp
public class MyActivity : Activity
{
    public override async Task<TokenData> Execute()
    {
        var context = GetContext();
        
        // Access workflow-level variables
        var workflowName = context.WorkflowName;
        var instanceId = context.WorkflowInstanceId;
        var variables = context.WorkflowVariables;
        
        // Access incoming token data
        var token = GetIncomingToken();
        var orderId = token.Data["orderId"];
        
        // Log execution
        Log("Processing order");
        
        // Return updated data
        var result = new TokenData();
        result.SetValue("processed", true);
        return result;
    }
}
```

## Token Data Flow

Token data (workflow state) flows through activities:

```csharp
// Activity 1: Add data
public class ActivityOne : Activity
{
    public override async Task<TokenData> Execute()
    {
        var result = new TokenData();
        result.SetValue("userId", "user123");
        result.SetValue("timestamp", DateTime.UtcNow);
        return result;
    }
}

// Activity 2: Read and transform data
public class ActivityTwo : Activity
{
    public override async Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var userId = token.Data["userId"];  // From Activity 1
        
        // Transform and add more data
        var result = new TokenData();
        result.SetValue("userId", userId);
        result.SetValue("processed", true);
        return result;
    }
}
```

## Error Handling

Workflow execution stops on activity failure:

```csharp
public class RiskyActivity : Activity
{
    public override async Task<TokenData> Execute()
    {
        try
        {
            await PerformRiskyOperation();
            
            var result = new TokenData();
            result.SetValue("success", true);
            return result;
        }
        catch (Exception ex)
        {
            Log($"ERROR: {ex.Message}");
            throw;  // Workflow will stop with Failed status
        }
    }
}

// In execution:
var instance = engine.CreateInstance(workflow);
await engine.ExecuteToCompletion(instance);

if (instance.Status == WorkflowInstanceStatus.Failed)
{
    Console.WriteLine($"Workflow failed: {instance.Error?.Message}");
}
```

## Best Practices

1. **Activity Granularity**: Keep activities focused on a single responsibility
2. **Immutable Token Data**: Each activity creates new TokenData rather than modifying incoming data
3. **Logging**: Use `Log()` method for execution tracing
4. **Error Messages**: Provide clear error messages when throwing exceptions
5. **Activity IDs**: Set meaningful IDs for activities with multiple instances:
   ```csharp
   var step1 = new LogActivity("step-1") { Id = "step-1" };
   var step2 = new LogActivity("step-2") { Id = "step-2" };
   ```

## Next Steps

- See [examples/ParallelRestApiWorkflow.cs](examples/ParallelRestApiWorkflow.cs) for a complete example
- Check [SEMANTICS.md](../SEMANTICS.md) for theoretical foundations
- Review test cases in `tests/VibeWorkflow.WorkflowNet.Tests/` for more patterns
