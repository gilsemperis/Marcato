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
    public void CancelScope_ProducesAStructurallyValidWorkflowNet()
    {
        var net = BuildNet(new Tracker());
        net.ValidateWorkflowNet().IsValid.Should().BeTrue();
    }
}
