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
        Id = message;  // Set ID to message for unique identification
    }

    public override async Task<TokenData> Execute()
    {
        Log($"Executing: {_message}");
        var data = GetIncomingToken().Data;
        var result = new TokenData();
        foreach (var key in data.Keys)
            result.SetValue(key, data[key]);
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

    public override async Task<TokenData> Execute()
    {
        Log("Incrementing counter");
        var data = GetIncomingToken().Data;
        var result = new TokenData();
        foreach (var key in data.Keys)
            result.SetValue(key, data[key]);
        
        if (result.TryGetValue<int>("counter", out var count))
        {
            result.SetValue("counter", count + 1);
        }
        else
        {
            result.SetValue("counter", 1);
        }
        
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

    public override async Task<TokenData> Execute()
    {
        var data = GetIncomingToken().Data;
        var result = new TokenData();
        foreach (var key in data.Keys)
            result.SetValue(key, data[key]);
        
        var conditionMet = _condition(data);
        
        if (conditionMet)
        {
            Log($"Condition TRUE: {_trueBranch}");
            result.SetValue("condition_result", _trueBranch);
        }
        else
        {
            Log($"Condition FALSE: {_falseBranch}");
            result.SetValue("condition_result", _falseBranch);
        }
        
        return result;
    }
}

/// <summary>
/// Test suite for WorkflowEngine execution
/// Tests actual workflow execution with activities, token flow, and logging
/// </summary>
public class WorkflowEngineTests
{
    [Fact]
    public async Task Engine_Should_ExecuteSimpleSequentialWorkflow()
    {
        // Arrange
        var workflow = new ActivityWorkflowBuilder("sequential-test")
            .Start()
            .Activity(new LogActivity("step-1"))
            .Activity(new LogActivity("step-2"))
            .Activity(new LogActivity("step-3"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "seq-001");

        // Act
        var completed = await engine.ExecuteToCompletion(instance);

        // Assert
        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        completed.IsComplete.Should().BeTrue();
        
        // Inspect execution log
        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().Contain("step-1: Executing: step-1");
        log.Should().Contain("step-2: Executing: step-2");
        log.Should().Contain("step-3: Executing: step-3");
        
        // Verify execution order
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
        // Arrange
        var workflow = new ActivityWorkflowBuilder("definition-immutable-create")
            .Start()
            .Activity(new LogActivity("step"))
            .End()
            .Build();

        var sourceBefore = workflow.SourcePlace?.TokenCount ?? 0;
        var sinkBefore = workflow.SinkPlace?.TokenCount ?? 0;

        var engine = new WorkflowEngine();

        // Act
        var instance = engine.CreateInstance(workflow, "immutable-create-001");

        // Assert: Definition remains unchanged
        (workflow.SourcePlace?.TokenCount ?? 0).Should().Be(sourceBefore);
        (workflow.SinkPlace?.TokenCount ?? 0).Should().Be(sinkBefore);

        // Runtime state exists on the instance-owned workflow clone
        (instance.Workflow.SourcePlace?.TokenCount ?? 0).Should().Be(1);
        instance.Workflow.Should().NotBeSameAs(workflow);
    }

    [Fact]
    public async Task Engine_Should_KeepDefinitionAndInstancesIsolated()
    {
        // Arrange
        var workflow = new ActivityWorkflowBuilder("definition-immutable-execute")
            .Start()
            .Activity(new LogActivity("step-1"))
            .Activity(new LogActivity("step-2"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instanceA = engine.CreateInstance(workflow, "immutable-exec-a");
        var instanceB = engine.CreateInstance(workflow, "immutable-exec-b");

        // Act
        var completedA = await engine.ExecuteToCompletion(instanceA);

        // Assert: first instance completed
        completedA.Status.Should().Be(WorkflowInstanceStatus.Completed);
        completedA.IsComplete.Should().BeTrue();

        // Assert: second instance is still untouched and still has start token
        instanceB.Status.Should().Be(WorkflowInstanceStatus.Pending);
        (instanceB.Workflow.SourcePlace?.TokenCount ?? 0).Should().Be(1);
        (instanceB.Workflow.SinkPlace?.TokenCount ?? 0).Should().Be(0);

        // Assert: shared workflow definition remains unchanged
        (workflow.SourcePlace?.TokenCount ?? 0).Should().Be(0);
        (workflow.SinkPlace?.TokenCount ?? 0).Should().Be(0);

        // Assert: instance runtime workflows are isolated from each other and from definition
        instanceA.Workflow.Should().NotBeSameAs(instanceB.Workflow);
        instanceA.Workflow.Should().NotBeSameAs(workflow);
        instanceB.Workflow.Should().NotBeSameAs(workflow);
    }

    [Fact]
    public async Task Engine_Should_PassTokenDataThroughActivities()
    {
        // Arrange
        var workflow = new ActivityWorkflowBuilder("data-flow-test")
            .Start()
            .Activity(new IncrementCounterActivity())
            .Activity(new IncrementCounterActivity())
            .Activity(new IncrementCounterActivity())
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "data-flow-001", new Dictionary<string, object> { { "initial", "value" } });

        // Act
        var completed = await engine.ExecuteToCompletion(instance);

        // Assert
        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        
        // Inspect execution log - should show counter incrementing
        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().Contain("Incrementing counter");
        
        // Count how many times counter was incremented
        var incrementCount = completed.ExecutionLog.Count(l => l.Contains("Incrementing counter"));
        incrementCount.Should().Be(3);
    }

    [Fact]
    public async Task Engine_Should_ExecuteDecisionWorkflow()
    {
        // Arrange: Create a simple decision workflow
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
        var instance = engine.CreateInstance(
            workflow, 
            "decision-001",
            new Dictionary<string, object> { { "isValid", true } }
        );

        // Act
        var completed = await engine.ExecuteToCompletion(instance);

        // Assert
        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        
        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().Contain("validate: Executing: validate");
        log.Should().Contain("process-valid: Executing: process-valid");
        log.Should().NotContain("reject: Executing: reject");
    }

    [Fact]
    public async Task Engine_Should_ExecuteForkWorkflow()
    {
        // Arrange: Create a fork/join workflow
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

        // Act
        var completed = await engine.ExecuteToCompletion(instance);

        // Assert
        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        
        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().Contain("parallel-1: Executing: parallel-1");
        log.Should().Contain("parallel-2: Executing: parallel-2");
        log.Should().Contain("parallel-3: Executing: parallel-3");
        log.Should().Contain("join: Executing: join");

        // Verify start comes before parallel activities
        var logList = completed.ExecutionLog.ToList();
        var startIndex = logList.FindIndex(l => l.Contains("start: Executing: start"));
        var p1Index = logList.FindIndex(l => l.Contains("parallel-1: Executing: parallel-1"));
        startIndex.Should().BeLessThan(p1Index);
    }

    [Fact]
    public async Task Engine_Should_LogExecutionWithTimestamps()
    {
        // Arrange
        var workflow = new ActivityWorkflowBuilder("logging-test")
            .Start()
            .Activity(new LogActivity("task-1"))
            .Activity(new LogActivity("task-2"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "log-001");

        // Act
        var completed = await engine.ExecuteToCompletion(instance);

        // Assert
        completed.ExecutionLog.Should().NotBeEmpty();
        
        // All log entries should have timestamps
        foreach (var logEntry in completed.ExecutionLog)
        {
            logEntry.Should().Match("[*] *"); // Matches [timestamp] message format
        }

        // Inspect the log format
        var activityLogEntries = completed.ExecutionLog.Where(l => l.Contains("Executing:")).ToList();
        activityLogEntries.Count.Should().Be(2);
    }

    [Fact]
    public async Task Engine_Should_AccessWorkflowVariables()
    {
        // Arrange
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

        // Verify initial variables are set
        instance.Variables.Should().ContainKey("user");
        instance.Variables["user"].Should().Be("John");
        instance.Variables.Should().ContainKey("priority");
        instance.Variables["priority"].Should().Be("high");

        // Act
        var completed = await engine.ExecuteToCompletion(instance);

        // Assert
        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        
        // Variables should persist through workflow
        completed.Variables.Should().ContainKey("user");
        completed.Variables.Should().ContainKey("priority");
    }

    [Fact]
    public async Task Engine_Should_TrackWorkflowInstanceId()
    {
        // Arrange
        var workflow = new ActivityWorkflowBuilder("instance-test")
            .Start()
            .Activity(new LogActivity("track-id"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instanceId = "custom-instance-12345";
        var instance = engine.CreateInstance(workflow, instanceId);

        // Act
        var completed = await engine.ExecuteToCompletion(instance);

        // Assert
        completed.Id.Should().Be(instanceId);
        
        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().Contain(instanceId);
    }

    [Fact]
    public async Task Engine_Should_RecordCreationAndCompletionTime()
    {
        // Arrange
        var workflow = new ActivityWorkflowBuilder("timing-test")
            .Start()
            .Activity(new LogActivity("work"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var beforeCreation = DateTime.UtcNow;
        var instance = engine.CreateInstance(workflow, "timing-001");
        var afterCreation = DateTime.UtcNow;

        // Act
        var beforeExecution = DateTime.UtcNow;
        var completed = await engine.ExecuteToCompletion(instance);
        var afterExecution = DateTime.UtcNow;

        // Assert
        completed.CreatedAt.Should().BeOnOrAfter(beforeCreation);
        completed.CreatedAt.Should().BeOnOrBefore(afterCreation);
        
        completed.CompletedAt.Should().NotBeNull();
        completed.CompletedAt.Should().BeOnOrAfter(beforeExecution);
        completed.CompletedAt.Should().BeOnOrBefore(afterExecution);
    }

    [Fact]
    public async Task Engine_Should_HandleErrorInActivity()
    {
        // Arrange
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

        // Act
        var completed = await engine.ExecuteToCompletion(instance);

        // Assert
        completed.Status.Should().Be(WorkflowInstanceStatus.Failed);
        completed.Error.Should().NotBeNull();
        
        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().Contain("before-error: Executing: before-error");
        log.Should().Contain("ERROR");
        log.Should().NotContain("after-error"); // Should not reach this
    }
}

/// <summary>
/// Activity that intentionally fails for testing error handling
/// </summary>
public class FailingActivity : Activity
{
    public override async Task<TokenData> Execute()
    {
        Log("About to fail");
        throw new InvalidOperationException("Intentional failure for testing");
    }
}
