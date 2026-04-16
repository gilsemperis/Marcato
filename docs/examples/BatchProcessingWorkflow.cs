using VibeWorkflow.WorkflowNet;

namespace VibeWorkflow.Examples;

/// <summary>
/// Example: Batch Processing Workflow using Loops and Decision
/// 
/// Demonstrates:
/// - Loop for iterating through batch items
/// - Condition based on accumulated count
/// - Decision within loop for item classification
/// - Nested sequential activities within loops
/// 
/// Workflow: 
/// Initialize batch → Process items loop:
///   - Fetch item
///   - Route HIGH priority to expedited, NORMAL to standard
///   - Increment counter
/// → Compile results
/// </summary>
public class BatchProcessingWorkflow
{
    public static WorkflowNet CreateWorkflow()
    {
        var workflow = new ActivityWorkflowBuilder("batch-processing")
            // Initialize batch state
            .Activity(new InitializeBatchActivity())
            
            // Loop through items in batch
            .Repeat("process-batch", repeat => repeat
                .While(
                    ctx => (int)ctx.GetValueOrDefault("itemIndex", 0) < (int)ctx.GetValueOrDefault("itemCount", 0),
                    body => body
                        // Fetch current item
                        .Activity(new FetchItemActivity())
                        
                        // Route based on priority
                        .Decision("priority-check", decision => decision
                            .Then(
                                ctx => ctx["priority"] as string == "HIGH",
                                highPriorityBranch => highPriorityBranch
                                    .Activity(new ProcessHighPriorityActivity())
                                    .Activity(new NotifyUrgentActivity())
                            )
                            .Else(normalBranch => normalBranch
                                .Activity(new ProcessNormalPriorityActivity())
                            )
                        )
                        
                        // Record result and increment
                        .Activity(new RecordProcessingResultActivity())
                        .Activity(new IncrementItemIndexActivity())
                )
            )
            
            // Finalize batch
            .Activity(new CompileBatchResultsActivity())
            .Activity(new ArchiveBatchActivity())
            
            .Build();
        
        return workflow;
    }
}

/// <summary>
/// Initialize batch processing state
/// </summary>
public class InitializeBatchActivity : Activity
{
    public InitializeBatchActivity() : base("init-batch") { }
    
    public override Task<TokenData> Execute()
    {
        Log("Initializing batch processing");
        
        var result = new TokenData();
        result.SetValue("batchId", Guid.NewGuid().ToString());
        result.SetValue("itemIndex", 0);
        result.SetValue("itemCount", 5);  // Simulate 5 items
        result.SetValue("processedItems", new List<string>());
        result.SetValue("batchStartTime", DateTime.UtcNow);
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// Fetch the next item in the batch
/// </summary>
public class FetchItemActivity : Activity
{
    public FetchItemActivity() : base("fetch-item") { }
    
    public override Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var itemIndex = (int)token.Data.GetValueOrDefault("itemIndex", 0);
        
        // Simulate item priorities
        var priority = itemIndex % 2 == 0 ? "HIGH" : "NORMAL";
        var itemId = $"ITEM-{itemIndex:D3}";
        
        Log($"Fetched {itemId} (Priority: {priority})");
        
        var result = new TokenData();
        foreach (var kvp in token.Data)
            result.SetValue(kvp.Key, kvp.Value);
        
        result.SetValue("currentItemId", itemId);
        result.SetValue("priority", priority);
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// Process high-priority items with expedited handling
/// </summary>
public class ProcessHighPriorityActivity : Activity
{
    public ProcessHighPriorityActivity() : base("process-high") { }
    
    public override Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var itemId = token.Data.GetValueOrDefault("currentItemId", "UNKNOWN");
        
        Log($"Processing HIGH priority item: {itemId}");
        
        var result = new TokenData();
        foreach (var kvp in token.Data)
            result.SetValue(kvp.Key, kvp.Value);
        
        result.SetValue("processingMode", "expedited");
        result.SetValue("processingTime", 100);
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// Notify stakeholders of urgent processing
/// </summary>
public class NotifyUrgentActivity : Activity
{
    public NotifyUrgentActivity() : base("notify-urgent") { }
    
    public override Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var itemId = token.Data.GetValueOrDefault("currentItemId", "UNKNOWN");
        
        Log($"Notifying about urgent item: {itemId}");
        
        var result = new TokenData();
        foreach (var kvp in token.Data)
            result.SetValue(kvp.Key, kvp.Value);
        
        result.SetValue("urgentNotificationSent", true);
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// Process normal-priority items with standard handling
/// </summary>
public class ProcessNormalPriorityActivity : Activity
{
    public ProcessNormalPriorityActivity() : base("process-normal") { }
    
    public override Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var itemId = token.Data.GetValueOrDefault("currentItemId", "UNKNOWN");
        
        Log($"Processing NORMAL priority item: {itemId}");
        
        var result = new TokenData();
        foreach (var kvp in token.Data)
            result.SetValue(kvp.Key, kvp.Value);
        
        result.SetValue("processingMode", "standard");
        result.SetValue("processingTime", 50);
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// Record the processing result in batch history
/// </summary>
public class RecordProcessingResultActivity : Activity
{
    public RecordProcessingResultActivity() : base("record-result") { }
    
    public override Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var processedItems = (List<string>)token.Data.GetValueOrDefault("processedItems", new List<string>());
        var itemId = token.Data.GetValueOrDefault("currentItemId", "UNKNOWN");
        var processingMode = token.Data.GetValueOrDefault("processingMode", "unknown");
        
        processedItems.Add($"{itemId} ({processingMode})");
        
        Log($"Recorded result for {itemId} ({processedItems.Count} items processed so far)");
        
        var result = new TokenData();
        foreach (var kvp in token.Data)
        {
            if (kvp.Key != "processedItems")
                result.SetValue(kvp.Key, kvp.Value);
        }
        result.SetValue("processedItems", processedItems);
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// Increment the item index to process next item
/// </summary>
public class IncrementItemIndexActivity : Activity
{
    public IncrementItemIndexActivity() : base("increment-index") { }
    
    public override Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var currentIndex = (int)token.Data.GetValueOrDefault("itemIndex", 0);
        var nextIndex = currentIndex + 1;
        
        Log($"Incrementing item index: {currentIndex} → {nextIndex}");
        
        var result = new TokenData();
        foreach (var kvp in token.Data)
        {
            if (kvp.Key != "itemIndex")
                result.SetValue(kvp.Key, kvp.Value);
        }
        result.SetValue("itemIndex", nextIndex);
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// Compile final batch results
/// </summary>
public class CompileBatchResultsActivity : Activity
{
    public CompileBatchResultsActivity() : base("compile-results") { }
    
    public override Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var batchId = token.Data.GetValueOrDefault("batchId", "UNKNOWN");
        var processedItems = (List<string>)token.Data.GetValueOrDefault("processedItems", new List<string>());
        var startTime = (DateTime)token.Data.GetValueOrDefault("batchStartTime", DateTime.UtcNow);
        var duration = DateTime.UtcNow - startTime;
        
        var summary = string.Join("\n  ", processedItems);
        Log($"Batch {batchId} completed:\n  {summary}\nDuration: {duration.TotalMilliseconds}ms");
        
        var result = new TokenData();
        foreach (var kvp in token.Data)
            result.SetValue(kvp.Key, kvp.Value);
        
        result.SetValue("resultsCompiled", true);
        result.SetValue("totalDuration", duration.TotalMilliseconds);
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// Archive completed batch
/// </summary>
public class ArchiveBatchActivity : Activity
{
    public ArchiveBatchActivity() : base("archive") { }
    
    public override Task<TokenData> Execute()
    {
        var token = GetIncomingToken();
        var batchId = token.Data.GetValueOrDefault("batchId", "UNKNOWN");
        
        Log($"Archiving batch {batchId}");
        
        var result = new TokenData();
        foreach (var kvp in token.Data)
            result.SetValue(kvp.Key, kvp.Value);
        
        result.SetValue("archived", true);
        result.SetValue("archiveTime", DateTime.UtcNow);
        
        return Task.FromResult(result);
    }
}
