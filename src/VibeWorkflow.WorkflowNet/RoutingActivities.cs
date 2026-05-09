using System.Threading.Tasks;
using VibeWorkflow.PetriNet;

namespace VibeWorkflow.WorkflowNet;

internal class AndSplitActivity : Activity
{
    public AndSplitActivity(string id) { Id = id; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "AND-split: routing token to parallel branches");
        return Task.FromResult(CopyData(incomingToken));
    }
}

internal class AndJoinActivity : Activity
{
    public AndJoinActivity(string id) { Id = id; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "AND-join: synchronizing parallel branches");
        return Task.FromResult(CopyData(incomingToken));
    }
}

internal class XorSplitActivity : Activity
{
    public XorSplitActivity(string id) { Id = id; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "XOR-split: evaluating decision conditions");
        return Task.FromResult(CopyData(incomingToken));
    }
}

internal class XorJoinActivity : Activity
{
    public XorJoinActivity(string id) { Id = id; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "XOR-join: merging alternative branch");
        return Task.FromResult(CopyData(incomingToken));
    }
}

internal class EndActivity : Activity
{
    public EndActivity(string id) { Id = id; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "End: workflow completion");
        return Task.FromResult(CopyData(incomingToken));
    }
}

internal class PassthroughActivity : Activity
{
    public PassthroughActivity(string id) { Id = id; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, $"[Passthrough {Id}] routing token");
        return Task.FromResult(CopyData(incomingToken));
    }
}

internal class RepeatConditionActivity : Activity
{
    public RepeatConditionActivity(string id) { Id = id; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "Repeat-condition: evaluating loop condition");
        return Task.FromResult(CopyData(incomingToken));
    }
}
