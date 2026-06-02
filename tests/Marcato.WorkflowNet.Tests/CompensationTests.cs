using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Marcato.PetriNet;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

// Records the order in which it Executes and Compensates into shared lists, and (optionally)
// captures the ownOutput token and the WorkflowError cause it was compensated with.
file class RecordingActivity : Activity
{
    private readonly List<string> _executed;
    private readonly List<string> _compensated;
    private readonly Dictionary<string, object>? _capturedOwnOutput;

    public WorkflowError? CapturedCause { get; private set; }

    public RecordingActivity(
        string id,
        List<string> executed,
        List<string> compensated,
        Dictionary<string, object>? capturedOwnOutput = null)
    {
        Id = id;
        _executed = executed;
        _compensated = compensated;
        _capturedOwnOutput = capturedOwnOutput;
    }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
    {
        lock (_executed) _executed.Add(Id);
        var data = CopyData(incomingToken);
        data.SetValue($"{Id}_done", true);
        return Task.FromResult(data);
    }

    public override Task Compensate(IActivityContext context, IToken ownOutput, WorkflowError cause)
    {
        lock (_compensated) _compensated.Add(Id);
        CapturedCause = cause;
        if (_capturedOwnOutput != null)
            foreach (var kvp in ownOutput.Data)
                lock (_capturedOwnOutput) _capturedOwnOutput[kvp.Key] = kvp.Value;
        return Task.CompletedTask;
    }
}

// Throws unconditionally from Execute — the failure that triggers a total abort.
file class BoomActivity : Activity
{
    public BoomActivity(string id = "boom") { Id = id; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
        => throw new InvalidOperationException("boom");
}

// Succeeds, but its compensator throws — used to drive the CompensationFailed path.
file class BadCompensatorActivity : Activity
{
    private readonly List<string> _compensated;
    public BadCompensatorActivity(string id, List<string> compensated) { Id = id; _compensated = compensated; }

    public override Task<TokenData> Execute(IActivityContext context, IToken incomingToken)
        => Task.FromResult(CopyData(incomingToken));

    public override Task Compensate(IActivityContext context, IToken ownOutput, WorkflowError cause)
    {
        lock (_compensated) _compensated.Add(Id);
        throw new InvalidOperationException("compensator boom");
    }
}

public class CompensationTests
{
    private static (WorkflowEngine Engine, InMemoryWorkflowEventLog Store) CreateEngine()
    {
        var store = new InMemoryWorkflowEventLog();
        return (new WorkflowEngine(eventLog: store), store);
    }

    [Fact]
    public async Task TotalAbort_CompensatesCompletedActivities_NewestFirst()
    {
        var executed = new List<string>();
        var compensated = new List<string>();

        var workflow = new ActivityWorkflowBuilder("abort-order")
            .Start()
            .Activity(new RecordingActivity("A", executed, compensated))
            .Activity(new RecordingActivity("B", executed, compensated))
            .Activity(new BoomActivity())
            .Activity(new RecordingActivity("C", executed, compensated))
            .End()
            .Build();

        var (engine, _) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "abort-order-1");
        var done = await engine.ExecuteToCompletion(instance);

        done.Status.Should().Be(WorkflowInstanceStatus.Compensated);

        // A and B ran; the failure prevented C.
        executed.Should().Equal("A", "B");
        // Compensation runs in reverse completion order, and only over completed activities —
        // the failed activity (boom) and the never-run C are not compensated.
        compensated.Should().Equal("B", "A");
    }

    [Fact]
    public async Task TotalAbort_WithNoCompensators_EndsFailed()
    {
        // No completed activity defines a compensator, so nothing can be rolled back. The engine
        // must not claim Compensated — the failure stands and the instance ends Failed.
        var workflow = new ActivityWorkflowBuilder("abort-noop")
            .Start()
            .Activity(new LogActivity("step-1"))
            .Activity(new BoomActivity())
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "abort-noop-1");
        var done = await engine.ExecuteToCompletion(instance);

        done.Status.Should().Be(WorkflowInstanceStatus.Failed);

        var events = await store.ReadInstanceAsync("abort-noop-1");
        events.Should().NotContain(e => e is CompensationStartedEvent);
        events.Should().ContainSingle(e => e is WorkflowFailedEvent);
    }

    [Fact]
    public async Task TotalAbort_WithSomeCompensators_OnlyCompensatesActivitiesThatHaveOne()
    {
        // A mix: "A" has a compensator, the LogActivity does not. Because at least one completed
        // activity is compensable, the workflow takes the compensation path and ends Compensated,
        // but only "A" is actually compensated.
        var executed = new List<string>();
        var compensated = new List<string>();

        var workflow = new ActivityWorkflowBuilder("abort-mixed")
            .Start()
            .Activity(new RecordingActivity("A", executed, compensated))
            .Activity(new LogActivity("plain"))
            .Activity(new BoomActivity())
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "abort-mixed-1");
        var done = await engine.ExecuteToCompletion(instance);

        done.Status.Should().Be(WorkflowInstanceStatus.Compensated);
        compensated.Should().Equal("A");

        var events = await store.ReadInstanceAsync("abort-mixed-1");
        events.OfType<CompensatedEvent>().Should().ContainSingle(e => e.ActivityId == "A");
        events.OfType<CompensatedEvent>().Should().NotContain(e => e.ActivityId == "plain");
    }

    [Fact]
    public async Task TotalAbort_CompensatorReceivesOwnOutputData()
    {
        var executed = new List<string>();
        var compensated = new List<string>();
        var ownOutput = new Dictionary<string, object>();

        var workflow = new ActivityWorkflowBuilder("abort-output")
            .Start()
            .Activity(new RecordingActivity("only", executed, compensated, ownOutput))
            .Activity(new BoomActivity())
            .End()
            .Build();

        var (engine, _) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "abort-output-1");
        await engine.ExecuteToCompletion(instance);

        // The compensator was handed exactly the data its own Execute produced.
        ownOutput.Should().ContainKey("only_done");
        ownOutput["only_done"].Should().Be(true);
    }

    [Fact]
    public async Task TotalAbort_PassesWorkflowError_DescribingTheFailure()
    {
        var executed = new List<string>();
        var compensated = new List<string>();
        var recorder = new RecordingActivity("A", executed, compensated);

        var workflow = new ActivityWorkflowBuilder("abort-cause")
            .Start()
            .Activity(recorder)
            .Activity(new BoomActivity("kaboom"))
            .End()
            .Build();

        var (engine, _) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "abort-cause-1");
        await engine.ExecuteToCompletion(instance);

        recorder.CapturedCause.Should().NotBeNull();
        recorder.CapturedCause!.FailedActivityId.Should().Be("kaboom");
        // file-scoped test types get a compiler-mangled GetType().Name, so match the suffix.
        recorder.CapturedCause.FailedActivityType.Should().EndWith("BoomActivity");
        recorder.CapturedCause.Exception.Should().BeOfType<InvalidOperationException>();
        recorder.CapturedCause.Exception.Message.Should().Be("boom");
    }

    [Fact]
    public async Task CompensatorThatThrows_HaltsAbort_AndMarksCompensationFailed()
    {
        var executed = new List<string>();
        var compensated = new List<string>();

        // Completion order: A then B. Reverse compensation hits B (bad) first; it throws,
        // so the abort halts before A is compensated.
        var workflow = new ActivityWorkflowBuilder("comp-fail")
            .Start()
            .Activity(new RecordingActivity("A", executed, compensated))
            .Activity(new BadCompensatorActivity("B", compensated))
            .Activity(new BoomActivity())
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "comp-fail-1");
        var done = await engine.ExecuteToCompletion(instance);

        done.Status.Should().Be(WorkflowInstanceStatus.CompensationFailed);
        done.Error.Should().NotBeNull();
        done.Error!.Message.Should().Be("compensator boom");

        compensated.Should().Equal("B"); // halted before reaching A

        var events = await store.ReadInstanceAsync("comp-fail-1");
        events.Should().ContainSingle(e => e is CompensationFailedEvent);
        events.OfType<CompensatedEvent>().Should().NotContain(e => e.ActivityId == "A");
    }

    [Fact]
    public async Task TotalAbort_AcrossFork_CompensatesEveryCompletedBranch()
    {
        var executed = new List<string>();
        var compensated = new List<string>();

        // Both branches complete and join; the post-join activity then fails, so the
        // whole net (both branch activities + the join) unwinds.
        var workflow = new ActivityWorkflowBuilder("abort-fork")
            .Start()
            .Fork(fork => fork
                .Branch(b => b.Activity(new RecordingActivity("left", executed, compensated)))
                .Branch(b => b.Activity(new RecordingActivity("right", executed, compensated)))
            )
            .Activity(new BoomActivity())
            .End()
            .Build();

        var (engine, _) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "abort-fork-1");
        var done = await engine.ExecuteToCompletion(instance);

        done.Status.Should().Be(WorkflowInstanceStatus.Compensated);
        // Concurrent siblings unwind in completion-dependent order, so assert membership only.
        compensated.Should().Contain("left");
        compensated.Should().Contain("right");
    }

    [Fact]
    public async Task Snapshot_RecordsRealEventSequenceNumber()
    {
        // Regression for the wiring fix: snapshots used to record EventSequenceNumber = 0.
        var workflow = new ActivityWorkflowBuilder("seq-test")
            .Start()
            .Activity(new LogActivity("s1"))
            .Activity(new LogActivity("s2"))
            .End()
            .Build();

        var (engine, store) = CreateEngine();
        var instance = engine.CreateInstance(workflow, "seq-001");
        await engine.ExecuteToCompletion(instance);

        var events = await store.ReadInstanceAsync("seq-001");
        var maxSeq = events.Max(e => e.SequenceNumber);

        instance.LastEventSequence.Should().Be(maxSeq).And.BeGreaterThan(0);

        var snapshot = engine.CaptureSnapshot(instance);
        snapshot.EventSequenceNumber.Should().Be(maxSeq);
    }
}
