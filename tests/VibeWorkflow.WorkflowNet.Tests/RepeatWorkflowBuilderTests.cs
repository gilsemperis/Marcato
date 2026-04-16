using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.CSharp.RuntimeBinder;
using VibeWorkflow.PetriNet;
using Xunit;

namespace VibeWorkflow.WorkflowNet.Tests;

public class LoopSetIntActivity : Activity
{
    private readonly string _key;
    private readonly int _value;

    public LoopSetIntActivity(string key, int value)
    {
        _key = key;
        _value = value;
        Id = $"set-{key}";
    }

    public override async Task<TokenData> Execute()
    {
        var result = CloneIncoming();
        result.SetValue(_key, _value);
        Log($"[SetInt] SET {_key}={_value}");
        return result;
    }

    private TokenData CloneIncoming()
    {
        var incoming = GetIncomingToken();
        var result = new TokenData();
        foreach (var key in incoming.Data.Keys)
        {
            result.SetValue(key, incoming.Data[key]);
        }
        return result;
    }
}

public class LoopIncrementIntActivity : Activity
{
    private readonly string _key;
    private readonly int _increment;

    public LoopIncrementIntActivity(string key, int increment = 1)
    {
        _key = key;
        _increment = increment;
        Id = $"inc-{key}";
    }

    public override async Task<TokenData> Execute()
    {
        var result = CloneIncoming();
        var current = result.TryGetValue<int>(_key, out var val) ? val : 0;
        result.SetValue(_key, current + _increment);
        Log($"[Increment] {_key}: {current} -> {current + _increment}");
        return result;
    }

    private TokenData CloneIncoming()
    {
        var incoming = GetIncomingToken();
        var result = new TokenData();
        foreach (var key in incoming.Data.Keys)
        {
            result.SetValue(key, incoming.Data[key]);
        }
        return result;
    }
}

public class LoopSetStringFromIntActivity : Activity
{
    private readonly string _sourceKey;
    private readonly string _targetKey;

    public LoopSetStringFromIntActivity(string sourceKey, string targetKey)
    {
        _sourceKey = sourceKey;
        _targetKey = targetKey;
        Id = $"setstr-{targetKey}";
    }

    public override async Task<TokenData> Execute()
    {
        var result = CloneIncoming();
        var value = result.TryGetValue<int>(_sourceKey, out var val) ? val : 0;
        result.SetValue(_targetKey, $"iter-{value}");
        return result;
    }

    private TokenData CloneIncoming()
    {
        var incoming = GetIncomingToken();
        var result = new TokenData();
        foreach (var key in incoming.Data.Keys)
        {
            result.SetValue(key, incoming.Data[key]);
        }
        return result;
    }
}

public class LoopAppendHistoryActivity : Activity
{
    private readonly string _historyKey;
    private readonly string _counterKey;

    public LoopAppendHistoryActivity(string historyKey, string counterKey)
    {
        _historyKey = historyKey;
        _counterKey = counterKey;
        Id = $"append-{historyKey}";
    }

    public override async Task<TokenData> Execute()
    {
        var result = CloneIncoming();

        List<string> history;
        if (result.TryGetValue<List<string>>(_historyKey, out var existing) && existing != null)
        {
            history = existing;
        }
        else
        {
            history = new List<string>();
        }

        var counter = result.TryGetValue<int>(_counterKey, out var value) ? value : 0;
        history.Add($"attempt-{counter}");
        result.SetValue(_historyKey, history);
        return result;
    }

    private TokenData CloneIncoming()
    {
        var incoming = GetIncomingToken();
        var result = new TokenData();
        foreach (var key in incoming.Data.Keys)
        {
            result.SetValue(key, incoming.Data[key]);
        }
        return result;
    }
}

public class LoopSetBoolWhenCounterAtLeastActivity : Activity
{
    private readonly string _counterKey;
    private readonly int _threshold;
    private readonly string _flagKey;

    public LoopSetBoolWhenCounterAtLeastActivity(string counterKey, int threshold, string flagKey)
    {
        _counterKey = counterKey;
        _threshold = threshold;
        _flagKey = flagKey;
        Id = $"flag-{flagKey}";
    }

    public override async Task<TokenData> Execute()
    {
        var result = CloneIncoming();
        var counter = result.TryGetValue<int>(_counterKey, out var value) ? value : 0;
        result.SetValue(_flagKey, counter >= _threshold);
        return result;
    }

    private TokenData CloneIncoming()
    {
        var incoming = GetIncomingToken();
        var result = new TokenData();
        foreach (var key in incoming.Data.Keys)
        {
            result.SetValue(key, incoming.Data[key]);
        }
        return result;
    }
}

public class LoopComputeSumActivity : Activity
{
    private readonly string _leftKey;
    private readonly string _rightKey;
    private readonly string _sumKey;

    public LoopComputeSumActivity(string leftKey, string rightKey, string sumKey)
    {
        _leftKey = leftKey;
        _rightKey = rightKey;
        _sumKey = sumKey;
        Id = $"sum-{sumKey}";
    }

    public override async Task<TokenData> Execute()
    {
        var result = CloneIncoming();
        var left = result.TryGetValue<int>(_leftKey, out var leftValue) ? leftValue : 0;
        var right = result.TryGetValue<int>(_rightKey, out var rightValue) ? rightValue : 0;
        result.SetValue(_sumKey, left + right);
        return result;
    }

    private TokenData CloneIncoming()
    {
        var incoming = GetIncomingToken();
        var result = new TokenData();
        foreach (var key in incoming.Data.Keys)
        {
            result.SetValue(key, incoming.Data[key]);
        }
        return result;
    }
}

public class RepeatWorkflowBuilderTests
{
    [Fact]
    public async Task Debug_RepeatStructure_SkipBody()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-skip")
            .Activity(new LoopSetIntActivity("counter", 0))
            .Repeat("repeat-skip-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "counter") < 0,
                    body => body.Activity(new LogActivity("loop-body"))))
            .Build();

        var yaml = workflow.ToYaml();
        var yamlPath = Path.Combine(Directory.GetCurrentDirectory(), "workflow_structure_skip.yaml");
        File.WriteAllText(yamlPath, yaml);
        System.Console.WriteLine($"YAML saved to: {yamlPath}");
        System.Console.WriteLine(yaml);
        
        // No execution, just structure inspection
        Assert.True(true);
    }

    [Fact]
    public async Task Debug_RepeatStructure_ExecuteOnce()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-once")
            .Activity(new LoopSetIntActivity("counter", 0))
            .Repeat("repeat-once-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "counter") < 1,
                    body => body
                        .Activity(new LogActivity("loop-body"))
                        .Activity(new LoopIncrementIntActivity("counter"))))
            .Build();

        var yaml = workflow.ToYaml();
        var yamlPath = Path.Combine(Directory.GetCurrentDirectory(), "workflow_structure_once.yaml");
        File.WriteAllText(yamlPath, yaml);
        System.Console.WriteLine($"YAML saved to: {yamlPath}");
        System.Console.WriteLine(yaml);
        
        // No execution, just structure inspection
        Assert.True(true);
    }

    [Fact]
    public async Task Debug_TokenFlow_AfterSetCounter()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-skip")
            .Activity(new LoopSetIntActivity("counter", 0))
            .Repeat("repeat-skip-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "counter") < 0,
                    body => body.Activity(new LogActivity("loop-body"))))
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow);
        
        // Step once (should execute set-counter)
        await engine.StepInstance(instance);
        
        // Check token distribution
        var output = new System.Text.StringBuilder();
        output.AppendLine("\n=== TOKEN DISTRIBUTION AFTER FIRST STEP ===");
        foreach (var place in workflow.Places.OrderBy(p => p.Id))
        {
            output.AppendLine($"Place: {place.Id}, Tokens: {place.TokenCount}");
            foreach (var token in place.Tokens)
            {
                output.AppendLine($"  Token data keys: {string.Join(", ", token.Data.Keys)}");
            }
        }
        
        output.AppendLine("\n=== ENABLED TRANSITIONS ===");
        var enabled = workflow.GetEnabledTransitions().ToList();
        output.AppendLine($"Count: {enabled.Count}");
        foreach (var trans in enabled)
        {
            output.AppendLine($"  Transition: {trans.Id}");
        }
        
        output.AppendLine("\n=== TRANSITION DETAILS: repeat-skip-loop_loop ===");
        var loopTrans = workflow.Transitions.FirstOrDefault(t => t.Id == "repeat-skip-loop_loop");
        if (loopTrans != null)
        {
            output.AppendLine($"  Exists: true");
            output.AppendLine($"  Type: {loopTrans.GetType().Name}");
            output.AppendLine($"  Incoming arcs: {loopTrans.IncomingArcs.Count()}");
            foreach (var arc in loopTrans.IncomingArcs)
            {
                output.AppendLine($"    - From: {arc.Source.Id}, Type: {arc.GetType().Name}, Weight: {arc.Weight}");
                if (arc.Source is Place sourcePlace)
                {
                    output.AppendLine($"      Source tokens: {sourcePlace.TokenCount}");
                    output.AppendLine($"      Arc.CanTransfer: {arc.CanTransfer(sourcePlace)}");
                }
            }
            output.AppendLine($"  Outgoing arcs: {loopTrans.OutgoingArcs.Count()}");
            foreach (var arc in loopTrans.OutgoingArcs)
            {
                output.AppendLine($"    - To: {arc.Target.Id}, Type: {arc.GetType().Name}, Has Guard: {arc.Guard != null}");
            }
            output.AppendLine($"  IsEnabled: {loopTrans.IsEnabled()}");
        }
        else
        {
            output.AppendLine($"  Exists: false");
        }
        
        var debugPath = Path.Combine(Directory.GetCurrentDirectory(), "token_flow_debug.txt");
        File.WriteAllText(debugPath, output.ToString());
        
        Assert.True(true);
    }

    [Fact]
    public async Task Repeat_WhileFalseInitially_SkipsBody()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-skip")
            .Activity(new LoopSetIntActivity("counter", 0))
            .Repeat("repeat-skip-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "counter") < 0,
                    body => body.Activity(new LogActivity("loop-body"))))
            .Build();

        var completed = await ExecuteAsync(workflow);
        var sinkData = GetSinkData(completed);

        // DIAGNOSTIC: Save execution log to file  
        var logPath = Path.Combine(Directory.GetCurrentDirectory(), "execution_log_skip_body.txt");
        File.WriteAllLines(logPath, completed.ExecutionLog);
        System.Console.WriteLine($"Log saved to: {logPath}");
        
        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        completed.ExecutionLog.Should().NotContain(x => x.Contains("loop-body: Executing: loop-body"));
        sinkData.GetValueOrDefault("counter").Should().Be(0);
    }

    [Fact]
    public async Task Repeat_WhileTrueInitially_ExecutesOnceThenExits()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-once")
            .Activity(new LoopSetIntActivity("counter", 0))
            .Repeat("repeat-once-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "counter") < 1,
                    body => body
                        .Activity(new LogActivity("loop-body"))
                        .Activity(new LoopIncrementIntActivity("counter"))))
            .Build();

        var completed = await ExecuteAsync(workflow);
        var sinkData = GetSinkData(completed);

        // DIAGNOSTIC: Save execution log to file
        var logPath = Path.Combine(Directory.GetCurrentDirectory(), "execution_log_execute_once.txt");
        File.WriteAllLines(logPath, completed.ExecutionLog);
        System.Console.WriteLine($"Log saved to: {logPath}");
        
        CountLogExecutions(completed, "loop-body").Should().Be(1);
        sinkData.GetValueOrDefault("counter").Should().Be(1);
    }

    [Fact]
    public async Task Repeat_ExecutesMultipleIterations_UntilConditionFalse()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-three")
            .Activity(new LoopSetIntActivity("counter", 0))
            .Repeat("repeat-three-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "counter") < 3,
                    body => body
                        .Activity(new LogActivity("loop-body"))
                        .Activity(new LoopIncrementIntActivity("counter"))))
            .Build();

        var completed = await ExecuteAsync(workflow);
        var sinkData = GetSinkData(completed);

        CountLogExecutions(completed, "loop-body").Should().Be(3);
        sinkData.GetValueOrDefault("counter").Should().Be(3);
    }

    [Fact]
    public async Task Repeat_PreservesLastTokenOnExit()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-last-token")
            .Activity(new LoopSetIntActivity("counter", 0))
            .Repeat("repeat-last-token-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "counter") < 3,
                    body => body
                        .Activity(new LoopIncrementIntActivity("counter"))
                        .Activity(new LoopSetStringFromIntActivity("counter", "status"))))
            .Build();

        var completed = await ExecuteAsync(workflow);
        var sinkData = GetSinkData(completed);

        sinkData.GetValueOrDefault("counter").Should().Be(3);
        sinkData.GetValueOrDefault("status").Should().Be("iter-3");
    }

    [Fact]
    public async Task Repeat_BodyCanAccumulateHistoryInToken()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-history")
            .Activity(new LoopSetIntActivity("counter", 0))
            .Repeat("repeat-history-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "counter") < 3,
                    body => body
                        .Activity(new LoopIncrementIntActivity("counter"))
                        .Activity(new LoopAppendHistoryActivity("attemptHistory", "counter"))))
            .Build();

        var completed = await ExecuteAsync(workflow);
        var sinkData = GetSinkData(completed);

        sinkData.Should().ContainKey("attemptHistory");
        var history = sinkData["attemptHistory"].Should().BeAssignableTo<List<string>>().Subject;
        history.Should().Equal("attempt-1", "attempt-2", "attempt-3");
    }

    [Fact]
    public async Task Repeat_ConditionCanReadBodyMutations()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-condition-updates")
            .Activity(new LoopSetIntActivity("counter", 0))
            .Activity(new LoopSetIntActivity("ready", 0))
            .Repeat("repeat-condition-updates-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "ready") == 0,
                    body => body
                        .Activity(new LoopIncrementIntActivity("counter"))
                        .Activity(new LoopSetBoolWhenCounterAtLeastActivity("counter", 2, "isReady"))
                        .Decision("ready-check", d => d
                            .Then(c => c.TryGetValue("isReady", out var v) && v is bool b && b,
                                t => t.Activity(new LoopSetIntActivity("ready", 1)))
                            .Else(e => e.Activity(new LoopSetIntActivity("ready", 0))))))
            .Build();

        var completed = await ExecuteAsync(workflow);
        var sinkData = GetSinkData(completed);

        sinkData.GetValueOrDefault("counter").Should().Be(2);
        sinkData.GetValueOrDefault("ready").Should().Be(1);
    }

    [Fact]
    public async Task Repeat_WithNoBodyActivities_StillEvaluatesConditionSafely()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-empty-body")
            .Activity(new LoopSetIntActivity("counter", 0))
            .Repeat("repeat-empty-body-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "counter") < 0,
                    body => { }))
            .Build();

        var completed = await ExecuteAsync(workflow);
        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
    }

    [Fact]
    public async Task Repeat_NestedRepeat_InnerAndOuterTerminateCorrectly()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-nested")
            .Activity(new LoopSetIntActivity("outer", 0))
            .Repeat("outer-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "outer") < 2,
                    outer => outer
                        .Activity(new LoopSetIntActivity("inner", 0))
                        .Repeat("inner-loop", innerRepeat => innerRepeat
                            .While(ctx => GetInt(ctx, "inner") < 2,
                                inner => inner.Activity(new LoopIncrementIntActivity("inner"))))
                        .Activity(new LoopIncrementIntActivity("outer"))))
            .Build();

        var completed = await ExecuteAsync(workflow);
        var sinkData = GetSinkData(completed);

        sinkData.GetValueOrDefault("outer").Should().Be(2);
        sinkData.GetValueOrDefault("inner").Should().Be(2);
    }

    [Fact]
    public async Task Repeat_InsideDecisionThenBranch_ExecutesOnlyWhenBranchSelected()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-in-then")
            .Activity(new LoopSetIntActivity("routeLoop", 1))
            .Activity(new LoopSetIntActivity("counter", 0))
            .Decision("choose-branch", decision => decision
                .Then(ctx => GetInt(ctx, "routeLoop") == 1,
                    then => then
                        .Repeat("then-loop", repeat => repeat
                            .While(ctx => GetInt(ctx, "counter") < 2,
                                body => body
                                    .Activity(new LoopIncrementIntActivity("counter"))
                                    .Activity(new LogActivity("then-loop-body")))))
                .Else(els => els.Activity(new LogActivity("else-branch"))))
            .Build();

        var completed = await ExecuteAsync(workflow);
        var sinkData = GetSinkData(completed);

        CountLogExecutions(completed, "then-loop-body").Should().Be(2);
        completed.ExecutionLog.Should().NotContain(x => x.Contains("else-branch: Executing: else-branch"));
        sinkData.GetValueOrDefault("counter").Should().Be(2);
    }

    [Fact]
    public async Task Repeat_InsideDecisionElseBranch_ExecutesFallbackLoop()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-in-else")
            .Activity(new LoopSetIntActivity("routeLoop", 0))
            .Activity(new LoopSetIntActivity("counter", 0))
            .Decision("choose-branch", decision => decision
                .Then(ctx => GetInt(ctx, "routeLoop") == 1,
                    then => then.Activity(new LogActivity("then-branch")))
                .Else(els => els
                    .Repeat("else-loop", repeat => repeat
                        .While(ctx => GetInt(ctx, "counter") < 2,
                            body => body
                                .Activity(new LoopIncrementIntActivity("counter"))
                                .Activity(new LogActivity("else-loop-body"))))))
            .Build();

        var completed = await ExecuteAsync(workflow);
        var sinkData = GetSinkData(completed);

        CountLogExecutions(completed, "else-loop-body").Should().Be(2);
        completed.ExecutionLog.Should().NotContain(x => x.Contains("then-branch: Executing: then-branch"));
        sinkData.GetValueOrDefault("counter").Should().Be(2);
    }

    [Fact]
    public async Task DecisionInsideRepeat_ReevaluatesBranchPerIteration()
    {
        var workflow = new ActivityWorkflowBuilder("decision-inside-repeat")
            .Activity(new LoopSetIntActivity("counter", 0))
            .Repeat("decision-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "counter") < 3,
                    body => body
                        .Decision("even-odd", d => d
                            .Then(ctx => GetInt(ctx, "counter") % 2 == 0,
                                t => t.Activity(new LogActivity("even-branch")))
                            .Else(e => e.Activity(new LogActivity("odd-branch"))))
                        .Activity(new LoopIncrementIntActivity("counter"))))
            .Build();

        var completed = await ExecuteAsync(workflow);

        CountLogExecutions(completed, "even-branch").Should().Be(2);
        CountLogExecutions(completed, "odd-branch").Should().Be(1);
    }

    [Fact]
    public async Task Repeat_InsideForkBranch_RunsIndependentlyPerBranch()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-in-fork-branches")
            .Activity(new LoopSetIntActivity("counterA", 0))
            .Activity(new LoopSetIntActivity("counterB", 0))
            .Fork(fork => fork
                .Branch(branch => branch
                    .Repeat("branch-a-loop", repeat => repeat
                        .While(ctx => GetInt(ctx, "counterA") < 2,
                            body => body.Activity(new LoopIncrementIntActivity("counterA")))))
                .Branch(branch => branch
                    .Repeat("branch-b-loop", repeat => repeat
                        .While(ctx => GetInt(ctx, "counterB") < 3,
                            body => body.Activity(new LoopIncrementIntActivity("counterB"))))))
            .Build();

        var completed = await ExecuteAsync(workflow);
        var sinkData = GetSinkData(completed);

        sinkData.GetValueOrDefault("counterA").Should().Be(2);
        sinkData.GetValueOrDefault("counterB").Should().Be(3);
    }

    [Fact]
    public async Task ForkInsideRepeat_SpawnsParallelWorkEachIteration()
    {
        var workflow = new ActivityWorkflowBuilder("fork-inside-repeat")
            .Activity(new LoopSetIntActivity("counter", 0))
            .Repeat("fork-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "counter") < 2,
                    body => body
                        .Fork(fork => fork
                            .Branch(b => b.Activity(new LogActivity("fork-left")))
                            .Branch(b => b.Activity(new LogActivity("fork-right"))))
                        .Activity(new LoopIncrementIntActivity("counter"))))
            .Build();

        var completed = await ExecuteAsync(workflow);
        var sinkData = GetSinkData(completed);

        CountLogExecutions(completed, "fork-left").Should().Be(2);
        CountLogExecutions(completed, "fork-right").Should().Be(2);
        sinkData.GetValueOrDefault("counter").Should().Be(2);
    }

    [Fact]
    public async Task Repeat_AfterForkJoin_UsesJoinedOutputAsLoopInput()
    {
        var workflow = new ActivityWorkflowBuilder("repeat-after-fork")
            .Fork(fork => fork
                .Branch(b => b.Activity(new LoopSetIntActivity("left", 10)))
                .Branch(b => b.Activity(new LoopSetIntActivity("right", 20))))
            .Activity(new LoopComputeSumActivity("left", "right", "sum"))
            .Repeat("sum-loop", repeat => repeat
                .While(ctx => GetInt(ctx, "sum") < 60,
                    body => body
                        .Activity(new LogActivity("sum-loop-body"))
                        .Activity(new LoopIncrementIntActivity("sum", 10))))
            .Build();

        var completed = await ExecuteAsync(workflow);
        var sinkData = GetSinkData(completed);

        CountLogExecutions(completed, "sum-loop-body").Should().Be(3);
        sinkData.GetValueOrDefault("sum").Should().Be(60);
    }

    [Fact]
    public async Task ForkWithRepeatInAllBranches_AndJoinWaitsForLongestLoop()
    {
        var workflow = new ActivityWorkflowBuilder("fork-with-repeats")
            .Activity(new LoopSetIntActivity("leftCount", 0))
            .Activity(new LoopSetIntActivity("rightCount", 0))
            .Fork(fork => fork
                .Branch(left => left
                    .Repeat("left-loop", repeat => repeat
                        .While(ctx => GetInt(ctx, "leftCount") < 3,
                            body => body.Activity(new LoopIncrementIntActivity("leftCount")))))
                .Branch(right => right
                    .Repeat("right-loop", repeat => repeat
                        .While(ctx => GetInt(ctx, "rightCount") < 5,
                            body => body.Activity(new LoopIncrementIntActivity("rightCount"))))))
            .Activity(new LoopComputeSumActivity("leftCount", "rightCount", "total"))
            .Build();

        var completed = await ExecuteAsync(workflow);
        var sinkData = GetSinkData(completed);

        sinkData.GetValueOrDefault("leftCount").Should().Be(3);
        sinkData.GetValueOrDefault("rightCount").Should().Be(5);
        sinkData.GetValueOrDefault("total").Should().Be(8);
    }

    private int GetInt(IDictionary<string, object> context, string key) =>
        context.TryGetValue(key, out var val) && val is int i ? i : 0;

    private async Task<WorkflowInstance> ExecuteAsync(WorkflowNet workflow)
    {
        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow);
        await engine.ExecuteToCompletion(instance);
        return instance;
    }

    private Dictionary<string, object> GetSinkData(WorkflowInstance instance)
    {
        var sinkPlace = instance.Workflow.Places.OfType<SinkPlace>().First();
        var tokens = sinkPlace.Tokens;
        var tokenData = tokens.FirstOrDefault()?.Data;
        
        var result = new Dictionary<string, object>();
        if (tokenData != null)
        {
            foreach (var key in tokenData.Keys)
                result[key] = tokenData.GetValue<object>(key);
        }
        return result;
    }

    private int CountLogExecutions(WorkflowInstance instance, string activityId) =>
        instance.ExecutionLog.Count(log => log.Contains($"{activityId}: Executing: {activityId}"));

    private void PrintExecutionLog(WorkflowInstance instance)
    {
        Console.WriteLine("\n=== EXECUTION LOG ===");
        foreach (var logEntry in instance.ExecutionLog)
        {
            Console.WriteLine(logEntry);
        }
        Console.WriteLine("=== END LOG ===\n");
    }
}

