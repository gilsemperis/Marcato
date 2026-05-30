using FluentAssertions;
using Marcato.PetriNet;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

// Sets a fixed value on the token under the given key
file class SetValueActivity(string key, object value) : Activity
{
    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var result = CopyData(incomingToken);
        result.SetValue(key, value);
        return Task.FromResult(result);
    }
}

// Copies "input" → "child_saw" so the parent can verify the child received it
file class CaptureInputActivity : Activity
{
    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var result = CopyData(incomingToken);
        if (incomingToken.Data.TryGetValue("input", out var val))
            result.SetValue("child_saw", val);
        return Task.FromResult(result);
    }
}

// Throws unconditionally — used to simulate a failing child workflow
file class AlwaysFailActivity : Activity
{
    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
        => throw new InvalidOperationException("Intentional failure");
}

public class SubWorkflowActivityTests
{
    private static (WorkflowEngine Engine, InMemoryWorkflowEventLog Store) CreateEngine()
    {
        var store = new InMemoryWorkflowEventLog();
        return (new WorkflowEngine(eventLog: store), store);
    }

    private static WorkflowNet BuildChild(string name, params Activity[] activities)
    {
        var builder = new ActivityWorkflowBuilder(name);
        foreach (var a in activities)
            builder.Activity(a);
        return builder.Build();
    }

    [Fact]
    public async Task SubWorkflow_Should_RunChildWorkflowToCompletion()
    {
        var (engine, store) = CreateEngine();
        var child = BuildChild("child", new LogActivity("child-step"));
        var parent = new ActivityWorkflowBuilder("parent")
            .Activity(new SubWorkflowActivity(child, engine))
            .Build();

        var instance = engine.CreateInstance(parent, "parent-001");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        completed.IsComplete.Should().BeTrue();

        var events = await store.ReadInstanceAsync("parent-001");
        events.Should().ContainSingle(e => e is WorkflowStartedEvent);
        events.Should().ContainSingle(e => e is WorkflowCompletedEvent);
        events.OfType<TransitionCompletedEvent>().Should().Contain(e => e.ActivityId == "child");
    }

    [Fact]
    public async Task SubWorkflow_Should_PassParentTokenDataToChild()
    {
        var (engine, store) = CreateEngine();
        // CaptureInputActivity echoes "input" as "child_saw" in its output token;
        // SubWorkflowActivity returns that as its own output, visible in OutputData.
        var child = BuildChild("child", new CaptureInputActivity());
        var parent = new ActivityWorkflowBuilder("parent")
            .Activity(new SetValueActivity("input", "hello"))
            .Activity(new SubWorkflowActivity(child, engine))
            .Build();

        var instance = engine.CreateInstance(parent, "parent-002");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("parent-002");
        var subEvent = events.OfType<TransitionCompletedEvent>().First(e => e.ActivityId == "child");
        subEvent.OutputData.Should().ContainKey("child_saw");
        subEvent.OutputData["child_saw"].Should().Be("hello");
    }

    [Fact]
    public async Task SubWorkflow_Should_ReturnChildOutputToParent()
    {
        var (engine, store) = CreateEngine();
        var child = BuildChild("child", new SetValueActivity("child_result", 42));
        var parent = new ActivityWorkflowBuilder("parent")
            .Activity(new SubWorkflowActivity(child, engine))
            .Build();

        var instance = engine.CreateInstance(parent, "parent-003");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("parent-003");
        var subEvent = events.OfType<TransitionCompletedEvent>().First(e => e.ActivityId == "child");
        subEvent.OutputData.Should().ContainKey("child_result");
        subEvent.OutputData["child_result"].Should().Be(42);
    }

    [Fact]
    public async Task SubWorkflow_Should_PropagateChildFailure()
    {
        var (engine, store) = CreateEngine();
        var child = BuildChild("failing-child", new AlwaysFailActivity());
        var parent = new ActivityWorkflowBuilder("parent")
            .Activity(new SubWorkflowActivity(child, engine))
            .Build();

        var instance = engine.CreateInstance(parent, "parent-004");
        var completed = await engine.ExecuteToCompletion(instance);

        // Neither child nor parent defines a compensator, so both abort as plain failures;
        // the SubWorkflowActivity surfaces the child's failure to the parent.
        completed.Status.Should().Be(WorkflowInstanceStatus.Failed);
        completed.Error.Should().NotBeNull();
        completed.Error!.Message.Should().Contain("failing-child");

        var events = await store.ReadInstanceAsync("parent-004");
        events.OfType<TransitionFailedEvent>().Should().ContainSingle(e => e.ActivityId == "failing-child");
        events.Should().ContainSingle(e => e is WorkflowFailedEvent);
    }

    [Fact]
    public async Task SubWorkflow_Should_BeComposableWithSurroundingActivities()
    {
        var (engine, store) = CreateEngine();
        var child = BuildChild("child", new SetValueActivity("enriched", true));
        var parent = new ActivityWorkflowBuilder("parent")
            .Activity(new LogActivity("before"))
            .Activity(new SubWorkflowActivity(child, engine))
            .Activity(new LogActivity("after"))
            .Build();

        var instance = engine.CreateInstance(parent, "parent-005");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("parent-005");
        var transitions = events.OfType<TransitionCompletedEvent>().ToList();
        transitions.Should().Contain(e => e.ActivityId == "before");
        transitions.Should().Contain(e => e.ActivityId == "child");
        transitions.Should().Contain(e => e.ActivityId == "after");

        var beforeSeq = transitions.First(e => e.ActivityId == "before").SequenceNumber;
        var subSeq    = transitions.First(e => e.ActivityId == "child").SequenceNumber;
        var afterSeq  = transitions.First(e => e.ActivityId == "after").SequenceNumber;
        beforeSeq.Should().BeLessThan(subSeq);
        subSeq.Should().BeLessThan(afterSeq);
    }

    [Fact]
    public async Task SubWorkflow_Should_BeUsableViaBuilderMethod()
    {
        var (engine, store) = CreateEngine();
        var child = BuildChild("child", new SetValueActivity("from_child", "yes"));
        var parent = new ActivityWorkflowBuilder("parent")
            .SubWorkflow(child, engine)
            .Build();

        var instance = engine.CreateInstance(parent, "parent-006");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("parent-006");
        var subEvent = events.OfType<TransitionCompletedEvent>().First(e => e.ActivityId == "child");
        subEvent.OutputData.Should().ContainKey("from_child");
        subEvent.OutputData["from_child"].Should().Be("yes");
    }

    [Fact]
    public async Task SubWorkflow_Should_SupportNestedSubWorkflows()
    {
        var (engine, store) = CreateEngine();
        // grandchild sets depth=2, overwriting child's depth=1
        var grandchild = BuildChild("grandchild", new SetValueActivity("depth", 2));
        var child = BuildChild("child",
            new SetValueActivity("depth", 1),
            new SubWorkflowActivity(grandchild, engine));

        var parent = new ActivityWorkflowBuilder("parent")
            .Activity(new SubWorkflowActivity(child, engine))
            .Build();

        var instance = engine.CreateInstance(parent, "parent-007");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        // Parent store sees the child sub-workflow; grandchild is internal to the child engine
        var events = await store.ReadInstanceAsync("parent-007");
        var subEvent = events.OfType<TransitionCompletedEvent>().First(e => e.ActivityId == "child");
        subEvent.OutputData.Should().ContainKey("depth");
        subEvent.OutputData["depth"].Should().Be(2);
    }
}
