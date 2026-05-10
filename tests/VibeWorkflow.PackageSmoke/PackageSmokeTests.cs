using FluentAssertions;
using VibeWorkflow.PetriNet;
using VibeWorkflow.WorkflowNet;

namespace VibeWorkflow.PackageSmoke;

// Minimal activities — verifies Activity base class is exported correctly
public class StepActivity : Activity
{
    private readonly string _key;
    public StepActivity(string key) { _key = key; Id = key; }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, $"Executed {_key}");
        var result = CopyData(incomingToken);
        result.SetValue(_key, true);
        return result;
    }
}

public class CountingActivity : Activity
{
    public CountingActivity() { Id = "counter"; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var result = CopyData(incomingToken);
        result.TryGetValue<int>("count", out var n);
        result.SetValue("count", n + 1);
        Log(context, $"count is now {n + 1}");
        return Task.FromResult(result);
    }
}

/// <summary>
/// Smoke tests that execute against the locally-published NuGet packages,
/// not project references. A build failure here means the package is
/// missing types or has an incomplete public API surface.
/// </summary>
public class PackageSmokeTests
{
    [Fact]
    public async Task Package_SequentialWorkflow_CompletesSuccessfully()
    {
        var workflow = new ActivityWorkflowBuilder("smoke-sequential")
            .Activity(new StepActivity("a"))
            .Activity(new StepActivity("b"))
            .Activity(new StepActivity("c"))
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "smoke-seq-001");
        await engine.ExecuteToCompletion(instance);

        instance.Status.Should().Be(WorkflowInstanceStatus.Completed);
        instance.ExecutionLog.Should().Contain(l => l.Contains("Executed a"));
        instance.ExecutionLog.Should().Contain(l => l.Contains("Executed b"));
        instance.ExecutionLog.Should().Contain(l => l.Contains("Executed c"));
    }

    [Fact]
    public async Task Package_ForkWorkflow_CompletesSuccessfully()
    {
        var workflow = new ActivityWorkflowBuilder("smoke-fork")
            .Fork(fork => fork
                .Branch(b => b.Activity(new StepActivity("branch-1")))
                .Branch(b => b.Activity(new StepActivity("branch-2")))
            )
            .Activity(new StepActivity("join-step"))
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "smoke-fork-001");
        await engine.ExecuteToCompletion(instance);

        instance.Status.Should().Be(WorkflowInstanceStatus.Completed);
        instance.ExecutionLog.Should().Contain(l => l.Contains("Executed branch-1"));
        instance.ExecutionLog.Should().Contain(l => l.Contains("Executed branch-2"));
        instance.ExecutionLog.Should().Contain(l => l.Contains("Executed join-step"));
    }

    [Fact]
    public async Task Package_DecisionWorkflow_RoutesCorrectly()
    {
        var workflow = new ActivityWorkflowBuilder("smoke-decision")
            .Activity(new StepActivity("check"))
            .Decision("route", d => d
                .Then(ctx => ctx.TryGetValue("go-high", out object? v) && v is true,
                    high => high.Activity(new StepActivity("high-path")))
                .Else(low => low.Activity(new StepActivity("low-path")))
            )
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "smoke-decision-001",
            new Dictionary<string, object> { ["go-high"] = true });
        await engine.ExecuteToCompletion(instance);

        instance.Status.Should().Be(WorkflowInstanceStatus.Completed);
        instance.ExecutionLog.Should().Contain(l => l.Contains("Executed high-path"));
        instance.ExecutionLog.Should().NotContain(l => l.Contains("Executed low-path"));
    }

    [Fact]
    public async Task Package_RepeatWorkflow_LoopsCorrectly()
    {
        var workflow = new ActivityWorkflowBuilder("smoke-repeat")
            .Repeat("count-to-3", r => r
                .While(ctx => ctx.TryGetValue("count", out object? v) && v is int n && n < 3,
                    body => body.Activity(new CountingActivity()))
            )
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "smoke-repeat-001",
            new Dictionary<string, object> { ["count"] = 0 });
        await engine.ExecuteToCompletion(instance);

        instance.Status.Should().Be(WorkflowInstanceStatus.Completed);
        instance.ExecutionLog.Count(l => l.Contains("counter:")).Should().Be(3);
    }

    [Fact]
    public async Task Package_EventStore_PublishesEvents()
    {
        var eventStore = new InMemoryWorkflowEventStore();
        var workflow = new ActivityWorkflowBuilder("smoke-events")
            .Activity(new StepActivity("step"))
            .Build();

        var engine = new WorkflowEngine(eventStore: eventStore);
        var instance = engine.CreateInstance(workflow, "smoke-events-001");
        await engine.ExecuteToCompletion(instance);

        var events = await eventStore.LoadAsync("smoke-events-001");
        events.Should().ContainSingle(e => e is WorkflowStartedEvent);
        events.Should().ContainSingle(e => e is WorkflowCompletedEvent);
        events.OfType<TransitionCompletedEvent>().Should().NotBeEmpty();
    }

    [Fact]
    public async Task Package_SnapshotPolicy_TakesSnapshots()
    {
        var snapshotStore = new InMemorySnapshotStore();
        var workflow = new ActivityWorkflowBuilder("smoke-snapshots")
            .Activity(new StepActivity("s1"))
            .Activity(new StepActivity("s2"))
            .Build();

        var engine = new WorkflowEngine(
            snapshotStore: snapshotStore,
            snapshotPolicy: new AlwaysSnapshotPolicy());

        var instance = engine.CreateInstance(workflow, "smoke-snap-001");
        await engine.ExecuteToCompletion(instance);

        var snapshot = await snapshotStore.LoadLatestAsync("smoke-snap-001");
        snapshot.Should().NotBeNull();
        snapshot!.WorkflowInstanceId.Should().Be("smoke-snap-001");
    }
}
