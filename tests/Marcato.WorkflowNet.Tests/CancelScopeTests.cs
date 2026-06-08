using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Marcato.PetriNet;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

/// <summary>
/// Modeled cancellation regions (CancelScope, van der Aalst's Cancel Region) — see
/// docs/CancellationDesign.md. While a region's body is parked on a wait, a correlated cancel
/// message drains every in-flight token in the region and routes to the onCancel branch; if no
/// cancel arrives, the region completes normally and flow continues past it.
/// </summary>
public class CancelScopeTests
{
    private sealed class Tracker
    {
        private readonly HashSet<string> _ran = new();
        private readonly object _gate = new();
        public void Mark(string id) { lock (_gate) _ran.Add(id); }
        public bool Ran(string id) { lock (_gate) return _ran.Contains(id); }
    }

    private sealed class MarkActivity : Activity
    {
        private readonly Tracker _t;
        public MarkActivity(string id, Tracker t) { Id = id; _t = t; }
        public override Task<TokenData> Execute(IActivityContext ctx, IToken token)
        {
            _t.Mark(Id);
            return Task.FromResult(CopyData(token));
        }
    }

    private static (WorkflowEngine Engine, Tracker T) NewEngine()
    {
        var engine = new WorkflowEngine(
            eventLog: new InMemoryWorkflowEventLog(),
            snapshotStore: new InMemorySnapshotStore(),
            correlationStore: new InMemoryCorrelationStore());
        return (engine, new Tracker());
    }

    // region body: A (auto) → W (message wait on "body-msg"); cancellable by "cancel-region".
    private static WorkflowNet BuildNet(Tracker t)
        => new ActivityWorkflowBuilder("cancel-scope")
            .CancelScope("region", cancelMessageType: "cancel-region", correlationKey: "corr",
                body: b => b
                    .Activity(new MarkActivity("A", t))
                    .MessageActivity(new MarkActivity("W", t), "body-msg", "corr"),
                onCancel: c => c.Activity(new MarkActivity("onCancel", t)))
            .Activity(new MarkActivity("after", t))
            .Build();

    [Fact]
    public async Task CancelScope_CancelWhileParked_DrainsRegion_RoutesToOnCancel()
    {
        var (engine, t) = NewEngine();
        var net = BuildNet(t);
        var inst = engine.CreateInstance(net, "cs-cancel",
            new Dictionary<string, object> { ["corr"] = "X1" });

        // A runs, then the body parks on its wait (alongside the cancel wait).
        await engine.ExecuteToCompletion(inst);
        inst.Status.Should().Be(WorkflowInstanceStatus.Waiting);
        t.Ran("A").Should().BeTrue();
        t.Ran("W").Should().BeFalse();

        // Deliver the cancel: the region drains and routes to onCancel; the instance completes.
        var resumed = await engine.Resume(net, "cancel-region", "X1");

        resumed.Should().NotBeNull();
        resumed!.Status.Should().Be(WorkflowInstanceStatus.Completed);
        t.Ran("onCancel").Should().BeTrue();
        t.Ran("after").Should().BeTrue();     // continuation past the XOR-join still runs
        t.Ran("W").Should().BeFalse();        // the cancelled wait's activity never ran
    }

    [Fact]
    public async Task CancelScope_NoCancel_RegionCompletesNormally()
    {
        var (engine, t) = NewEngine();
        var net = BuildNet(t);
        var inst = engine.CreateInstance(net, "cs-normal",
            new Dictionary<string, object> { ["corr"] = "X1" });

        await engine.ExecuteToCompletion(inst);
        inst.Status.Should().Be(WorkflowInstanceStatus.Waiting);

        // Deliver the body message instead — the region completes the normal way.
        var resumed = await engine.Resume(net, "body-msg", "X1",
            payload: new Dictionary<string, object> { ["reply"] = "ok" });

        resumed.Should().NotBeNull();
        resumed!.Status.Should().Be(WorkflowInstanceStatus.Completed);
        t.Ran("W").Should().BeTrue();          // body wait fired
        t.Ran("after").Should().BeTrue();      // continuation ran
        t.Ran("onCancel").Should().BeFalse();  // cancel path not taken
    }

    [Fact]
    public async Task CancelScope_ForkedBody_CancelDrainsAllConcurrentBranches()
    {
        // A region whose body is a Fork has multiple in-flight tokens at once. The generic interior
        // capture must give the cancel transition a reset arc to every branch place, so one cancel
        // drains them all — not just a single linear token.
        var (engine, t) = NewEngine();
        var net = new ActivityWorkflowBuilder("cancel-scope-fork")
            .CancelScope("region", cancelMessageType: "cancel-region", correlationKey: "corr",
                body: b => b
                    .Fork(f => f
                        .Branch(br => br.Activity(new MarkActivity("A1", t))
                                        .MessageActivity(new MarkActivity("W1", t), "msg-a", "corr"))
                        .Branch(br => br.Activity(new MarkActivity("A2", t))
                                        .MessageActivity(new MarkActivity("W2", t), "msg-b", "corr"))),
                onCancel: c => c.Activity(new MarkActivity("onCancel", t)))
            .Activity(new MarkActivity("after", t))
            .Build();

        var inst = engine.CreateInstance(net, "csf-1",
            new Dictionary<string, object> { ["corr"] = "X1" });

        // Both branches run their first activity, then the region parks (both branch waits + cancel).
        await engine.ExecuteToCompletion(inst);
        inst.Status.Should().Be(WorkflowInstanceStatus.Waiting);
        t.Ran("A1").Should().BeTrue();
        t.Ran("A2").Should().BeTrue();
        t.Ran("W1").Should().BeFalse();
        t.Ran("W2").Should().BeFalse();

        // One cancel drains both concurrent branch tokens and routes to onCancel.
        var resumed = await engine.Resume(net, "cancel-region", "X1");

        resumed.Should().NotBeNull();
        resumed!.Status.Should().Be(WorkflowInstanceStatus.Completed);
        t.Ran("onCancel").Should().BeTrue();
        t.Ran("after").Should().BeTrue();
        t.Ran("W1").Should().BeFalse();   // neither concurrent branch wait survived the drain
        t.Ran("W2").Should().BeFalse();
    }

    [Fact]
    public async Task CancelScope_NestedInDecisionBranch_CancelsThatRegion()
    {
        // BranchBuilder.CancelScope: a cancel scope authored inside a Decision branch. The taken
        // branch parks in its region; a cancel drains it and the decision's XOR-join continues.
        var (engine, t) = NewEngine();
        var net = new ActivityWorkflowBuilder("cancel-scope-nested")
            .Decision("route", d => d
                .Then(ctx => ctx.TryGetValue("vip", out var v) && v is true,
                    then => then.CancelScope("region", "cancel-region", "corr",
                        body: b => b.Activity(new MarkActivity("A", t))
                                    .MessageActivity(new MarkActivity("W", t), "body-msg", "corr"),
                        onCancel: c => c.Activity(new MarkActivity("onCancel", t))))
                .Else(els => els.Activity(new MarkActivity("elseBranch", t))))
            .Activity(new MarkActivity("after", t))
            .Build();

        var inst = engine.CreateInstance(net, "csn-1",
            new Dictionary<string, object> { ["vip"] = true, ["corr"] = "X1" });

        await engine.ExecuteToCompletion(inst);
        inst.Status.Should().Be(WorkflowInstanceStatus.Waiting);   // parked in the Then-branch region
        t.Ran("A").Should().BeTrue();
        t.Ran("elseBranch").Should().BeFalse();

        var resumed = await engine.Resume(net, "cancel-region", "X1");

        resumed.Should().NotBeNull();
        resumed!.Status.Should().Be(WorkflowInstanceStatus.Completed);
        t.Ran("onCancel").Should().BeTrue();
        t.Ran("after").Should().BeTrue();
        t.Ran("W").Should().BeFalse();
    }

    [Fact]
    public void CancelScope_ProducesAStructurallyValidWorkflowNet()
    {
        var net = BuildNet(new Tracker());
        net.ValidateWorkflowNet().IsValid.Should().BeTrue();
    }
}
