using FluentAssertions;
using Marcato.PetriNet;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

/// <summary>
/// Test suite for Repeat/While loops
/// Covers basic iteration, edge cases, and nesting with Decision/Fork
/// </summary>
public class RepeatWorkflowBuilderTests
{
    private static (WorkflowEngine Engine, InMemoryWorkflowEventLog Store) CreateEngine()
    {
        var store = new InMemoryWorkflowEventLog();
        return (new WorkflowEngine(eventLog: store), store);
    }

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

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "repeat-001");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("repeat-001");
        var transitions = events.OfType<TransitionCompletedEvent>().ToList();

        transitions.Count(e => e.ActivityId == "loop-iteration").Should().Be(3);

        var lastIterSeq = transitions.Where(e => e.ActivityId == "loop-iteration").Max(e => e.SequenceNumber);
        var afterLoopSeq = transitions.First(e => e.ActivityId == "after-loop").SequenceNumber;
        lastIterSeq.Should().BeLessThan(afterLoopSeq);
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

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "zero-repeat-001");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("zero-repeat-001");
        var transitions = events.OfType<TransitionCompletedEvent>().ToList();
        transitions.Should().NotContain(e => e.ActivityId == "should-not-run");
        transitions.Should().Contain(e => e.ActivityId == "after-loop");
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

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "data-repeat-001",
            new Dictionary<string, object> { { "sum", 0 } });
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("data-repeat-001");
        events.OfType<TransitionCompletedEvent>()
            .Count(e => e.ActivityId == "add-10")
            .Should().Be(3);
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

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "decision-repeat-001",
            new Dictionary<string, object> { { "loopMode", true }, { "counter", 0 } });
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("decision-repeat-001");
        var transitions = events.OfType<TransitionCompletedEvent>().ToList();
        transitions.Should().Contain(e => e.ActivityId == "enter-loop-branch");
        transitions.Should().Contain(e => e.ActivityId == "loop-body");
        transitions.Should().Contain(e => e.ActivityId == "exit-loop-branch");
        transitions.Should().NotContain(e => e.ActivityId == "skip-loop-branch");

        var enterSeq = transitions.First(e => e.ActivityId == "enter-loop-branch").SequenceNumber;
        var loopSeq  = transitions.First(e => e.ActivityId == "loop-body").SequenceNumber;
        var exitSeq  = transitions.First(e => e.ActivityId == "exit-loop-branch").SequenceNumber;
        enterSeq.Should().BeLessThan(loopSeq);
        loopSeq.Should().BeLessThan(exitSeq);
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

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "decision-repeat-else-001",
            new Dictionary<string, object> { { "loopMode", false }, { "counter", 0 } });
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("decision-repeat-else-001");
        var transitions = events.OfType<TransitionCompletedEvent>().ToList();
        transitions.Should().NotContain(e => e.ActivityId == "enter-loop-branch");
        transitions.Should().NotContain(e => e.ActivityId == "loop-body");
        transitions.Should().Contain(e => e.ActivityId == "skip-loop-branch");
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

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "iterate-decision-001");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("iterate-decision-001");
        var transitions = events.OfType<TransitionCompletedEvent>().ToList();
        transitions.Count(e => e.ActivityId == "iteration-start").Should().Be(3);
        transitions.Count(e => e.ActivityId == "counter-is-one").Should().Be(1);
        transitions.Count(e => e.ActivityId == "counter-not-one").Should().Be(2);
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

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "iterate-fork-001");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("iterate-fork-001");
        var transitions = events.OfType<TransitionCompletedEvent>().ToList();
        transitions.Count(e => e.ActivityId == "parallel-task-a").Should().Be(2);
        transitions.Count(e => e.ActivityId == "parallel-task-b").Should().Be(2);

        var firstStartSeq = transitions.First(e => e.ActivityId == "iteration-start").SequenceNumber;
        var firstTaskASeq = transitions.First(e => e.ActivityId == "parallel-task-a").SequenceNumber;
        var firstTaskBSeq = transitions.First(e => e.ActivityId == "parallel-task-b").SequenceNumber;
        var firstEndSeq   = transitions.First(e => e.ActivityId == "iteration-end").SequenceNumber;
        firstStartSeq.Should().BeLessThan(firstTaskASeq);
        firstStartSeq.Should().BeLessThan(firstTaskBSeq);
        firstTaskASeq.Should().BeLessThan(firstEndSeq);
        firstTaskBSeq.Should().BeLessThan(firstEndSeq);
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

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "fork-iterate-001");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("fork-iterate-001");
        var transitions = events.OfType<TransitionCompletedEvent>().ToList();
        transitions.Count(e => e.ActivityId == "branch-a-iteration").Should().Be(2);
        transitions.Count(e => e.ActivityId == "branch-b-iteration").Should().Be(3);

        var lastBranchSeq = transitions
            .Where(e => e.ActivityId == "branch-a-iteration" || e.ActivityId == "branch-b-iteration")
            .Max(e => e.SequenceNumber);
        var joinSeq = transitions.First(e => e.ActivityId == "join").SequenceNumber;
        lastBranchSeq.Should().BeLessThan(joinSeq);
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

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "nested-iterate-001");
        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("nested-iterate-001");
        var transitions = events.OfType<TransitionCompletedEvent>().ToList();
        transitions.Count(e => e.ActivityId == "outer-iteration").Should().Be(2);
        transitions.Count(e => e.ActivityId == "inner-iteration").Should().Be(6);

        var lastInnerSeq = transitions.Where(e => e.ActivityId == "inner-iteration").Max(e => e.SequenceNumber);
        var afterSeq     = transitions.First(e => e.ActivityId == "after-nested").SequenceNumber;
        lastInnerSeq.Should().BeLessThan(afterSeq);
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
            var result = CopyData(incomingToken);
            if (result.TryGetValue<int>("sum", out var sum))
                result.SetValue("sum", sum + _value);
            return result;
        }
    }

    #endregion
}
