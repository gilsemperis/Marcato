using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Marcato.PetriNet;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

/// <summary>
/// Activity that sleeps for a parameterized duration and records its execution window in token data.
/// Use it to verify that fork branches run concurrently and that their timing windows overlap.
///
/// Token keys written:
///   {Id}_started_at   — DateTime.UtcNow at the start of the delay
///   {Id}_completed_at — DateTime.UtcNow immediately after the delay
///   {Id}_ran          — bool true
/// </summary>
public class DelayActivity : Activity
{
    private readonly int _delayMs;

    public DelayActivity(string id, int delayMs)
    {
        Id = id;
        _delayMs = delayMs;
    }

    public override async Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        var startedAt = DateTime.UtcNow;
        await Task.Delay(_delayMs);
        var completedAt = DateTime.UtcNow;

        var result = CopyData(incomingToken);
        result.SetValue($"{Id}_started_at", startedAt);
        result.SetValue($"{Id}_completed_at", completedAt);
        result.SetValue($"{Id}_ran", true);
        return result;
    }
}

public class ConcurrencyTests
{
    private static (WorkflowEngine Engine, InMemoryWorkflowEventLog Store) CreateEngine()
    {
        var store = new InMemoryWorkflowEventLog();
        return (new WorkflowEngine(eventLog: store), store);
    }

    /// <summary>
    /// Three branches each sleeping 200 ms should complete in roughly 200 ms total,
    /// not 600 ms. We assert under 2× the branch delay to stay green on loaded CI boxes
    /// while still proving true overlap.
    /// </summary>
    [Fact]
    public async Task Fork_ConcurrentBranches_WallClockProvesTrueParallelism()
    {
        const int delayMs = 200;

        var workflow = new ActivityWorkflowBuilder("parallel-timing")
            .Start()
            .Fork(fork => fork
                .Branch(b => b.Activity(new DelayActivity("branch-a", delayMs)))
                .Branch(b => b.Activity(new DelayActivity("branch-b", delayMs)))
                .Branch(b => b.Activity(new DelayActivity("branch-c", delayMs)))
            )
            .End()
            .Build();

        var (engine, _) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "timing-001");

        var sw = Stopwatch.StartNew();
        var completed = await engine.ExecuteToCompletion(instance);
        sw.Stop();

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        // Sequential lower bound would be 3 × 200 ms = 600 ms.
        // Require finish under 2× branch delay (400 ms) to prove real overlap.
        sw.ElapsedMilliseconds.Should().BeLessThan(delayMs * 2,
            because: $"three {delayMs} ms branches running sequentially would take {delayMs * 3} ms");
    }

    /// <summary>
    /// Execution timestamp windows of two concurrent branches must overlap.
    /// This is a structural proof that is independent of absolute elapsed time:
    /// if branch B started before branch A finished, they ran in parallel.
    /// </summary>
    [Fact]
    public async Task Fork_ConcurrentBranches_ExecutionWindowsOverlap()
    {
        const int delayMs = 200;

        var workflow = new ActivityWorkflowBuilder("overlap-test")
            .Start()
            .Fork(fork => fork
                .Branch(b => b.Activity(new DelayActivity("branch-a", delayMs)))
                .Branch(b => b.Activity(new DelayActivity("branch-b", delayMs)))
            )
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "overlap-001");
        await engine.ExecuteToCompletion(instance);

        var events = await store.ReadInstanceAsync("overlap-001");

        var eventA = events.OfType<TransitionCompletedEvent>().First(e => e.ActivityId == "branch-a");
        var eventB = events.OfType<TransitionCompletedEvent>().First(e => e.ActivityId == "branch-b");

        var aStart = (DateTime)eventA.OutputData["branch-a_started_at"];
        var aEnd   = (DateTime)eventA.OutputData["branch-a_completed_at"];
        var bStart = (DateTime)eventB.OutputData["branch-b_started_at"];
        var bEnd   = (DateTime)eventB.OutputData["branch-b_completed_at"];

        // [aStart, aEnd] ∩ [bStart, bEnd] ≠ ∅  ⟺  aStart < bEnd ∧ bStart < aEnd
        aStart.Should().BeBefore(bEnd,
            because: "branch-a must have started before branch-b finished if they overlapped");
        bStart.Should().BeBefore(aEnd,
            because: "branch-b must have started before branch-a finished if they overlapped");
    }

    /// <summary>
    /// Each branch writes a unique key. After the AND-join the merged token carries every
    /// key, proving that all branches contributed data to the continuation.
    /// </summary>
    [Fact]
    public async Task Fork_BranchTokenData_MergesAtAndJoin()
    {
        var workflow = new ActivityWorkflowBuilder("merge-test")
            .Start()
            .Fork(fork => fork
                .Branch(b => b.Activity(new DelayActivity("branch-a", 50)))
                .Branch(b => b.Activity(new DelayActivity("branch-b", 50)))
                .Branch(b => b.Activity(new DelayActivity("branch-c", 50)))
            )
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "merge-001");
        await engine.ExecuteToCompletion(instance);

        // The EndActivity fires after the join and CopyData(incomingToken) so its
        // OutputData has everything that the join merged from all three branches.
        var events = await store.ReadInstanceAsync("merge-001");
        var endEvent = events.OfType<TransitionCompletedEvent>()
            .First(e => e.ActivityType == "EndActivity");

        endEvent.OutputData.Should().ContainKey("branch-a_ran");
        endEvent.OutputData.Should().ContainKey("branch-b_ran");
        endEvent.OutputData.Should().ContainKey("branch-c_ran");
        endEvent.OutputData["branch-a_ran"].Should().Be(true);
        endEvent.OutputData["branch-b_ran"].Should().Be(true);
        endEvent.OutputData["branch-c_ran"].Should().Be(true);
    }

    /// <summary>
    /// Branches with very different durations must all complete before the join fires.
    /// Wall-clock time must be close to the slowest branch, not the sum.
    /// </summary>
    [Fact]
    public async Task Fork_BranchesWithVaryingDelays_JoinWaitsForSlowBranch()
    {
        const int fastMs   = 50;
        const int mediumMs = 150;
        const int slowMs   = 300;

        var workflow = new ActivityWorkflowBuilder("varying-delays")
            .Start()
            .Fork(fork => fork
                .Branch(b => b.Activity(new DelayActivity("fast",   fastMs)))
                .Branch(b => b.Activity(new DelayActivity("medium", mediumMs)))
                .Branch(b => b.Activity(new DelayActivity("slow",   slowMs)))
            )
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "varying-001");

        var sw = Stopwatch.StartNew();
        var completed = await engine.ExecuteToCompletion(instance);
        sw.Stop();

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        // Sequential sum: 500 ms. Parallel: ~300 ms. Assert < 450 ms.
        sw.ElapsedMilliseconds.Should().BeLessThan(fastMs + mediumMs + slowMs - 50,
            because: "parallel execution should be bounded by the slowest branch, not the sum");

        var events = await store.ReadInstanceAsync("varying-001");
        var completed_ids = events.OfType<TransitionCompletedEvent>()
            .Select(e => e.ActivityId)
            .ToList();
        completed_ids.Should().Contain("fast");
        completed_ids.Should().Contain("medium");
        completed_ids.Should().Contain("slow");
    }

    /// <summary>
    /// Eight branches each sleeping 100 ms should all complete in ~100 ms total.
    /// Proves the engine scales the fork width without serializing branches.
    /// </summary>
    [Fact]
    public async Task Fork_LargeFork_AllBranchesRunConcurrently()
    {
        const int branchCount = 8;
        const int delayMs = 100;

        var workflow = new ActivityWorkflowBuilder("large-fork")
            .Start()
            .Fork(fork =>
            {
                for (int i = 0; i < branchCount; i++)
                {
                    var id = $"branch-{i}";
                    fork.Branch(b => b.Activity(new DelayActivity(id, delayMs)));
                }
            })
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "large-fork-001");

        var sw = Stopwatch.StartNew();
        var completed = await engine.ExecuteToCompletion(instance);
        sw.Stop();

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        // Sequential: 800 ms. Parallel: ~100 ms. Assert < 3× branch delay to absorb CI jitter.
        sw.ElapsedMilliseconds.Should().BeLessThan(delayMs * 3,
            because: $"{branchCount} branches running sequentially would take {branchCount * delayMs} ms");

        var events = await store.ReadInstanceAsync("large-fork-001");
        for (int i = 0; i < branchCount; i++)
            events.OfType<TransitionCompletedEvent>()
                .Should().Contain(e => e.ActivityId == $"branch-{i}");
    }

    /// <summary>
    /// A fork nested inside an outer branch. Both the outer branch sibling and
    /// inner branches run concurrently. Verifies the engine handles nested AND-splits.
    /// </summary>
    [Fact]
    public async Task Fork_NestedFork_InnerAndOuterBranchesAllComplete()
    {
        var workflow = new ActivityWorkflowBuilder("nested-fork")
            .Start()
            .Fork(outer => outer
                .Branch(b => b
                    .Fork(inner => inner
                        .Branch(ib => ib.Activity(new DelayActivity("inner-a", 100)))
                        .Branch(ib => ib.Activity(new DelayActivity("inner-b", 100)))
                    )
                )
                .Branch(b => b.Activity(new DelayActivity("outer-b", 100)))
            )
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "nested-fork-001");

        var completed = await engine.ExecuteToCompletion(instance);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);

        var events = await store.ReadInstanceAsync("nested-fork-001");
        var ranIds = events.OfType<TransitionCompletedEvent>()
            .Select(e => e.ActivityId)
            .ToList();
        ranIds.Should().Contain("inner-a");
        ranIds.Should().Contain("inner-b");
        ranIds.Should().Contain("outer-b");

        // Prove the inner branches ran concurrently without a fragile wall-clock bound: the two
        // inner branches fire in the same maximal step, so both publish TransitionStarted before
        // either publishes TransitionCompleted (max started seq < min completed seq). A wall-clock
        // assertion is unreliable here — under this engine's step model the inner fork is one step
        // behind outer-b, so the run is ~2× the branch delay, and load jitter makes a tight bound flaky.
        long innerLastStarted = events.OfType<TransitionStartedEvent>()
            .Where(e => e.ActivityId is "inner-a" or "inner-b").Max(e => e.SequenceNumber);
        long innerFirstCompleted = events.OfType<TransitionCompletedEvent>()
            .Where(e => e.ActivityId is "inner-a" or "inner-b").Min(e => e.SequenceNumber);
        innerLastStarted.Should().BeLessThan(innerFirstCompleted,
            because: "the nested fork's branches must be in flight simultaneously, not serialized");
    }

    /// <summary>
    /// A fork followed immediately by sequential activities verifies that token data
    /// written by each branch is present in the activity that fires after the join.
    /// </summary>
    [Fact]
    public async Task Fork_PostJoinActivity_ReceivesMergedDataFromAllBranches()
    {
        var capturedData = new Dictionary<string, object>();

        var capturingActivity = new CapturingActivity("post-join", capturedData);

        var workflow = new ActivityWorkflowBuilder("post-join-test")
            .Start()
            .Fork(fork => fork
                .Branch(b => b.Activity(new DelayActivity("left",  50)))
                .Branch(b => b.Activity(new DelayActivity("right", 50)))
            )
            .Activity(capturingActivity)
            .End()
            .Build();

        var (engine, _) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "post-join-001");
        await engine.ExecuteToCompletion(instance);

        capturedData.Should().ContainKey("left_ran");
        capturedData.Should().ContainKey("right_ran");
        capturedData["left_ran"].Should().Be(true);
        capturedData["right_ran"].Should().Be(true);
    }

    /// <summary>
    /// Concurrent execution leaves a structural fingerprint in the event log:
    /// all branch TransitionStarted events appear before any branch TransitionCompleted
    /// event. This holds because the engine reserves and launches all enabled transitions
    /// before any of them finishes, and AppendAsync is serialised through a lock so
    /// sequence numbers reflect true arrival order across threads.
    ///
    /// For sequential execution the log would read:
    ///   Started(A) → Completed(A) → Started(B) → Completed(B) → …
    ///
    /// For concurrent execution it reads:
    ///   Started(A) → Started(B) → Started(C) → … → Completed(?) → Completed(?) → Completed(?)
    ///
    /// No timestamps or wall-clock measurements are needed.
    /// </summary>
    [Fact]
    public async Task Fork_EventLog_ShowsInterleavedStartedBeforeAnyCompleted()
    {
        var branchIds = new[] { "branch-a", "branch-b", "branch-c" };

        var workflow = new ActivityWorkflowBuilder("interleave-test")
            .Start()
            .Fork(fork => fork
                .Branch(b => b.Activity(new DelayActivity("branch-a", 150)))
                .Branch(b => b.Activity(new DelayActivity("branch-b", 150)))
                .Branch(b => b.Activity(new DelayActivity("branch-c", 150)))
            )
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "interleave-001");
        await engine.ExecuteToCompletion(instance);

        var events = await store.ReadInstanceAsync("interleave-001");

        // Collect sequence numbers for branch Started and Completed events only
        var startedSeqs = events
            .OfType<TransitionStartedEvent>()
            .Where(e => branchIds.Contains(e.ActivityId))
            .Select(e => e.SequenceNumber)
            .ToList();

        var completedSeqs = events
            .OfType<TransitionCompletedEvent>()
            .Where(e => branchIds.Contains(e.ActivityId))
            .Select(e => e.SequenceNumber)
            .ToList();

        startedSeqs.Should().HaveCount(branchIds.Length,
            because: "every branch must publish a TransitionStartedEvent");
        completedSeqs.Should().HaveCount(branchIds.Length,
            because: "every branch must publish a TransitionCompletedEvent");

        // The interleaving invariant: every branch had started before any branch finished.
        // max(Started seqs) < min(Completed seqs)
        var lastStarted  = startedSeqs.Max();
        var firstCompleted = completedSeqs.Min();

        lastStarted.Should().BeLessThan(firstCompleted,
            because: "all branches must be in-flight simultaneously — " +
                     $"last Started seq ({lastStarted}) must precede first Completed seq ({firstCompleted})");
    }
}

/// <summary>
/// Captures the incoming token data dictionary for inspection in tests.
/// </summary>
file class CapturingActivity : Activity
{
    private readonly Dictionary<string, object> _captured;

    public CapturingActivity(string id, Dictionary<string, object> captured)
    {
        Id = id;
        _captured = captured;
    }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        foreach (var kvp in incomingToken.Data)
            _captured[kvp.Key] = kvp.Value;
        return Task.FromResult(CopyData(incomingToken));
    }
}
