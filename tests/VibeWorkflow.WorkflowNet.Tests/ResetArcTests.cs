using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using VibeWorkflow.PetriNet;
using Xunit;

namespace VibeWorkflow.WorkflowNet.Tests;

// Passthrough: carries incoming data forward unchanged.
public class ResetPassActivity : Activity
{
    public ResetPassActivity(string id) { Id = id; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
        => Task.FromResult(CopyData(incomingToken));
}

// Passthrough that also stamps a key — used to mark tokens that live only in the
// side place a reset arc drains, so we can prove PreserveTokenData behaviour.
public class ResetTagActivity : Activity
{
    private readonly string _key;
    private readonly string _value;

    public ResetTagActivity(string id, string key, string value)
    {
        Id = id;
        _key = key;
        _value = value;
    }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var data = CopyData(incomingToken);
        data.SetValue(_key, _value);
        return Task.FromResult(data);
    }
}

public class ResetArcTests
{
    private static (WorkflowEngine Engine, InMemoryWorkflowEventStore Store) CreateEngine()
    {
        var store = new InMemoryWorkflowEventStore();
        return (new WorkflowEngine(eventStore: store), store);
    }

    [Fact]
    public async Task ResetArc_DoesNotDeadlock_WhenResetPlaceEmpty()
    {
        // The reset place is never populated (output arc guard is always false).
        // Before the fix the cleanup transition deadlocked because the reset arc
        // was (incorrectly) gated on the empty place having a token.
        var net = new WorkflowBuilder("reset-empty")
            .AddSourcePlace("S")
            .AddPlace("P1")
            .AddPlace("scratch")
            .AddSinkPlace("Sink")
            .AddTransition("t1")
            .AddTransition("tc")
            .AddArc("S", "t1")
            .AddArc("t1", "P1")
            .AddArc("t1", "scratch", _ => false)
            .AddArc("P1", "tc")
            .AddResetArc("scratch", "tc")
            .AddArc("tc", "Sink")
            .Build();

        net.RegisterTransitionActivity("t1", new ResetPassActivity("t1"));
        net.RegisterTransitionActivity("tc", new ResetPassActivity("tc"));

        var (engine, _) = CreateEngine();
        var instance = engine.CreateInstance(net, "reset-empty-1");
        var done = await engine.ExecuteToCompletion(instance);

        done.Status.Should().Be(WorkflowInstanceStatus.Completed);
        instance.Marking.CountAt(instance.Workflow.SinkPlace!).Should().Be(1);
        instance.Marking.CountAt(instance.Workflow.GetPlace("scratch")).Should().Be(0);
    }

    [Fact]
    public async Task ResetArc_DrainsNonEmptyPlace_AndCompletes()
    {
        // t1 seeds 3 tokens into the side place; the cleanup transition (gated by
        // its normal P1 trigger) must drain all of them when it fires.
        var net = new WorkflowBuilder("reset-drain")
            .AddSourcePlace("S")
            .AddPlace("P1")
            .AddPlace("scratch")
            .AddSinkPlace("Sink")
            .AddTransition("t1")
            .AddTransition("tc")
            .AddArc("S", "t1")
            .AddArc("t1", "P1")
            .AddArc("t1", "scratch", 3)
            .AddArc("P1", "tc")
            .AddResetArc("scratch", "tc")
            .AddArc("tc", "Sink")
            .Build();

        net.RegisterTransitionActivity("t1", new ResetPassActivity("t1"));
        net.RegisterTransitionActivity("tc", new ResetPassActivity("tc"));

        var (engine, _) = CreateEngine();
        var instance = engine.CreateInstance(net, "reset-drain-1");
        var done = await engine.ExecuteToCompletion(instance);

        done.Status.Should().Be(WorkflowInstanceStatus.Completed);
        instance.Marking.CountAt(instance.Workflow.SinkPlace!).Should().Be(1);
        instance.Marking.CountAt(instance.Workflow.GetPlace("scratch")).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResetArc_PreserveTokenData_ControlsWhetherDrainedDataReachesTransition(bool preserve)
    {
        // AND-split: the "flow" branch produces the cleanup trigger; the "fill"
        // branch stamps {drainedMarker} onto a token that lives ONLY in `scratch`.
        // The trigger token never carries that key, so its presence in the cleanup
        // transition's output proves it came through the reset arc.
        var net = new WorkflowBuilder($"reset-preserve-{preserve}")
            .AddSourcePlace("S")
            .AddPlace("flowP")
            .AddPlace("fillP")
            .AddPlace("trigger")
            .AddPlace("scratch")
            .AddSinkPlace("Sink")
            .AddTransition("tseed")
            .AddTransition("tgate")
            .AddTransition("tfill")
            .AddTransition("tc")
            .AddArc("S", "tseed")
            .AddArc("tseed", "flowP")
            .AddArc("tseed", "fillP")
            .AddArc("flowP", "tgate")
            .AddArc("tgate", "trigger")
            .AddArc("fillP", "tfill")
            .AddArc("tfill", "scratch")
            .AddArc("trigger", "tc")
            .AddResetArc("scratch", "tc", preserveTokenData: preserve)
            .AddArc("tc", "Sink")
            .Build();

        net.RegisterTransitionActivity("tseed", new ResetPassActivity("tseed"));
        net.RegisterTransitionActivity("tgate", new ResetPassActivity("tgate"));
        net.RegisterTransitionActivity("tfill", new ResetTagActivity("tfill", "drainedMarker", "X"));
        net.RegisterTransitionActivity("tc", new ResetPassActivity("tc"));

        var (engine, store) = CreateEngine();
        var instanceId = $"reset-preserve-{preserve}-1";
        var instance = engine.CreateInstance(net, instanceId);
        var done = await engine.ExecuteToCompletion(instance);

        done.Status.Should().Be(WorkflowInstanceStatus.Completed);
        instance.Marking.CountAt(instance.Workflow.SinkPlace!).Should().Be(1);
        instance.Marking.CountAt(instance.Workflow.GetPlace("scratch")).Should().Be(0);

        var events = await store.LoadAsync(instanceId);
        var cleanup = events.OfType<TransitionCompletedEvent>().Single(e => e.TransitionId == "tc");
        cleanup.OutputData.ContainsKey("drainedMarker").Should().Be(preserve);
    }

    [Fact]
    public void ValidateWorkflowNet_Flags_TransitionWithOnlyResetInput()
    {
        // `tbad` has only a reset input — no normal/read trigger — so it can never
        // fire. This must be caught at validation time.
        var net = new WorkflowBuilder("reset-only-invalid")
            .AddSourcePlace("S")
            .AddPlace("scratch")
            .AddSinkPlace("Sink")
            .AddTransition("t1")
            .AddTransition("tbad")
            .AddArc("S", "t1")
            .AddArc("t1", "scratch")
            .AddArc("t1", "Sink")
            .AddResetArc("scratch", "tbad")
            .AddArc("tbad", "Sink")
            .Build();

        var result = net.ValidateWorkflowNet();

        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(i => i.Contains("tbad") && i.Contains("reset"));
    }
}
