using FluentAssertions;
using VibeWorkflow.PetriNet;
using Xunit;

namespace VibeWorkflow.WorkflowNet.Tests;

/// <summary>
/// Test suite for Repeat/While loops
/// Covers basic iteration, edge cases, and nesting with Decision/Fork
/// </summary>
public class RepeatWorkflowBuilderTests
{
    #region Basic Iteration Tests

    [Fact]
    public async Task Repeat_Should_ExecuteBodyMultipleTimes_WhileConditionIsTrue()
    {
        var workflow = new ActivityWorkflowBuilder("simple-repeat")
            .Start()
            .Activity(new InitializeCounterActivity(initialValue: 0))
            .Repeat("count-loop", iter => iter
                .While(
                    ctx => ctx.TryGetValue("counter", out var c) && (int)c < 3,
                    body => body
                        .Activity(new LogActivity("loop-iteration"))
                        .Activity(new IncrementCounterActivity())
                )
            )
            .Activity(new LogActivity("after-loop"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "repeat-001");

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var iterationCount = completed.ExecutionLog
            .Count(l => l.Contains("loop-iteration: Executing: loop-iteration"));
        iterationCount.Should().Be(3);

        var logList = completed.ExecutionLog.ToList();
        var lastIterationIndex = logList.FindLastIndex(l => l.Contains("loop-iteration"));
        var afterLoopIndex = logList.FindIndex(l => l.Contains("after-loop"));
        lastIterationIndex.Should().BeLessThan(afterLoopIndex);
    }

    [Fact]
    public async Task Repeat_Should_NotExecuteBody_WhenConditionIsFalseFromStart()
    {
        var workflow = new ActivityWorkflowBuilder("zero-repeat")
            .Start()
            .Activity(new InitializeCounterActivity(initialValue: 5))
            .Repeat("count-loop", iter => iter
                .While(
                    ctx => ctx.TryGetValue("counter", out var c) && (int)c < 3,
                    body => body.Activity(new LogActivity("should-not-run"))
                )
            )
            .Activity(new LogActivity("after-loop"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "zero-repeat-001");

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().NotContain("should-not-run");
        log.Should().Contain("after-loop: Executing: after-loop");
    }

    [Fact]
    public async Task Repeat_Should_PreserveAndUpdateTokenData_AcrossIterations()
    {
        var workflow = new ActivityWorkflowBuilder("data-repeat")
            .Start()
            .Activity(new InitializeCounterActivity(initialValue: 0))
            .Repeat("sum-loop", iter => iter
                .While(
                    ctx => ctx.TryGetValue("counter", out var c) && (int)c < 3,
                    body => body
                        .Activity(new AddToSumActivity(value: 10))
                        .Activity(new IncrementCounterActivity())
                )
            )
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "data-repeat-001",
            new Dictionary<string, object> { { "sum", 0 } });

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var sumCount = completed.ExecutionLog.Count(l => l.Contains("Adding 10 to sum"));
        sumCount.Should().Be(3);
    }

    #endregion

    #region Nesting: Iterate Inside Decision

    [Fact]
    public async Task Repeat_InsideDecision_ThenBranch_Should_ExecuteLoopInTrueBranch()
    {
        var workflow = new ActivityWorkflowBuilder("decision-with-repeat")
            .Start()
            .Activity(new LogActivity("check-mode"))
            .Decision("mode-check", decision => decision
                .Then(
                    ctx => ctx.TryGetValue("loopMode", out var m) && (bool)m,
                    then => then
                        .Activity(new LogActivity("enter-loop-branch"))
                        .Repeat("loop-in-then", iter => iter
                            .While(
                                ctx => ctx.TryGetValue("counter", out var c) && (int)c < 2,
                                body => body
                                    .Activity(new LogActivity("loop-body"))
                                    .Activity(new IncrementCounterActivity())
                            )
                        )
                        .Activity(new LogActivity("exit-loop-branch"))
                )
                .Else(els => els.Activity(new LogActivity("skip-loop-branch")))
            )
            .Activity(new LogActivity("after-decision"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "decision-repeat-001",
            new Dictionary<string, object> { { "loopMode", true }, { "counter", 0 } });

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().Contain("enter-loop-branch");
        log.Should().Contain("loop-body");
        log.Should().Contain("exit-loop-branch");
        log.Should().NotContain("skip-loop-branch");

        var logList = completed.ExecutionLog.ToList();
        var enterIndex = logList.FindIndex(l => l.Contains("enter-loop-branch"));
        var loopIndex = logList.FindIndex(l => l.Contains("loop-body"));
        var exitIndex = logList.FindIndex(l => l.Contains("exit-loop-branch"));

        enterIndex.Should().BeLessThan(loopIndex);
        loopIndex.Should().BeLessThan(exitIndex);
    }

    [Fact]
    public async Task Repeat_InsideDecision_ElseBranch_Should_NotExecuteLoop()
    {
        var workflow = new ActivityWorkflowBuilder("decision-with-repeat-else")
            .Start()
            .Activity(new LogActivity("check-mode"))
            .Decision("mode-check", decision => decision
                .Then(
                    ctx => ctx.TryGetValue("loopMode", out var m) && (bool)m,
                    then => then
                        .Activity(new LogActivity("enter-loop-branch"))
                        .Repeat("loop-in-then", iter => iter
                            .While(
                                ctx => ctx.TryGetValue("counter", out var c) && (int)c < 2,
                                body => body
                                    .Activity(new LogActivity("loop-body"))
                                    .Activity(new IncrementCounterActivity())
                            )
                        )
                        .Activity(new LogActivity("exit-loop-branch"))
                )
                .Else(els => els.Activity(new LogActivity("skip-loop-branch")))
            )
            .Activity(new LogActivity("after-decision"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "decision-repeat-else-001",
            new Dictionary<string, object> { { "loopMode", false }, { "counter", 0 } });

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var log = string.Join("\n", completed.ExecutionLog);
        log.Should().NotContain("enter-loop-branch");
        log.Should().NotContain("loop-body");
        log.Should().Contain("skip-loop-branch");
    }

    #endregion

    #region Nesting: Decision Inside Iterate

    [Fact]
    public async Task Decision_InsideIterate_Should_RouteEachIteration()
    {
        var workflow = new ActivityWorkflowBuilder("iterate-with-decision")
            .Start()
            .Activity(new InitializeCounterActivity(initialValue: 0))
            .Repeat("loop-with-routing", iter => iter
                .While(
                    ctx => ctx.TryGetValue("counter", out var c) && (int)c < 3,
                    body => body
                        .Activity(new LogActivity("iteration-start"))
                        .Decision("counter-check", decision => decision
                            .Then(
                                ctx => ctx.TryGetValue("counter", out var c) && (int)c == 1,
                                then => then.Activity(new LogActivity("counter-is-one"))
                            )
                            .Else(els => els.Activity(new LogActivity("counter-not-one")))
                        )
                        .Activity(new IncrementCounterActivity())
                )
            )
            .Activity(new LogActivity("after-loop"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "iterate-decision-001");

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var iterationStartCount = completed.ExecutionLog
            .Count(l => l.Contains("iteration-start: Executing: iteration-start"));
        iterationStartCount.Should().Be(3);

        var counterOneCount = completed.ExecutionLog
            .Count(l => l.Contains("counter-is-one: Executing: counter-is-one"));
        counterOneCount.Should().Be(1);

        var counterNotOneCount = completed.ExecutionLog
            .Count(l => l.Contains("counter-not-one: Executing: counter-not-one"));
        counterNotOneCount.Should().Be(2);
    }

    #endregion

    #region Nesting: Fork Inside Iterate

    [Fact]
    public async Task Fork_InsideIterate_Should_ParallelizeEachIteration()
    {
        var workflow = new ActivityWorkflowBuilder("iterate-with-fork")
            .Start()
            .Activity(new InitializeCounterActivity(initialValue: 0))
            .Repeat("loop-with-fork", iter => iter
                .While(
                    ctx => ctx.TryGetValue("counter", out var c) && (int)c < 2,
                    body => body
                        .Activity(new LogActivity("iteration-start"))
                        .Fork(fork => fork
                            .Branch(b => b.Activity(new LogActivity("parallel-task-a")))
                            .Branch(b => b.Activity(new LogActivity("parallel-task-b")))
                        )
                        .Activity(new LogActivity("iteration-end"))
                        .Activity(new IncrementCounterActivity())
                )
            )
            .Activity(new LogActivity("after-loop"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "iterate-fork-001");

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var taskACount = completed.ExecutionLog.Count(l => l.Contains("parallel-task-a: Executing: parallel-task-a"));
        var taskBCount = completed.ExecutionLog.Count(l => l.Contains("parallel-task-b: Executing: parallel-task-b"));
        taskACount.Should().Be(2);
        taskBCount.Should().Be(2);

        var logList = completed.ExecutionLog.ToList();
        var firstIterStart = logList.FindIndex(l => l.Contains("iteration-start"));
        var firstIterTaskA = logList.FindIndex(firstIterStart, l => l.Contains("parallel-task-a"));
        var firstIterTaskB = logList.FindIndex(firstIterStart, l => l.Contains("parallel-task-b"));
        var firstIterEnd = logList.FindIndex(firstIterStart, l => l.Contains("iteration-end"));

        firstIterStart.Should().BeLessThan(firstIterTaskA);
        firstIterStart.Should().BeLessThan(firstIterTaskB);
        firstIterTaskA.Should().BeLessThan(firstIterEnd);
        firstIterTaskB.Should().BeLessThan(firstIterEnd);
    }

    #endregion

    #region Nesting: Iterate Inside Fork

    [Fact]
    public async Task Iterate_InsideFork_Should_AllowEachBranchOwnLoop()
    {
        var workflow = new ActivityWorkflowBuilder("fork-with-repeats")
            .Start()
            .Activity(new LogActivity("start"))
            .Fork(fork => fork
                .Branch(b => b
                    .Activity(new InitializeCounterActivity(initialValue: 0, counterKey: "count-a"))
                    .Repeat("loop-a", iter => iter
                        .While(
                            ctx => ctx.TryGetValue("count-a", out var c) && (int)c < 2,
                            body => body
                                .Activity(new LogActivity("branch-a-iteration"))
                                .Activity(new IncrementCounterActivity("count-a"))
                        )
                    )
                )
                .Branch(b => b
                    .Activity(new InitializeCounterActivity(initialValue: 0, counterKey: "count-b"))
                    .Repeat("loop-b", iter => iter
                        .While(
                            ctx => ctx.TryGetValue("count-b", out var c) && (int)c < 3,
                            body => body
                                .Activity(new LogActivity("branch-b-iteration"))
                                .Activity(new IncrementCounterActivity("count-b"))
                        )
                    )
                )
            )
            .Activity(new LogActivity("join"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "fork-iterate-001");

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var branchACount = completed.ExecutionLog
            .Count(l => l.Contains("branch-a-iteration: Executing: branch-a-iteration"));
        branchACount.Should().Be(2);

        var branchBCount = completed.ExecutionLog
            .Count(l => l.Contains("branch-b-iteration: Executing: branch-b-iteration"));
        branchBCount.Should().Be(3);

        var logList2 = completed.ExecutionLog.ToList();
        var lastBranchActivity = logList2
            .FindLastIndex(l => l.Contains("branch-a-iteration") || l.Contains("branch-b-iteration"));
        var joinIndex = logList2.FindIndex(l => l.Contains("join: Executing: join"));
        lastBranchActivity.Should().BeLessThan(joinIndex);
    }

    #endregion

    #region Nesting: Nested Iterates

    [Fact]
    public async Task NestedIterate_Should_ExecuteInnerLoopPerOuterIteration()
    {
        var workflow = new ActivityWorkflowBuilder("nested-repeat")
            .Start()
            .Activity(new InitializeCounterActivity(initialValue: 0, counterKey: "outer"))
            .Repeat("outer-loop", outerIter => outerIter
                .While(
                    ctx => ctx.TryGetValue("outer", out var c) && (int)c < 2,
                    outerBody => outerBody
                        .Activity(new LogActivity("outer-iteration"))
                        .Activity(new InitializeCounterActivity(initialValue: 0, counterKey: "inner"))
                        .Repeat("inner-loop", innerIter => innerIter
                            .While(
                                ctx => ctx.TryGetValue("inner", out var c) && (int)c < 3,
                                innerBody => innerBody
                                    .Activity(new LogActivity("inner-iteration"))
                                    .Activity(new IncrementCounterActivity("inner"))
                            )
                        )
                        .Activity(new IncrementCounterActivity("outer"))
                )
            )
            .Activity(new LogActivity("after-nested"))
            .End()
            .Build();

        var engine = new WorkflowEngine();
        var instance = engine.CreateInstance(workflow, "nested-iterate-001");

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var outerCount = completed.ExecutionLog
            .Count(l => l.Contains("outer-iteration: Executing: outer-iteration"));
        outerCount.Should().Be(2);

        var innerCount = completed.ExecutionLog
            .Count(l => l.Contains("inner-iteration: Executing: inner-iteration"));
        innerCount.Should().Be(6);

        var logList3 = completed.ExecutionLog.ToList();
        var lastInnerIndex = logList3.FindLastIndex(l => l.Contains("inner-iteration"));
        var afterIndex = logList3.FindIndex(l => l.Contains("after-nested"));
        lastInnerIndex.Should().BeLessThan(afterIndex);
    }

    #endregion

    #region Helper Activities

    public class InitializeCounterActivity : Activity
    {
        private readonly int _initialValue;
        private readonly string _counterKey;

        public InitializeCounterActivity(int initialValue = 0, string counterKey = "counter")
        {
            _initialValue = initialValue;
            _counterKey = counterKey;
            Id = $"init-{counterKey}";
        }

        public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
        {
            Log(context, $"Initializing {_counterKey} to {_initialValue}");
            var result = CopyData(incomingToken);
            result.SetValue(_counterKey, _initialValue);
            return result;
        }
    }

    public class IncrementCounterActivity : Activity
    {
        private readonly string _counterKey;

        public IncrementCounterActivity(string counterKey = "counter")
        {
            _counterKey = counterKey;
            Id = $"increment-{counterKey}";
        }

        public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
        {
            Log(context, $"Incrementing {_counterKey}");
            var result = CopyData(incomingToken);

            if (result.TryGetValue<int>(_counterKey, out var count))
                result.SetValue(_counterKey, count + 1);
            else
                result.SetValue(_counterKey, 1);

            return result;
        }
    }

    public class AddToSumActivity : Activity
    {
        private readonly int _value;

        public AddToSumActivity(int value = 1)
        {
            _value = value;
            Id = $"add-{value}";
        }

        public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
        {
            Log(context, $"Adding {_value} to sum");
            var result = CopyData(incomingToken);

            if (result.TryGetValue<int>("sum", out var sum))
                result.SetValue("sum", sum + _value);

            return result;
        }
    }

    #endregion
}
