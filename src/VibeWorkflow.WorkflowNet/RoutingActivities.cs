using System.Threading.Tasks;
using VibeWorkflow.PetriNet;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// System-provided activity for AND-split (parallel fork)
/// Duplicates token to multiple output branches
/// </summary>
internal class AndSplitActivity : Activity
{
    public AndSplitActivity(string id)
    {
        Id = id;
    }

    public override Task<TokenData> Execute()
    {
        Log("AND-split: routing token to parallel branches");
        
        // Pass through incoming token data unchanged
        var result = new TokenData();
        if (IncomingToken != null)
        {
            foreach (var kvp in IncomingToken.Data)
            {
                result.SetValue(kvp.Key, kvp.Value);
            }
        }
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// System-provided activity for AND-join (parallel synchronization)
/// Waits for tokens from all parallel branches before proceeding
/// </summary>
internal class AndJoinActivity : Activity
{
    public AndJoinActivity(string id)
    {
        Id = id;
    }

    public override Task<TokenData> Execute()
    {
        Log("AND-join: synchronizing parallel branches");
        
        // Pass through incoming token data unchanged
        // Note: Petri net semantics handle the synchronization - this activity
        // only executes once all input places have tokens
        var result = new TokenData();
        if (IncomingToken != null)
        {
            foreach (var kvp in IncomingToken.Data)
            {
                result.SetValue(kvp.Key, kvp.Value);
            }
        }
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// System-provided activity for XOR-split (exclusive choice)
/// Routes token to one branch based on conditions
/// </summary>
internal class XorSplitActivity : Activity
{
    public XorSplitActivity(string id)
    {
        Id = id;
    }

    public override Task<TokenData> Execute()
    {
        Log("XOR-split: evaluating decision conditions");
        
        // Pass through incoming token data unchanged
        // The Petri net arc guards determine which output path is taken
        var result = new TokenData();
        if (IncomingToken != null)
        {
            foreach (var kvp in IncomingToken.Data)
            {
                result.SetValue(kvp.Key, kvp.Value);
            }
        }
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// System-provided activity for XOR-join (exclusive choice merge)
/// Merges tokens from alternative branches
/// </summary>
internal class XorJoinActivity : Activity
{
    public XorJoinActivity(string id)
    {
        Id = id;
    }

    public override Task<TokenData> Execute()
    {
        Log("XOR-join: merging alternative branch");
        
        // Pass through incoming token data unchanged
        var result = new TokenData();
        if (IncomingToken != null)
        {
            foreach (var kvp in IncomingToken.Data)
            {
                result.SetValue(kvp.Key, kvp.Value);
            }
        }
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// System-provided activity for workflow completion
/// Moves token to sink place
/// </summary>
internal class EndActivity : Activity
{
    public EndActivity(string id)
    {
        Id = id;
    }

    public override Task<TokenData> Execute()
    {
        Log("End: workflow completion");
        
        // Pass through incoming token data unchanged
        var result = new TokenData();
        if (IncomingToken != null)
        {
            foreach (var kvp in IncomingToken.Data)
            {
                result.SetValue(kvp.Key, kvp.Value);
            }
        }
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// System-provided activity for while-loop cycling
/// Routes token back to loop body based on condition evaluation
/// </summary>
internal class WhileLoopActivity : Activity
{
    public WhileLoopActivity(string id)
    {
        Id = id;
    }

    public override Task<TokenData> Execute()
    {
        Log($"[WhileLoop {Id}] EXECUTING - IncomingToken exists: {IncomingToken != null}");
        
        // Pass through incoming token data unchanged
        // The Petri net arc guards determine if token loops back or exits
        var result = new TokenData();
        if (IncomingToken != null)
        {
            foreach (var kvp in IncomingToken.Data)
            {
                result.SetValue(kvp.Key, kvp.Value);
            }
        }
        
        Log($"[WhileLoop {Id}] RETURNING token");
        return Task.FromResult(result);
    }
}

/// <summary>
/// System-provided activity for simple pass-through (no operation)
/// Used for routing tokens without evaluation or transformation
/// </summary>
internal class PassthroughActivity : Activity
{
    public PassthroughActivity(string id)
    {
        Id = id;
    }

    public override Task<TokenData> Execute()
    {
        Log($"[Passthrough {Id}] routing token");
        
        // Pass through incoming token data unchanged
        var result = new TokenData();
        if (IncomingToken != null)
        {
            foreach (var kvp in IncomingToken.Data)
            {
                result.SetValue(kvp.Key, kvp.Value);
            }
        }
        
        return Task.FromResult(result);
    }
}

/// <summary>
/// System-provided activity for while-loop condition evaluation
/// Routes token to loop body or exit based on guard conditions
/// </summary>
internal class IterateConditionActivity : Activity
{
    public IterateConditionActivity(string id)
    {
        Id = id;
    }

    public override Task<TokenData> Execute()
    {
        Log("Iterate-condition: evaluating loop condition");
        
        // Pass through incoming token data unchanged
        // The Petri net arc guards determine if token loops back or exits
        var result = new TokenData();
        if (IncomingToken != null)
        {
            foreach (var kvp in IncomingToken.Data)
            {
                result.SetValue(kvp.Key, kvp.Value);
            }
        }
        
        return Task.FromResult(result);
    }
}

