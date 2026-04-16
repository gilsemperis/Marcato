using VibeWorkflow.WorkflowNet;

namespace VibeWorkflow.Examples;

/// <summary>
/// Example: Retry and Accumulation Workflow using Loop Construct
/// 
/// Demonstrates:
/// - Simple retry loop with attempt counter
/// - Data accumulation within loop iterations
/// - Condition re-evaluation based on token mutations
/// - Loop combined with sequential activities
/// 
/// Workflow: Initialize → Retry Loop (attempt operation, increment counter) → Finalize
/// </summary>
public class RetryAndAccumulationWorkflow
{
    public static WorkflowNet CreateWorkflow()
    {
        var workflow = new ActivityWorkflowBuilder("retry-accumulation")
            // Initialize retry counter and result list
            .Activity(new InitializeRetryState())
            
            // Retry loop: attempt operation up to 3 times
            .Repeat("retry-loop", repeat => repeat
                .While(
                    ctx => (int)ctx.GetValueOrDefault("attemptNumber", 0) < 3,
                    body => body
                        .Activity(new AttemptOperationWithRetry())
                        .Activity(new AppendResultToHistoryActivity())
                        .Activity(new IncrementAttemptCounterActivity())
                )
            )
            
            // Process results after all retries completed
            .Activity(new CompileRetryHistoryActivity())
            .Activity(new FinalizeActivity())
            
            .Build();
        
        return workflow;
    }
}

/// <summary>
/// Initialize workflow state: attempt counter = 0, results list empty
/// </summary>
public class InitializeRetryState : Activity
{
    public InitializeRetryState() : base("init-retry") { }
    
    public override Task<TokenData> Execute()
    {
        Log("Initializing retry state");
        
        var result = new TokenData();
        result.SetValue("attemptNumber", 0);
        result.SetValue("results", new List<string>());
        result.SetValue("startTime", DateTime.UtcNow);
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// Simulate operation that may succeed or fail
/// </summary>
public class AttemptOperationWithRetry : Activity
{
    public AttemptOperationWithRetry() : base("attempt-operation") { }
    
    public override Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var attemptNumber = (int)token.Data.GetValueOrDefault("attemptNumber", 0);
        
        // Simulate operation that succeeds on attempt 2
        var success = attemptNumber >= 1;
        
        Log($"Attempt {attemptNumber + 1}: {(success ? "SUCCESS" : "FAILED")}");
        
        var result = new TokenData();
        foreach (var kvp in token.Data)
            result.SetValue(kvp.Key, kvp.Value);
        
        result.SetValue("lastAttemptSuccess", success);
        result.SetValue("lastError", success ? null : $"Attempt {attemptNumber} failed");
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// Append attempt result to history
/// </summary>
public class AppendResultToHistoryActivity : Activity
{
    public AppendResultToHistoryActivity() : base("append-history") { }
    
    public override Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var results = (List<string>)token.Data.GetValueOrDefault("results", new List<string>());
        var attemptNumber = (int)token.Data.GetValueOrDefault("attemptNumber", 0);
        var success = (bool)token.Data.GetValueOrDefault("lastAttemptSuccess", false);
        
        results.Add($"Attempt {attemptNumber + 1}: {(success ? "succeeded" : "failed")}");
        
        Log($"Appended result to history ({results.Count} entries)");
        
        var result = new TokenData();
        foreach (var kvp in token.Data)
        {
            if (kvp.Key != "results")
                result.SetValue(kvp.Key, kvp.Value);
        }
        result.SetValue("results", results);
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// Increment the attempt counter for next iteration
/// </summary>
public class IncrementAttemptCounterActivity : Activity
{
    public IncrementAttemptCounterActivity() : base("increment-counter") { }
    
    public override Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var currentAttempt = (int)token.Data.GetValueOrDefault("attemptNumber", 0);
        var nextAttempt = currentAttempt + 1;
        
        Log($"Incrementing attempt counter: {currentAttempt} → {nextAttempt}");
        
        var result = new TokenData();
        foreach (var kvp in token.Data)
        {
            if (kvp.Key != "attemptNumber")
                result.SetValue(kvp.Key, kvp.Value);
        }
        result.SetValue("attemptNumber", nextAttempt);
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// Compile retry history into a summary
/// </summary>
public class CompileRetryHistoryActivity : Activity
{
    public CompileRetryHistoryActivity() : base("compile-history") { }
    
    public override Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var results = (List<string>)token.Data.GetValueOrDefault("results", new List<string>());
        var startTime = (DateTime)token.Data.GetValueOrDefault("startTime", DateTime.UtcNow);
        var duration = DateTime.UtcNow - startTime;
        
        var history = string.Join("\n", results);
        Log($"Compiled retry history:\n{history}\nDuration: {duration.TotalMilliseconds}ms");
        
        var result = new TokenData();
        foreach (var kvp in token.Data)
            result.SetValue(kvp.Key, kvp.Value);
        
        result.SetValue("historyCompiled", true);
        result.SetValue("executionDuration", duration.TotalMilliseconds);
        result.SetValue("historyText", history);
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// Final activity: log completion
/// </summary>
public class FinalizeActivity : Activity
{
    public FinalizeActivity() : base("finalize") { }
    
    public override Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var attemptCount = (int)token.Data.GetValueOrDefault("attemptNumber", 0);
        var duration = (double)token.Data.GetValueOrDefault("executionDuration", 0);
        
        Log($"Retry workflow completed after {attemptCount} attempts in {duration}ms");
        
        var result = new TokenData();
        foreach (var kvp in token.Data)
            result.SetValue(kvp.Key, kvp.Value);
        
        result.SetValue("completed", true);
        
        return Task.FromResult(result);
    }
}
