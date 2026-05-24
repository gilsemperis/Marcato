using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VibeWorkflow.PetriNet;
using VibeWorkflow.WorkflowNet;
using Xunit;

namespace VibeWorkflow.WorkflowNet.Tests;

// ── Test doubles ──────────────────────────────────────────────────────────────

/// <summary>A TimeProvider whose UtcNow can be set/advanced by tests.</summary>
internal sealed class FakeClock : TimeProvider
{
    private DateTimeOffset _now;
    public FakeClock(DateTimeOffset start) => _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
    public void Set(DateTimeOffset to) => _now = to;
}

/// <summary>Sets a fixed token-data field, simulating "SendEmail records the thread id".</summary>
file sealed class SetCorrelationActivity : Activity
{
    private readonly string _key, _value;
    public SetCorrelationActivity(string key, string value) { Id = "set-correlation"; _key = key; _value = value; }
    public override Task<TokenData> Execute(IActivityContext ctx, IToken incoming)
    {
        var result = CopyData(incoming);
        result.SetValue(_key, _value);
        return Task.FromResult(result);
    }
}

/// <summary>Records its tag into a shared list when it runs (proves which branch executed).</summary>
file sealed class TagActivity : Activity
{
    private readonly List<string> _log;
    public TagActivity(string tag, List<string> log) { Id = tag; _log = log; }
    public override Task<TokenData> Execute(IActivityContext ctx, IToken incoming)
    {
        lock (_log) _log.Add(Id);
        return Task.FromResult(CopyData(incoming));
    }
}

// ── Tests ───────────────────────────────────────────────────────────────────

public class MessageWaitTimeoutTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static (WorkflowEngine engine, FakeClock clock, InMemoryDeadlineStore deadlines,
        InMemoryCorrelationStore correlations, InMemoryWorkflowEventStore events)
        NewEngine()
    {
        var clock = new FakeClock(T0);
        var events = new InMemoryWorkflowEventStore();
        var deadlines = new InMemoryDeadlineStore();
        var correlations = new InMemoryCorrelationStore();
        var engine = new WorkflowEngine(
            eventStore: events,
            snapshotStore: new InMemorySnapshotStore(),
            correlationStore: correlations,
            deadlineStore: deadlines,
            timeProvider: clock);
        return (engine, clock, deadlines, correlations, events);
    }

    private static WorkflowNet RaceWorkflow(List<string> log, TimeSpan timeout, string correlationValue = "T-1")
        => new ActivityWorkflowBuilder("reply-or-timeout")
            .Activity(new SetCorrelationActivity("threadId", correlationValue))
            .ReceiveOrTimeout("EmailReply", "threadId",
                onReply: b => b.Activity(new TagActivity("replied", log)),
                timeout: timeout,
                onTimeout: b => b.Activity(new TagActivity("timedout", log)))
            .Build();

    // ── 1. Timeout fires via the scheduler poll → ExpireWait ─────────────────

    [Fact]
    public async Task Timeout_Fires_TimeoutBranch_When_Deadline_Elapses()
    {
        var log = new List<string>();
        var (engine, clock, deadlines, _, _) = NewEngine();
        var wf = RaceWorkflow(log, TimeSpan.FromHours(1));

        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);
        Assert.Equal(WorkflowInstanceStatus.Waiting, instance.Status);

        // Advance past the deadline and run the scheduler poll.
        clock.Advance(TimeSpan.FromHours(2));
        var due = await deadlines.DueBeforeAsync(clock.GetUtcNow());
        var entry = Assert.Single(due);

        var resumed = await engine.ExpireWait(wf, entry.InstanceId, entry.TransitionId);

        Assert.NotNull(resumed);
        Assert.Equal(WorkflowInstanceStatus.Completed, resumed!.Status);
        Assert.Contains("timedout", log);
        Assert.DoesNotContain("replied", log);
    }

    // ── 2. Reply before the deadline → reply branch; late expire no-ops ──────

    [Fact]
    public async Task Reply_Before_Deadline_Takes_ReplyBranch()
    {
        var log = new List<string>();
        var (engine, clock, deadlines, _, _) = NewEngine();
        var wf = RaceWorkflow(log, TimeSpan.FromHours(1));

        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);

        var resumed = await engine.Resume(wf, "EmailReply", "T-1");
        Assert.NotNull(resumed);
        Assert.Equal(WorkflowInstanceStatus.Completed, resumed!.Status);
        Assert.Contains("replied", log);
        Assert.DoesNotContain("timedout", log);

        // The reply win removed the sibling deadline (proactive dereg): the scheduler finds nothing.
        clock.Advance(TimeSpan.FromHours(2));
        var due = await deadlines.DueBeforeAsync(clock.GetUtcNow());
        Assert.Empty(due);
    }

    [Fact]
    public async Task Late_ExpireWait_After_Reply_Is_NoOp()
    {
        var log = new List<string>();
        var (engine, clock, deadlines, _, _) = NewEngine();
        var wf = RaceWorkflow(log, TimeSpan.FromHours(1));

        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);

        // Capture the timed transition id before resuming (the reply will deregister it).
        var due = await deadlines.DueBeforeAsync(T0 + TimeSpan.FromHours(2));
        var timedTransitionId = Assert.Single(due).TransitionId;

        await engine.Resume(wf, "EmailReply", "T-1");
        log.Clear();

        // Scheduler fires late for the (now removed) deadline → no-op.
        clock.Advance(TimeSpan.FromHours(2));
        var result = await engine.ExpireWait(wf, instance.Id, timedTransitionId);
        Assert.Null(result);
        Assert.DoesNotContain("timedout", log);
    }

    // ── 3. Defensive guard: ExpireWait before the deadline is a no-op ────────

    [Fact]
    public async Task ExpireWait_Before_Deadline_Is_NoOp()
    {
        var log = new List<string>();
        var (engine, clock, deadlines, _, _) = NewEngine();
        var wf = RaceWorkflow(log, TimeSpan.FromHours(1));

        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);

        // Find the deadline but do NOT advance the clock.
        var due = await deadlines.DueBeforeAsync(T0 + TimeSpan.FromHours(2));
        var timedTransitionId = Assert.Single(due).TransitionId;

        var result = await engine.ExpireWait(wf, instance.Id, timedTransitionId);
        Assert.Null(result);
        Assert.DoesNotContain("timedout", log);

        // Deadline registration is still present (not consumed).
        Assert.NotNull(await deadlines.GetAsync(instance.Id, timedTransitionId));
    }

    // ── 4. Timeout wins, then a late reply no-ops ────────────────────────────

    [Fact]
    public async Task Late_Reply_After_Timeout_Is_NoOp()
    {
        var log = new List<string>();
        var (engine, clock, deadlines, correlations, _) = NewEngine();
        var wf = RaceWorkflow(log, TimeSpan.FromHours(1));

        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);

        clock.Advance(TimeSpan.FromHours(2));
        var entry = Assert.Single(await deadlines.DueBeforeAsync(clock.GetUtcNow()));
        await engine.ExpireWait(wf, entry.InstanceId, entry.TransitionId);
        Assert.Contains("timedout", log);

        // The timeout win removed the sibling correlation, so a late reply finds nothing.
        Assert.Null(await correlations.ResolveAsync("EmailReply", "T-1"));
        var late = await engine.Resume(wf, "EmailReply", "T-1");
        Assert.Null(late);
        Assert.DoesNotContain("replied", log);
    }

    // ── 5. WorkflowSuspendedEvent carries deadline / correlation per wait ────

    [Fact]
    public async Task Park_Emits_Suspended_Events_For_Message_And_Timed_Waits()
    {
        var log = new List<string>();
        var (engine, _, _, _, events) = NewEngine();
        var wf = RaceWorkflow(log, TimeSpan.FromHours(1));

        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);

        var suspended = (await events.LoadAsync(instance.Id)).OfType<WorkflowSuspendedEvent>().ToList();
        Assert.Equal(2, suspended.Count);

        var messageWait = Assert.Single(suspended, e => e.MessageType == "EmailReply");
        Assert.Equal("T-1", messageWait.CorrelationValue);
        Assert.Null(messageWait.Deadline);

        var timedWait = Assert.Single(suspended, e => e.Deadline != null);
        Assert.Equal(T0 + TimeSpan.FromHours(1), timedWait.Deadline);
        Assert.Equal(string.Empty, timedWait.CorrelationValue);
    }

    // ── 6. Deadline store semantics ──────────────────────────────────────────

    [Fact]
    public async Task InMemoryDeadlineStore_DueBefore_Returns_Only_Due_Entries()
    {
        var store = new InMemoryDeadlineStore();
        await store.RegisterAsync("i1", "t1", T0 + TimeSpan.FromMinutes(10));
        await store.RegisterAsync("i2", "t2", T0 + TimeSpan.FromMinutes(30));

        var due = await store.DueBeforeAsync(T0 + TimeSpan.FromMinutes(20));
        var entry = Assert.Single(due);
        Assert.Equal("i1", entry.InstanceId);

        Assert.Equal(T0 + TimeSpan.FromMinutes(30), await store.GetAsync("i2", "t2"));
        await store.RemoveAsync("i1", "t1");
        Assert.Null(await store.GetAsync("i1", "t1"));
    }

    [Fact]
    public async Task NullDeadlineStore_Records_Nothing()
    {
        var store = NullDeadlineStore.Instance;
        await store.RegisterAsync("i1", "t1", T0);
        Assert.Null(await store.GetAsync("i1", "t1"));
        Assert.Empty(await store.DueBeforeAsync(T0 + TimeSpan.FromDays(1)));
    }

    // ── 7. Without a deadline store, the timed wait simply never fires ───────

    [Fact]
    public async Task Without_DeadlineStore_Scheduler_Finds_Nothing()
    {
        var log = new List<string>();
        // Engine with default (Null) deadline store + correlation store for the reply path.
        var engine = new WorkflowEngine(
            snapshotStore: new InMemorySnapshotStore(),
            correlationStore: new InMemoryCorrelationStore());
        var wf = RaceWorkflow(log, TimeSpan.FromHours(1));

        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);
        Assert.Equal(WorkflowInstanceStatus.Waiting, instance.Status);

        // Reply still works even though timeouts are inert.
        var resumed = await engine.Resume(wf, "EmailReply", "T-1");
        Assert.NotNull(resumed);
        Assert.Equal(WorkflowInstanceStatus.Completed, resumed!.Status);
        Assert.Contains("replied", log);
    }
}
