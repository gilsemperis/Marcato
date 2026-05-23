using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VibeWorkflow.PetriNet;
using Xunit;

namespace VibeWorkflow.WorkflowNet.Tests;

// Records Execute/Compensate calls into shared lists so tests can assert ordering and counts.
file class RecordingActivity : Activity
{
    private readonly List<string> _executed;
    private readonly List<string> _compensated;

    public RecordingActivity(string id, List<string> executed, List<string> compensated)
    {
        Id = id;
        _executed = executed;
        _compensated = compensated;
    }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        lock (_executed) _executed.Add(Id);
        return Task.FromResult(CopyData(incomingToken));
    }

    public override Task Compensate(IActivityContext context, IToken ownOutput, WorkflowError cause)
    {
        lock (_compensated) _compensated.Add(Id);
        return Task.CompletedTask;
    }
}

// Throws on the first N executions, then succeeds — drives the rollback-and-resume path.
file class FlakyActivity : Activity
{
    private readonly int _failTimes;
    private readonly List<string> _executed;
    private int _attempts;

    public FlakyActivity(string id, int failTimes, List<string> executed)
    {
        Id = id;
        _failTimes = failTimes;
        _executed = executed;
    }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        lock (_executed) _executed.Add(Id);
        var attempt = Interlocked.Increment(ref _attempts);
        if (attempt <= _failTimes)
            throw new InvalidOperationException($"flaky failure #{attempt}");
        return Task.FromResult(CopyData(incomingToken));
    }
}

// Always throws — the unconditional failure inside a scope.
file class BoomActivity : Activity
{
    public BoomActivity(string id = "boom") { Id = id; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
        => throw new InvalidOperationException("boom");
}

public class RecoveryPointTests
{
    private static (WorkflowEngine Engine, InMemoryWorkflowEventStore Store) CreateEngine()
    {
        var store = new InMemoryWorkflowEventStore();
        return (new WorkflowEngine(eventStore: store), store);
    }

    // ─── RestoreMarking (internal repair) ────────────────────────────────────

    [Fact]
    public async Task RestoreMarking_ResetsMarkingAndVariables_OnTheSameInstance()
    {
        var (engine, _) = CreateEngine();
        var workflow = new ActivityWorkflowBuilder("restore")
            .Start()
            .Activity(new LogActivity("s1"))
            .Activity(new LogActivity("s2"))
            .End()
            .Build();

        var instance = engine.CreateInstance(workflow, "restore-1");

        // Advance one step, then capture the marking we want to roll back to.
        await engine.StepInstance(instance);
        var snapshot = engine.CaptureSnapshot(instance);
        var anchorPlaces = snapshot.Marking.Select(m => m.PlaceId).OrderBy(p => p).ToList();
        anchorPlaces.Should().NotBeEmpty();

        // Run to completion so the marking moves to the sink, then dirty a variable.
        await engine.ExecuteToCompletion(instance);
        instance.IsComplete.Should().BeTrue();
        instance.Variables["sentinel"] = "should-be-reverted";

        // Restoring repairs the live instance in place — same object, earlier marking.
        engine.RestoreMarking(instance, snapshot);

        instance.Marking.OccupiedPlaces().Select(p => p.Id).OrderBy(p => p).Should().Equal(anchorPlaces);
        instance.IsComplete.Should().BeFalse();
        instance.Variables.Should().NotContainKey("sentinel");
    }

    // ─── Bracket events on a clean run ───────────────────────────────────────

    [Fact]
    public async Task RecoveryPoint_CleanRun_BracketsTheScope_AndCompletes()
    {
        var (engine, store) = CreateEngine();
        var workflow = new ActivityWorkflowBuilder("clean")
            .Start()
            .RecoveryPoint("scope", s => s.Activity(new LogActivity("inside")))
            .End()
            .Build();

        var instance = engine.CreateInstance(workflow, "clean-1");
        var done = await engine.ExecuteToCompletion(instance);

        done.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.LoadAsync("clean-1");
        events.OfType<RecoveryPointEnteredEvent>().Should().ContainSingle(e => e.ScopeId == "scope");
        events.OfType<RecoveryPointExitedEvent>().Should().ContainSingle(e => e.ScopeId == "scope");
        // Entry must be bracketed before exit.
        var entered = events.OfType<RecoveryPointEnteredEvent>().Single().SequenceNumber;
        var exited = events.OfType<RecoveryPointExitedEvent>().Single().SequenceNumber;
        entered.Should().BeLessThan(exited);
    }

    // ─── Rollback + resume ───────────────────────────────────────────────────

    [Fact]
    public async Task RecoveryPoint_WithRetryBudget_RollsBackAndResumes_ThenCompletes()
    {
        var executed = new List<string>();

        var (engine, store) = CreateEngine();
        var workflow = new ActivityWorkflowBuilder("retry")
            .Start()
            .RecoveryPoint("scope", s => s.Activity(new FlakyActivity("flaky", failTimes: 1, executed)), maxRetries: 1)
            .End()
            .Build();

        var instance = engine.CreateInstance(workflow, "retry-1");
        var done = await engine.ExecuteToCompletion(instance);

        // It failed once, rolled back to the entry snapshot, resumed, and succeeded the second time.
        done.Status.Should().Be(WorkflowInstanceStatus.Completed);
        executed.Where(id => id == "flaky").Should().HaveCount(2);

        var events = await store.LoadAsync("retry-1");
        events.OfType<RecoveryPointRolledBackEvent>().Should().ContainSingle(e =>
            e.ScopeId == "scope" && e.RemainingRetries == 0);
        events.OfType<RecoveryPointExitedEvent>().Should().ContainSingle(e => e.ScopeId == "scope");
    }

    [Fact]
    public async Task RecoveryPoint_Rollback_OnlyCompensatesInScopeEffects_NotEarlierOnes()
    {
        // A runs before the scope; B runs inside it; then a flaky activity fails once.
        // The rollback must compensate only the in-scope B (and restore the marking), leave A
        // untouched, then the resumed body re-runs B and the now-passing flaky to completion.
        var executed = new List<string>();
        var compensated = new List<string>();

        var (engine, _) = CreateEngine();
        var workflow = new ActivityWorkflowBuilder("scoped")
            .Start()
            .Activity(new RecordingActivity("A", executed, compensated))
            .RecoveryPoint("scope", s => s
                .Activity(new RecordingActivity("B", executed, compensated))
                .Activity(new FlakyActivity("flaky", failTimes: 1, executed)),
                maxRetries: 1)
            .End()
            .Build();

        var instance = engine.CreateInstance(workflow, "scoped-1");
        var done = await engine.ExecuteToCompletion(instance);

        done.Status.Should().Be(WorkflowInstanceStatus.Completed);

        // A is outside the scope, so its effect is never undone.
        compensated.Should().NotContain("A");
        // B is inside the scope and is compensated exactly once — on the rollback.
        compensated.Where(id => id == "B").Should().HaveCount(1);
        // B re-runs on resume; the flaky activity runs twice (fail then succeed).
        executed.Where(id => id == "B").Should().HaveCount(2);
        executed.Where(id => id == "flaky").Should().HaveCount(2);
    }

    // ─── Escalation to total abort ───────────────────────────────────────────

    [Fact]
    public async Task RecoveryPoint_WithNoBudget_CompensatesScope_Escalates_ThenTotalAborts()
    {
        // maxRetries:0 → roll back then escalate immediately. The failure is unrecoverable, so it
        // escalates to a total abort. Compensation is staged: the in-scope B first, then the
        // earlier A, each undone exactly once, ending Compensated.
        var executed = new List<string>();
        var compensated = new List<string>();

        var (engine, store) = CreateEngine();
        var workflow = new ActivityWorkflowBuilder("escalate")
            .Start()
            .Activity(new RecordingActivity("A", executed, compensated))
            .RecoveryPoint("scope", s => s
                .Activity(new RecordingActivity("B", executed, compensated))
                .Activity(new BoomActivity()),
                maxRetries: 0)
            .End()
            .Build();

        var instance = engine.CreateInstance(workflow, "escalate-1");
        var done = await engine.ExecuteToCompletion(instance);

        done.Status.Should().Be(WorkflowInstanceStatus.Compensated);
        // Staged, newest-first across scopes: in-scope B is undone before the earlier A.
        compensated.Should().Equal("B", "A");

        var events = await store.LoadAsync("escalate-1");
        events.OfType<RecoveryPointEscalatedEvent>().Should().ContainSingle(e => e.ScopeId == "scope");
        events.OfType<RecoveryPointExitedEvent>().Should().BeEmpty(); // never exited cleanly
        // Each effect undone exactly once despite staged compensation.
        events.OfType<CompensatedEvent>().Where(e => e.ActivityId == "B").Should().HaveCount(1);
        events.OfType<CompensatedEvent>().Where(e => e.ActivityId == "A").Should().HaveCount(1);
    }

    // ─── Nesting + escalation across scopes ──────────────────────────────────

    [Fact]
    public async Task RecoveryPoint_Nested_InnerEscalates_OuterRetries_ThenCompletes()
    {
        // Inner scope has no budget; the outer scope has one retry. A flaky activity inside the
        // inner scope fails once: the inner scope escalates, the outer scope rolls back to its
        // entry and resumes the whole outer body, and the now-passing flaky completes.
        var executed = new List<string>();

        var (engine, store) = CreateEngine();
        var workflow = new ActivityWorkflowBuilder("nested")
            .Start()
            .RecoveryPoint("outer", outer => outer
                .RecoveryPoint("inner", inner => inner
                    .Activity(new FlakyActivity("flaky", failTimes: 1, executed)),
                    maxRetries: 0),
                maxRetries: 1)
            .End()
            .Build();

        var instance = engine.CreateInstance(workflow, "nested-1");
        var done = await engine.ExecuteToCompletion(instance);

        done.Status.Should().Be(WorkflowInstanceStatus.Completed);
        executed.Where(id => id == "flaky").Should().HaveCount(2);

        var events = await store.LoadAsync("nested-1");
        events.OfType<RecoveryPointEscalatedEvent>().Should().ContainSingle(e => e.ScopeId == "inner");
        events.OfType<RecoveryPointRolledBackEvent>().Should().ContainSingle(e => e.ScopeId == "outer");
    }

    // ─── Sequential-cut build check ──────────────────────────────────────────

    [Fact]
    public void RecoveryPoint_InsideForkBranch_RejectedAtBuildTime()
    {
        Action act = () => new ActivityWorkflowBuilder("bad")
            .Start()
            .Fork(f => f
                .Branch(b => b.RecoveryPoint("scope", s => s.Activity(new LogActivity("x"))))
                .Branch(b => b.Activity(new LogActivity("y"))))
            .End()
            .Build();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*sequential cut*");
    }

    [Fact]
    public async Task RecoveryPoint_InsideDecisionBranch_IsAllowed()
    {
        // A Decision (XOR) branch is a sequential cut — only one branch carries the token — so a
        // recovery point is permitted there.
        var (engine, _) = CreateEngine();
        var workflow = new ActivityWorkflowBuilder("xor")
            .Start()
            .Decision("d", d => d
                .Then(_ => true, b => b.RecoveryPoint("scope", s => s.Activity(new LogActivity("then"))))
                .Else(b => b.Activity(new LogActivity("else"))))
            .End()
            .Build();

        var instance = engine.CreateInstance(workflow, "xor-1");
        var done = await engine.ExecuteToCompletion(instance);

        done.Status.Should().Be(WorkflowInstanceStatus.Completed);
    }
}
