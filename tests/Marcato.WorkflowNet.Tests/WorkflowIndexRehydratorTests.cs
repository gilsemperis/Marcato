using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Marcato.PetriNet;
using Marcato.WorkflowNet;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

// ── Test doubles ──────────────────────────────────────────────────────────────

/// <summary>Stamps a correlation field onto the token (so the message wait has a key).</summary>
file sealed class SetFieldActivity : Activity
{
    private readonly string _key, _value;
    public SetFieldActivity(string key, string value) { Id = "set-field"; _key = key; _value = value; }
    public override Task<TokenData> Execute(IActivityContext ctx, IToken incoming)
    {
        var result = CopyData(incoming);
        result.SetValue(_key, _value);
        return Task.FromResult(result);
    }
}

/// <summary>Records its id into a shared list when it runs (proves which branch executed).</summary>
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

public class WorkflowIndexRehydratorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // A reply-or-timeout race, mirroring the ExpenseFlow manager-decision wait.
    private static WorkflowNet RaceWorkflow(List<string> log, TimeSpan timeout, string correlationValue = "T-1")
        => new ActivityWorkflowBuilder("reply-or-timeout")
            .Activity(new SetFieldActivity("threadId", correlationValue))
            .ReceiveOrTimeout("EmailReply", "threadId",
                onReply: b => b.Activity(new TagActivity("replied", log)),
                timeout: timeout,
                onTimeout: b => b.Activity(new TagActivity("timedout", log)))
            .Build();

    private static WorkflowEngine NewEngine(
        ISnapshotStore snapshots, ICorrelationStore correlations, IDeadlineStore deadlines,
        TimeProvider clock, ISnapshotPolicy? policy = null)
        => new(
            eventLog: new InMemoryWorkflowEventLog(),
            snapshotStore: snapshots,
            snapshotPolicy: policy,
            correlationStore: correlations,
            deadlineStore: deadlines,
            timeProvider: clock);

    // ── 1. The park snapshot carries the open waits ──────────────────────────

    [Fact]
    public async Task Park_Snapshot_Records_OpenWaits_For_Message_And_Deadline()
    {
        var log = new List<string>();
        var clock = new FakeClock(T0);
        var snapshots = new InMemorySnapshotStore();
        var engine = NewEngine(snapshots, new InMemoryCorrelationStore(), new InMemoryDeadlineStore(), clock);
        var wf = RaceWorkflow(log, TimeSpan.FromHours(1));

        var instance = engine.CreateInstance(wf);
        await engine.ExecuteToCompletion(instance);
        Assert.Equal(WorkflowInstanceStatus.Waiting, instance.Status);

        var snapshot = await snapshots.LoadLatestAsync(instance.Id);
        Assert.NotNull(snapshot);
        Assert.Equal(WorkflowInstanceStatus.Waiting, snapshot!.Status);
        Assert.Equal(2, snapshot.OpenWaits.Count);

        var messageWait = Assert.Single(snapshot.OpenWaits, w => w.MessageType == "EmailReply");
        Assert.Equal("T-1", messageWait.CorrelationValue);
        Assert.Null(messageWait.Deadline);

        var timedWait = Assert.Single(snapshot.OpenWaits, w => w.Deadline != null);
        Assert.Equal(T0 + TimeSpan.FromHours(1), timedWait.Deadline);
        Assert.Equal(string.Empty, timedWait.CorrelationValue);
    }

    // ── 2. ListWaitingAsync returns only genuinely-parked instances ───────────

    [Fact]
    public async Task ListWaiting_Excludes_Completed_Instances()
    {
        var log = new List<string>();
        var clock = new FakeClock(T0);
        var snapshots = new InMemorySnapshotStore();
        var correlations = new InMemoryCorrelationStore();
        // AlwaysSnapshot so the post-resume step overwrites the parked (Waiting) snapshot.
        var engine = NewEngine(snapshots, correlations, new InMemoryDeadlineStore(), clock,
            AlwaysSnapshotPolicy.Instance);

        // Instance A: park, then resume to completion. The post-resume step overwrites the parked
        // (Waiting) snapshot, so A's latest snapshot is no longer Waiting.
        var done = engine.CreateInstance(RaceWorkflow(log, TimeSpan.FromHours(1), "A"));
        await engine.ExecuteToCompletion(done);
        var resumed = await engine.Resume(done.Workflow, "EmailReply", "A");
        Assert.Equal(WorkflowInstanceStatus.Completed, resumed!.Status);
        Assert.NotEqual(WorkflowInstanceStatus.Waiting, (await snapshots.LoadLatestAsync(done.Id))!.Status);

        // Instance B: still parked.
        var parked = engine.CreateInstance(RaceWorkflow(log, TimeSpan.FromHours(1), "B"));
        await engine.ExecuteToCompletion(parked);

        // ListWaiting returns only the genuinely-parked instance.
        var only = Assert.Single(await snapshots.ListWaitingAsync());
        Assert.Equal(parked.Id, only.WorkflowInstanceId);
    }

    // ── 3. Restart → rehydrate → a reply resumes the instance ────────────────

    [Fact]
    public async Task Rehydrate_Then_Reply_Resumes_After_Restart()
    {
        var log = new List<string>();
        var clock = new FakeClock(T0);
        var snapshots = new InMemorySnapshotStore();   // durable across the "restart"
        var wf = RaceWorkflow(log, TimeSpan.FromHours(1));

        // Park on the pre-restart engine.
        var pre = NewEngine(snapshots, new InMemoryCorrelationStore(), new InMemoryDeadlineStore(), clock);
        var instance = pre.CreateInstance(wf);
        await pre.ExecuteToCompletion(instance);
        Assert.Equal(WorkflowInstanceStatus.Waiting, instance.Status);

        // Restart: fresh (empty) volatile indexes, same durable snapshot store.
        var correlations = new InMemoryCorrelationStore();
        var deadlines = new InMemoryDeadlineStore();
        var post = NewEngine(snapshots, correlations, deadlines, clock);

        // Cold: the reply would resolve to nothing before rehydration.
        Assert.Null(await correlations.ResolveAsync("EmailReply", "T-1"));
        Assert.Null(await post.Resume(wf, "EmailReply", "T-1"));

        // Rehydrate from durable snapshots.
        var result = await new WorkflowIndexRehydrator(snapshots, correlations, deadlines).RehydrateAsync();
        Assert.Equal(1, result.Instances);
        Assert.Equal(1, result.Correlations);
        Assert.Equal(1, result.Deadlines);

        // Warm: the index now resolves, and the reply resumes the instance.
        Assert.Equal(instance.Id, await correlations.ResolveAsync("EmailReply", "T-1"));
        var resumed = await post.Resume(wf, "EmailReply", "T-1");
        Assert.NotNull(resumed);
        Assert.Equal(WorkflowInstanceStatus.Completed, resumed!.Status);
        Assert.Contains("replied", log);
        Assert.DoesNotContain("timedout", log);
    }

    // ── 4. Restart → rehydrate → the deadline still fires ────────────────────

    [Fact]
    public async Task Rehydrate_Then_Timeout_Fires_After_Restart()
    {
        var log = new List<string>();
        var clock = new FakeClock(T0);
        var snapshots = new InMemorySnapshotStore();
        var wf = RaceWorkflow(log, TimeSpan.FromHours(1));

        var pre = NewEngine(snapshots, new InMemoryCorrelationStore(), new InMemoryDeadlineStore(), clock);
        var instance = pre.CreateInstance(wf);
        await pre.ExecuteToCompletion(instance);

        // Restart with empty indexes.
        var correlations = new InMemoryCorrelationStore();
        var deadlines = new InMemoryDeadlineStore();
        var post = NewEngine(snapshots, correlations, deadlines, clock);

        // Cold: the scheduler sees no deadlines even after the due time.
        clock.Advance(TimeSpan.FromHours(2));
        Assert.Empty(await deadlines.DueBeforeAsync(clock.GetUtcNow()));

        // Rehydrate, then the scheduler finds the due deadline and fires the timeout branch.
        await new WorkflowIndexRehydrator(snapshots, correlations, deadlines).RehydrateAsync();
        var entry = Assert.Single(await deadlines.DueBeforeAsync(clock.GetUtcNow()));
        Assert.Equal(instance.Id, entry.InstanceId);
        Assert.Equal(T0 + TimeSpan.FromHours(1), entry.DueUtc);

        var resumed = await post.ExpireWait(wf, entry.InstanceId, entry.TransitionId);
        Assert.NotNull(resumed);
        Assert.Equal(WorkflowInstanceStatus.Completed, resumed!.Status);
        Assert.Contains("timedout", log);
        Assert.DoesNotContain("replied", log);
    }

    // ── 5. Rehydration is idempotent and empty when nothing is parked ─────────

    [Fact]
    public async Task Rehydrate_Empty_When_Nothing_Waiting()
    {
        var snapshots = new InMemorySnapshotStore();
        var result = await new WorkflowIndexRehydrator(
            snapshots, new InMemoryCorrelationStore(), new InMemoryDeadlineStore()).RehydrateAsync();
        Assert.Equal(0, result.Instances);
        Assert.Equal(0, result.Correlations);
        Assert.Equal(0, result.Deadlines);
    }
}
