using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Marcato.PetriNet;

namespace Marcato.WorkflowNet;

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
    // Raw branch guards in declaration order. Used ONLY to warn when an author's guards overlap —
    // routing is handled by the first-match-exclusive arc guards the DecisionBuilder wires, so this
    // list never decides which branch is taken.
    private readonly List<Func<IDictionary<string, object>, bool>> _branchGuards = new();
    private readonly string _decisionId;

    public XorSplitActivity(string id, string? decisionId = null)
    {
        Id = id;
        _decisionId = decisionId ?? id;
    }

    /// <summary>Record a branch's raw guard (in declaration order) for the overlap diagnostic.</summary>
    internal void AddBranchGuard(Func<IDictionary<string, object>, bool> guard) => _branchGuards.Add(guard);

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        WarnIfGuardsOverlap(context, incomingToken);
        Log(context, "XOR-split: evaluating decision conditions");
        return Task.FromResult(CopyData(incomingToken));
    }

    // First-match-wins makes overlapping guards harmless to routing, but an overlap usually means
    // the author didn't intend two conditions to be simultaneously true. Surface it as a warning so
    // the silent "I picked the first one" doesn't hide an authoring mistake.
    private void WarnIfGuardsOverlap(IActivityContext context, IToken token)
    {
        if (_branchGuards.Count < 2) return;

        var matched = new List<int>();
        for (var i = 0; i < _branchGuards.Count; i++)
        {
            try
            {
                if (_branchGuards[i](token.Data)) matched.Add(i + 1); // 1-based for the message
            }
            catch
            {
                // Advisory check only: a guard that throws on this token is left to the real
                // arc-guard evaluation to surface. Never let the diagnostic destabilize the run.
            }
        }

        if (matched.Count > 1)
            context.Logger.LogWarning(
                "Decision '{Decision}': branch guards are not mutually exclusive — {Count} matched (branches {Branches}); first-match-wins routed to branch {Winner}.",
                _decisionId, matched.Count, string.Join(", ", matched), matched[0]);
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
