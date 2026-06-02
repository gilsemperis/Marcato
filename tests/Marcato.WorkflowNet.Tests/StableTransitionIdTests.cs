using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Marcato.PetriNet;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

file sealed class Noop : Activity
{
    public Noop(string id) => Id = id;
    public override Task<TokenData> Execute(IActivityContext ctx, IToken t) => Task.FromResult(CopyData(t));
}

/// <summary>
/// Under <see cref="ActivityWorkflowBuilder.WithStableTransitionIds"/>, the synthetic constructs
/// (Fork / ReceiveOrTimeout / RecoveryPoint / SubWorkflow) must derive deterministic transition ids
/// from the caller-supplied id rather than a GUID — otherwise a serialized workflow would get
/// different ids on every reload and break event-log / snapshot keying. Without stable mode, the
/// GUID suffixes must still keep repeated constructs unique.
/// </summary>
public class StableTransitionIdTests
{
    private static List<string> Ids(WorkflowNet net) => net.Transitions.Select(t => t.Id).OrderBy(x => x).ToList();

    [Fact]
    public void Fork_StableIds_AreDeterministic()
    {
        WorkflowNet Build() => new ActivityWorkflowBuilder("wf").WithStableTransitionIds()
            .Fork("split", f => f
                .Branch(b => b.Activity(new Noop("left")))
                .Branch(b => b.Activity(new Noop("right"))))
            .Build();

        Ids(Build()).Should().Equal(Ids(Build()));
        Ids(Build()).Should().Contain(new[] { "split", "split_join", "left", "right" });
    }

    [Fact]
    public void ReceiveOrTimeout_StableIds_AreDeterministic()
    {
        WorkflowNet Build() => new ActivityWorkflowBuilder("wf").WithStableTransitionIds()
            .ReceiveOrTimeout("await", "approval", "reqId",
                onReply: r => r.Activity(new Noop("approved")),
                timeout: TimeSpan.FromMinutes(5),
                onTimeout: t => t.Activity(new Noop("expired")))
            .Build();

        Ids(Build()).Should().Equal(Ids(Build()));
        Ids(Build()).Should().Contain(new[]
        {
            "await_receive", "await_timeout", "await_receive_merge", "await_timeout_merge",
        });
    }

    [Fact]
    public void RecoveryPoint_StableIds_AreDeterministic()
    {
        WorkflowNet Build() => new ActivityWorkflowBuilder("wf").WithStableTransitionIds()
            .RecoveryPoint("scope", b => b.Activity(new Noop("body")))
            .Build();

        Ids(Build()).Should().Equal(Ids(Build()));
        Ids(Build()).Should().Contain(new[] { "scope_rp_enter", "scope_rp_exit", "body" });
    }

    [Fact]
    public void SubWorkflow_StableId_IsDeterministic()
    {
        var child = new ActivityWorkflowBuilder("child").WithStableTransitionIds()
            .Activity(new Noop("child-step")).Build();
        var engine = new WorkflowEngine();

        WorkflowNet Build() => new ActivityWorkflowBuilder("parent").WithStableTransitionIds()
            .SubWorkflow("call-child", child, engine)
            .Build();

        Ids(Build()).Should().Equal(Ids(Build()));
        Ids(Build()).Should().Contain("call-child");
    }

    [Fact]
    public void WithoutStableIds_RepeatedSyntheticConstructs_DoNotCollide()
    {
        // No WithStableTransitionIds: GUID suffixes keep two forks' synthetic ids unique, so the
        // builder doesn't throw on a duplicate transition id.
        var act = () => new ActivityWorkflowBuilder("wf")
            .Fork(f => f.Branch(b => b.Activity(new Noop("a"))))
            .Fork(f => f.Branch(b => b.Activity(new Noop("b"))))
            .Build();

        act.Should().NotThrow();
    }
}
