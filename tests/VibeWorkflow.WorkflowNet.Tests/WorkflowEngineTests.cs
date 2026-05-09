using FluentAssertions;
using VibeWorkflow.PetriNet;
using Xunit;

namespace VibeWorkflow.WorkflowNet.Tests;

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

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "seq-001");

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        completed.IsComplete.Should().BeTrue();

        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().Contain("step-1: Executing: step-1");
        log.Should().Contain("step-2: Executing: step-2");
        log.Should().Contain("step-3: Executing: step-3");

        var logList = completed.ExecutionLog.ToList();
        var step1Index = logList.FindIndex(l => l.Contains("Executing: step-1"));
        var step2Index = logList.FindIndex(l => l.Contains("Executing: step-2"));
        var step3Index = logList.FindIndex(l => l.Contains("Executing: step-3"));

        step1Index.Should().BeLessThan(step2Index);
        step2Index.Should().BeLessThan(step3Index);
    }

    [Fact]
    public void Engine_CreateInstance_Should_NotMutateWorkflowDefinitionMarking()
    {
        var workflow = new ActivityWorkflowBuilder("definition-immutable-create")
            .Start()
            .Activity(new LogActivity("step"))
            .End()
            .Build();

        var sourceBefore = workflow.SourcePlace?.TokenCount ?? 0;
        var sinkBefore = workflow.SinkPlace?.TokenCount ?? 0;

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "immutable-create-001");

        (workflow.SourcePlace?.TokenCount ?? 0).Should().Be(sourceBefore);
        (workflow.SinkPlace?.TokenCount ?? 0).Should().Be(sinkBefore);

        (instance.Workflow.SourcePlace?.TokenCount ?? 0).Should().Be(1);
        instance.Workflow.Should().NotBeSameAs(workflow);
    }

    [Fact]
    public async Task Engine_Should_KeepDefinitionAndInstancesIsolated()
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

        instanceB.Status.Should().Be(WorkflowInstanceStatus.Pending);
        (instanceB.Workflow.SourcePlace?.TokenCount ?? 0).Should().Be(1);
        (instanceB.Workflow.SinkPlace?.TokenCount ?? 0).Should().Be(0);

        (workflow.SourcePlace?.TokenCount ?? 0).Should().Be(0);
        (workflow.SinkPlace?.TokenCount ?? 0).Should().Be(0);

        instanceA.Workflow.Should().NotBeSameAs(instanceB.Workflow);
        instanceA.Workflow.Should().NotBeSameAs(workflow);
        instanceB.Workflow.Should().NotBeSameAs(workflow);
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

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "data-flow-001", new Dictionary<string, object> { { "initial", "value" } });

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var incrementCount = completed.ExecutionLog.Count(l => l.Contains("Incrementing counter"));
        incrementCount.Should().Be(3);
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

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "decision-001",
            new Dictionary<string, object> { { "isValid", true } });

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().Contain("validate: Executing: validate");
        log.Should().Contain("process-valid: Executing: process-valid");
        log.Should().NotContain("reject: Executing: reject");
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

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "fork-001");

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().Contain("parallel-1: Executing: parallel-1");
        log.Should().Contain("parallel-2: Executing: parallel-2");
        log.Should().Contain("parallel-3: Executing: parallel-3");
        log.Should().Contain("join: Executing: join");

        var logList = completed.ExecutionLog.ToList();
        var startIndex = logList.FindIndex(l => l.Contains("start: Executing: start"));
        var p1Index = logList.FindIndex(l => l.Contains("parallel-1: Executing: parallel-1"));
        startIndex.Should().BeLessThan(p1Index);
    }

    [Fact]
    public async Task Engine_Should_LogExecutionWithTimestamps()
    {
        var workflow = new ActivityWorkflowBuilder("logging-test")
            .Start()
            .Activity(new LogActivity("task-1"))
            .Activity(new LogActivity("task-2"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "log-001");

        var completed = await engine.ExecuteToCompletion(instance);

        completed.ExecutionLog.Should().NotBeEmpty();

        foreach (var logEntry in completed.ExecutionLog)
            logEntry.Should().Match("[*] *");

        var activityLogEntries = completed.ExecutionLog.Where(l => l.Contains("Executing:")).ToList();
        activityLogEntries.Count.Should().Be(2);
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

        var engine = new WorkflowEngine();
        var instanceId = "custom-instance-12345";
        var instance = engine.CreateInstance(workflow, instanceId);

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Id.Should().Be(instanceId);
        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().Contain(instanceId);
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

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "error-001");

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Failed);
        completed.Error.Should().NotBeNull();

        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().Contain("before-error: Executing: before-error");
        log.Should().Contain("ERROR");
        log.Should().NotContain("after-error");
    }

    [Fact]
    public async Task Engine_Should_PublishEventsToEventStore()
    {
        var eventStore = new InMemoryWorkflowEventStore();

        var workflow = new ActivityWorkflowBuilder("event-store-test")
            .Activity(new LogActivity("step-1"))
            .Activity(new LogActivity("step-2"))
            .Build();

        var engine = new WorkflowEngine(eventStore: eventStore);
        var instance = engine.CreateInstance(workflow, "event-store-001");
        await engine.ExecuteToCompletion(instance);

        var events = await eventStore.LoadAsync("event-store-001");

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
        var eventStore = new InMemoryWorkflowEventStore();

        var workflow = new ActivityWorkflowBuilder("failure-event-test")
            .Activity(new FailingActivity())
            .Build();

        var engine = new WorkflowEngine(eventStore: eventStore);
        var instance = engine.CreateInstance(workflow, "failure-event-001");
        await engine.ExecuteToCompletion(instance);

        var events = await eventStore.LoadAsync("failure-event-001");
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
            snapshotStore: snapshotStore,
            snapshotPolicy: new EveryNStepsSnapshotPolicy(2));

        var instance = engine.CreateInstance(workflow, "snapshot-001");
        await engine.ExecuteToCompletion(instance);

        var snapshot = await snapshotStore.LoadLatestAsync("snapshot-001");
        snapshot.Should().NotBeNull();
        snapshot!.WorkflowInstanceId.Should().Be("snapshot-001");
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
