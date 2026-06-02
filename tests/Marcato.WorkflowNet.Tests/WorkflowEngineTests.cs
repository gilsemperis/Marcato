using FluentAssertions;
using Marcato.PetriNet;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

public class LogActivity : Activity
{
    private readonly string _message;

    public LogActivity(string message)
    {
        _message = message;
        Id = message;
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, $"Executing: {_message}");
        var result = CopyData(incomingToken);
        result.SetValue($"log_{Id}", $"Executed {_message}");
        return result;
    }
}

public class IncrementCounterActivity : Activity
{
    public IncrementCounterActivity()
    {
        Id = nameof(IncrementCounterActivity);
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "Incrementing counter");
        var result = CopyData(incomingToken);

        if (result.TryGetValue<int>("counter", out var count))
            result.SetValue("counter", count + 1);
        else
            result.SetValue("counter", 1);

        return result;
    }
}

public class ConditionalActivity : Activity
{
    private readonly Func<IDictionary<string, object>, bool> _condition;
    private readonly string _trueBranch;
    private readonly string _falseBranch;

    public ConditionalActivity(string id, Func<IDictionary<string, object>, bool> condition, string trueBranch, string falseBranch)
    {
        Id = id;
        _condition = condition;
        _trueBranch = trueBranch;
        _falseBranch = falseBranch;
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var result = CopyData(incomingToken);
        var conditionMet = _condition(incomingToken.Data);

        if (conditionMet)
        {
            Log(context, $"Condition TRUE: {_trueBranch}");
            result.SetValue("condition_result", _trueBranch);
        }
        else
        {
            Log(context, $"Condition FALSE: {_falseBranch}");
            result.SetValue("condition_result", _falseBranch);
        }

        return result;
    }
}

/// <summary>
/// Test suite for WorkflowEngine execution
/// </summary>
public class WorkflowEngineTests
{
    private static (WorkflowEngine Engine, InMemoryWorkflowEventLog Store) CreateEngine()
    {
        var store = new InMemoryWorkflowEventLog();
        return (new WorkflowEngine(eventLog: store), store);
    }

    [Fact]
    public async Task Engine_Should_ExecuteSimpleSequentialWorkflow()
    {
        var workflow = new ActivityWorkflowBuilder("sequential-test")
            .Start()
            .Activity(new LogActivity("step-1"))
            .Activity(new LogActivity("step-2"))
            .Activity(new LogActivity("step-3"))
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "seq-001");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        completed.IsComplete.Should().BeTrue();

        var events = await store.ReadInstanceAsync("seq-001");
        var transitions = events.OfType<TransitionCompletedEvent>().ToList();
        transitions.Should().Contain(e => e.ActivityId == "step-1");
        transitions.Should().Contain(e => e.ActivityId == "step-2");
        transitions.Should().Contain(e => e.ActivityId == "step-3");

        var step1Seq = transitions.First(e => e.ActivityId == "step-1").SequenceNumber;
        var step2Seq = transitions.First(e => e.ActivityId == "step-2").SequenceNumber;
        var step3Seq = transitions.First(e => e.ActivityId == "step-3").SequenceNumber;
        step1Seq.Should().BeLessThan(step2Seq);
        step2Seq.Should().BeLessThan(step3Seq);
    }

    [Fact]
    public void Engine_CreateInstance_Should_SeedSourceTokenInInstanceMarking()
    {
        var workflow = new ActivityWorkflowBuilder("definition-immutable-create")
            .Start()
            .Activity(new LogActivity("step"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "immutable-create-001");

        // The instance shares the immutable definition and carries its own marking,
        // seeded with a single token on the source place.
        instance.Workflow.Should().BeSameAs(workflow);
        instance.Marking.CountAt(workflow.SourcePlace!).Should().Be(1);
        instance.Marking.CountAt(workflow.SinkPlace!).Should().Be(0);
    }

    [Fact]
    public async Task Engine_Should_KeepInstanceMarkingsIsolated()
    {
        var workflow = new ActivityWorkflowBuilder("definition-immutable-execute")
            .Start()
            .Activity(new LogActivity("step-1"))
            .Activity(new LogActivity("step-2"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instanceA = engine.CreateInstance(workflow, "immutable-exec-a");
        var instanceB = engine.CreateInstance(workflow, "immutable-exec-b");

        var completedA = await engine.ExecuteToCompletion(instanceA);

        completedA.Status.Should().Be(WorkflowInstanceStatus.Completed);
        completedA.IsComplete.Should().BeTrue();

        // Completing A leaves B untouched — the two instances have independent markings.
        instanceB.Status.Should().Be(WorkflowInstanceStatus.Pending);
        instanceB.IsComplete.Should().BeFalse();
        instanceB.Marking.CountAt(workflow.SourcePlace!).Should().Be(1);
        instanceB.Marking.CountAt(workflow.SinkPlace!).Should().Be(0);

        // All instances share the one immutable definition; only the marking differs.
        instanceA.Workflow.Should().BeSameAs(workflow);
        instanceB.Workflow.Should().BeSameAs(workflow);
        instanceA.Marking.Should().NotBeSameAs(instanceB.Marking);
    }

    [Fact]
    public async Task Engine_Should_PassTokenDataThroughActivities()
    {
        var workflow = new ActivityWorkflowBuilder("data-flow-test")
            .Start()
            .Activity(new IncrementCounterActivity())
            .Activity(new IncrementCounterActivity())
            .Activity(new IncrementCounterActivity())
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "data-flow-001", new Dictionary<string, object> { { "initial", "value" } });
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("data-flow-001");
        events.OfType<TransitionCompletedEvent>()
            .Count(e => e.ActivityType == nameof(IncrementCounterActivity))
            .Should().Be(3);
    }

    [Fact]
    public async Task Engine_Should_ExecuteDecisionWorkflow()
    {
        var workflow = new ActivityWorkflowBuilder("decision-test")
            .Start()
            .Activity(new LogActivity("validate"))
            .Decision("check-valid", decision => decision
                .Then(
                    ctx => ctx.TryGetValue("isValid", out object? val) && val is bool b && b,
                    then => then.Activity(new LogActivity("process-valid"))
                )
                .Else(els => els.Activity(new LogActivity("reject")))
            )
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "decision-001",
            new Dictionary<string, object> { { "isValid", true } });
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("decision-001");
        var transitions = events.OfType<TransitionCompletedEvent>().ToList();
        transitions.Should().Contain(e => e.ActivityId == "validate");
        transitions.Should().Contain(e => e.ActivityId == "process-valid");
        transitions.Should().NotContain(e => e.ActivityId == "reject");
    }

    [Fact]
    public async Task Engine_Should_ExecuteForkWorkflow()
    {
        var workflow = new ActivityWorkflowBuilder("fork-test")
            .Start()
            .Activity(new LogActivity("start"))
            .Fork(fork => fork
                .Branch(b => b.Activity(new LogActivity("parallel-1")))
                .Branch(b => b.Activity(new LogActivity("parallel-2")))
                .Branch(b => b.Activity(new LogActivity("parallel-3")))
            )
            .Activity(new LogActivity("join"))
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "fork-001");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("fork-001");
        var transitions = events.OfType<TransitionCompletedEvent>().ToList();
        transitions.Should().Contain(e => e.ActivityId == "parallel-1");
        transitions.Should().Contain(e => e.ActivityId == "parallel-2");
        transitions.Should().Contain(e => e.ActivityId == "parallel-3");
        transitions.Should().Contain(e => e.ActivityId == "join");

        var startSeq = transitions.First(e => e.ActivityId == "start").SequenceNumber;
        var p1Seq    = transitions.First(e => e.ActivityId == "parallel-1").SequenceNumber;
        startSeq.Should().BeLessThan(p1Seq);
    }

    [Fact]
    public async Task Engine_Should_PublishTimestampedEvents()
    {
        var workflow = new ActivityWorkflowBuilder("events-test")
            .Start()
            .Activity(new LogActivity("task-1"))
            .Activity(new LogActivity("task-2"))
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "events-001");
        await engine.ExecuteToCompletion(instance);

        var events = await store.ReadInstanceAsync("events-001");
        events.Should().NotBeEmpty();
        events.Should().AllSatisfy(e => e.Timestamp.Should().BeAfter(DateTime.MinValue));
        events.OfType<TransitionCompletedEvent>()
            .Count(e => e.ActivityType == nameof(LogActivity))
            .Should().Be(2);
    }

    [Fact]
    public async Task Engine_Should_AccessWorkflowVariables()
    {
        var workflowVars = new Dictionary<string, object>
        {
            { "user", "John" },
            { "priority", "high" }
        };

        var workflow = new ActivityWorkflowBuilder("variables-test")
            .Start()
            .Activity(new LogActivity("check-vars"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "vars-001", workflowVars);

        instance.Variables.Should().ContainKey("user");
        instance.Variables["user"].Should().Be("John");
        instance.Variables.Should().ContainKey("priority");
        instance.Variables["priority"].Should().Be("high");

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        completed.Variables.Should().ContainKey("user");
        completed.Variables.Should().ContainKey("priority");
    }

    [Fact]
    public async Task Engine_Should_TrackWorkflowInstanceId()
    {
        var workflow = new ActivityWorkflowBuilder("instance-test")
            .Start()
            .Activity(new LogActivity("track-id"))
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instanceId = "custom-instance-12345";
        var instance = engine.CreateInstance(workflow, instanceId);
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Id.Should().Be(instanceId);

        var events = await store.ReadInstanceAsync(instanceId);
        events.Should().NotBeEmpty();
        events.Should().AllSatisfy(e => e.WorkflowInstanceId.Should().Be(instanceId));
    }

    [Fact]
    public async Task Engine_Should_RecordCreationAndCompletionTime()
    {
        var workflow = new ActivityWorkflowBuilder("timing-test")
            .Start()
            .Activity(new LogActivity("work"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var beforeCreation = DateTime.UtcNow;
        var instance = engine.CreateInstance(workflow, "timing-001");
        var afterCreation = DateTime.UtcNow;

        var beforeExecution = DateTime.UtcNow;
        var completed = await engine.ExecuteToCompletion(instance);
        var afterExecution = DateTime.UtcNow;

        completed.CreatedAt.Should().BeOnOrAfter(beforeCreation);
        completed.CreatedAt.Should().BeOnOrBefore(afterCreation);

        completed.CompletedAt.Should().NotBeNull();
        completed.CompletedAt.Should().BeOnOrAfter(beforeExecution);
        completed.CompletedAt.Should().BeOnOrBefore(afterExecution);
    }

    [Fact]
    public async Task Engine_Should_HandleErrorInActivity()
    {
        var failingActivity = new FailingActivity();

        var workflow = new ActivityWorkflowBuilder("error-test")
            .Start()
            .Activity(new LogActivity("before-error"))
            .Activity(failingActivity)
            .Activity(new LogActivity("after-error"))
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "error-001");
        var completed = await engine.ExecuteToCompletion(instance);

        // No activity defines a compensator, so there is nothing to roll back: the failure
        // stands and the instance ends Failed (compensation is not claimed).
        completed.Status.Should().Be(WorkflowInstanceStatus.Failed);
        completed.Error.Should().NotBeNull();

        var events = await store.ReadInstanceAsync("error-001");
        var transitions = events.OfType<TransitionCompletedEvent>().ToList();
        transitions.Should().Contain(e => e.ActivityId == "before-error");
        events.OfType<TransitionFailedEvent>().Should().NotBeEmpty();
        transitions.Should().NotContain(e => e.ActivityId == "after-error");

        // With no compensators there is no compensation pass.
        events.Should().NotContain(e => e is CompensationStartedEvent);
        events.Should().ContainSingle(e => e is WorkflowFailedEvent);
    }

    [Fact]
    public async Task Engine_Should_PublishEventsToEventStore()
    {
        var eventStore = new InMemoryWorkflowEventLog();

        var workflow = new ActivityWorkflowBuilder("event-store-test")
            .Activity(new LogActivity("step-1"))
            .Activity(new LogActivity("step-2"))
            .Build();

        var engine = new WorkflowEngine(eventLog: eventStore);
        var instance = engine.CreateInstance(workflow, "event-store-001");
        await engine.ExecuteToCompletion(instance);

        var events = await eventStore.ReadInstanceAsync("event-store-001");

        events.Should().ContainSingle(e => e is WorkflowStartedEvent);
        events.Should().ContainSingle(e => e is WorkflowCompletedEvent);
        events.OfType<TransitionStartedEvent>().Should().NotBeEmpty();
        events.OfType<TransitionCompletedEvent>().Should().NotBeEmpty();

        // Every started transition must have a completed counterpart
        var startedIds = events.OfType<TransitionStartedEvent>().Select(e => e.TransitionId).ToList();
        var completedIds = events.OfType<TransitionCompletedEvent>().Select(e => e.TransitionId).ToList();
        startedIds.Should().BeEquivalentTo(completedIds);

        // Sequence numbers must be strictly increasing
        var sequences = events.Select(e => e.SequenceNumber).ToList();
        sequences.Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task Engine_Should_PublishTransitionFailedEvent_OnActivityException()
    {
        var eventStore = new InMemoryWorkflowEventLog();

        var workflow = new ActivityWorkflowBuilder("failure-event-test")
            .Activity(new FailingActivity())
            .Build();

        var engine = new WorkflowEngine(eventLog: eventStore);
        var instance = engine.CreateInstance(workflow, "failure-event-001");
        await engine.ExecuteToCompletion(instance);

        var events = await eventStore.ReadInstanceAsync("failure-event-001");
        events.Should().ContainSingle(e => e is TransitionFailedEvent);
        events.Should().NotContain(e => e is TransitionCompletedEvent);
    }

    [Fact]
    public async Task Engine_Should_TakeSnapshotsAccordingToPolicy()
    {
        var snapshotStore = new InMemorySnapshotStore();

        var workflow = new ActivityWorkflowBuilder("snapshot-test")
            .Activity(new LogActivity("step-1"))
            .Activity(new LogActivity("step-2"))
            .Activity(new LogActivity("step-3"))
            .Build();

        var engine = new WorkflowEngine(
            eventLog: new InMemoryWorkflowEventLog(),
            snapshotStore: snapshotStore,
            snapshotPolicy: new EveryNStepsSnapshotPolicy(2));

        var instance = engine.CreateInstance(workflow, "snapshot-001");
        await engine.ExecuteToCompletion(instance);

        var snapshot = await snapshotStore.LoadLatestAsync("snapshot-001");
        snapshot.Should().NotBeNull();
        snapshot!.WorkflowInstanceId.Should().Be("snapshot-001");
        // The snapshot must record the real log position it covers, not a hardcoded 0.
        snapshot.EventSequenceNumber.Should().BeGreaterThan(0);
    }
}

/// <summary>Activity that intentionally fails for testing error handling.</summary>
public class FailingActivity : Activity
{
    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        Log(context, "About to fail");
        throw new InvalidOperationException("Intentional failure for testing");
    }
}
