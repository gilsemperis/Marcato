using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Marcato.PetriNet;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

/// <summary>
/// Control-plane Suspend and Cancel (see docs/CancellationDesign.md): Cancel drains to a step
/// boundary then compensates the whole case and ends <c>Cancelled</c>; Suspend checkpoints a
/// resumable instance; both are distinct from the host CancellationToken (which stays an interrupt).
/// </summary>
public class CancellationControlTests
{
    // Thread-safe ordered log of exec/comp events (fork branches run concurrently).
    private sealed class Tracker
    {
        private readonly List<string> _log = new();
        private readonly object _gate = new();
        public void Add(string s) { lock (_gate) _log.Add(s); }
        public IReadOnlyList<string> Entries { get { lock (_gate) return _log.ToList(); } }
        public bool Has(string s) { lock (_gate) return _log.Contains(s); }
    }

    // Records exec:{id} on Execute and comp:{id} on Compensate.
    private sealed class TrackedActivity : Activity
    {
        private readonly Tracker _t;
        public TrackedActivity(string id, Tracker t) { Id = id; _t = t; }
        public override Task<TokenData> Execute(IActivityContext ctx, IToken token)
        {
            _t.Add($"exec:{Id}");
            return Task.FromResult(CopyData(token));
        }
        public override Task Compensate(IActivityContext ctx, IToken own, WorkflowError cause)
        {
            _t.Add($"comp:{Id}");
            return Task.CompletedTask;
        }
    }

    // Runs a one-shot hook during Execute (to raise a control signal mid-run), then records + compensates.
    private sealed class HookActivity : Activity
    {
        private readonly Tracker _t;
        private readonly Action _hook;
        private bool _fired;
        public HookActivity(string id, Tracker t, Action hook) { Id = id; _t = t; _hook = hook; }
        public override Task<TokenData> Execute(IActivityContext ctx, IToken token)
        {
            if (!_fired) { _fired = true; _hook(); }
            _t.Add($"exec:{Id}");
            return Task.FromResult(CopyData(token));
        }
        public override Task Compensate(IActivityContext ctx, IToken own, WorkflowError cause)
        {
            _t.Add($"comp:{Id}");
            return Task.CompletedTask;
        }
    }

    // Compensator throws — drives the CompensationFailed path.
    private sealed class ThrowingCompActivity : Activity
    {
        public ThrowingCompActivity(string id) { Id = id; }
        public override Task<TokenData> Execute(IActivityContext ctx, IToken token)
            => Task.FromResult(CopyData(token));
        public override Task Compensate(IActivityContext ctx, IToken own, WorkflowError cause)
            => throw new InvalidOperationException("compensator boom");
    }

    private static (WorkflowEngine Engine, InMemoryWorkflowEventLog Log) NewEngine()
    {
        var log = new InMemoryWorkflowEventLog();
        return (new WorkflowEngine(eventLog: log), log);
    }

    [Fact]
    public async Task Cancel_AfterPartialRun_CompensatesCompleted_InReverse_AndEndsCancelled()
    {
        var t = new Tracker();
        var net = new ActivityWorkflowBuilder("cancel-linear")
            .Activity(new TrackedActivity("A", t))
            .Activity(new TrackedActivity("B", t))
            .Activity(new TrackedActivity("C", t))
            .Build();
        var (engine, log) = NewEngine();
        var inst = engine.CreateInstance(net, "cl-1");

        // Linear net: one transition per step. Fire A and B, leave C pending.
        await engine.StepInstance(inst);
        await engine.StepInstance(inst);
        t.Has("exec:A").Should().BeTrue();
        t.Has("exec:B").Should().BeTrue();
        t.Has("exec:C").Should().BeFalse();

        await engine.CancelAsync(inst, "operator stop");

        inst.Status.Should().Be(WorkflowInstanceStatus.Cancelled);
        // Compensation is newest-first; C never ran so it is not compensated.
        t.Entries.Should().ContainInOrder("exec:A", "exec:B", "comp:B", "comp:A");
        t.Has("exec:C").Should().BeFalse();

        var events = await log.ReadInstanceAsync("cl-1");
        events.OfType<WorkflowCancellationRequestedEvent>().Should().ContainSingle();
        events.OfType<WorkflowCancelledEvent>().Should().ContainSingle(e => e.Compensated);
    }

    [Fact]
    public async Task Cancel_WithCompensateFalse_SkipsCompensation_ButStillCancelled()
    {
        var t = new Tracker();
        var net = new ActivityWorkflowBuilder("cancel-nocomp")
            .Activity(new TrackedActivity("A", t))
            .Activity(new TrackedActivity("B", t))
            .Build();
        var (engine, log) = NewEngine();
        var inst = engine.CreateInstance(net, "cn-1");

        await engine.StepInstance(inst);   // A done

        await engine.CancelAsync(inst, "hard kill", compensate: false);

        inst.Status.Should().Be(WorkflowInstanceStatus.Cancelled);
        t.Has("comp:A").Should().BeFalse();
        (await log.ReadInstanceAsync("cn-1")).OfType<WorkflowCancelledEvent>()
            .Should().ContainSingle(e => !e.Compensated);
    }

    [Fact]
    public async Task Cancel_DuringAndSplit_DrainsBothBranches_ThenCompensatesThem()
    {
        // The headline scenario: two branches in flight after an AND-split, cancellation raised from
        // inside one of them. The maximal step drains (both branches complete via WhenAll), then the
        // boundary honours the cancel and compensates both completed branches.
        var t = new Tracker();
        var (engine, log) = NewEngine();
        WorkflowInstance? inst = null;

        var net = new ActivityWorkflowBuilder("cancel-fork")
            .Fork(f => f
                .Branch(b => b.Activity(new TrackedActivity("A", t)))
                .Branch(b => b.Activity(new HookActivity("B", t,
                    () => engine.RequestCancellation(inst!, "stop in branch")))))
            .Activity(new TrackedActivity("J", t))   // join step — must never run
            .Build();

        inst = engine.CreateInstance(net, "cf-1");
        await engine.ExecuteToCompletion(inst);

        inst.Status.Should().Be(WorkflowInstanceStatus.Cancelled);
        // Both branches drained (executed) and were both compensated; the join never ran.
        t.Has("exec:A").Should().BeTrue();
        t.Has("exec:B").Should().BeTrue();
        t.Has("comp:A").Should().BeTrue();
        t.Has("comp:B").Should().BeTrue();
        t.Has("exec:J").Should().BeFalse();

        (await log.ReadInstanceAsync("cf-1")).OfType<WorkflowCancelledEvent>()
            .Should().ContainSingle(e => e.Compensated);
    }

    [Fact]
    public async Task RequestCancellation_DuringRun_DrainsCurrentStep_DownstreamNeverRuns()
    {
        var t = new Tracker();
        var (engine, _) = NewEngine();
        WorkflowInstance? inst = null;

        var net = new ActivityWorkflowBuilder("cancel-drain")
            .Activity(new TrackedActivity("A", t))
            .Activity(new HookActivity("H", t, () => engine.RequestCancellation(inst!, "stop")))
            .Activity(new TrackedActivity("B", t))   // downstream — must never run
            .Build();

        inst = engine.CreateInstance(net, "cd-1");
        await engine.ExecuteToCompletion(inst);

        inst.Status.Should().Be(WorkflowInstanceStatus.Cancelled);
        // H drained (completed) before the cancel took effect; B was never scheduled.
        t.Entries.Should().ContainInOrder("exec:A", "exec:H", "comp:H", "comp:A");
        t.Has("exec:B").Should().BeFalse();
    }

    [Fact]
    public async Task Cancel_OnCompletedInstance_IsNoOp()
    {
        var t = new Tracker();
        var net = new ActivityWorkflowBuilder("cancel-done")
            .Activity(new TrackedActivity("A", t))
            .Build();
        var (engine, log) = NewEngine();
        var inst = engine.CreateInstance(net, "cdone-1");

        await engine.ExecuteToCompletion(inst);
        inst.Status.Should().Be(WorkflowInstanceStatus.Completed);

        await engine.CancelAsync(inst, "too late");

        inst.Status.Should().Be(WorkflowInstanceStatus.Completed);   // unchanged
        (await log.ReadInstanceAsync("cdone-1")).OfType<WorkflowCancelledEvent>()
            .Should().BeEmpty();
    }

    [Fact]
    public async Task Cancel_WhenCompensatorThrows_EndsCompensationFailed()
    {
        var t = new Tracker();
        var net = new ActivityWorkflowBuilder("cancel-compfail")
            .Activity(new TrackedActivity("A", t))
            .Activity(new ThrowingCompActivity("X"))
            .Build();
        var (engine, _) = NewEngine();
        var inst = engine.CreateInstance(net, "ccf-1");

        await engine.StepInstance(inst);   // A done
        await engine.StepInstance(inst);   // X done

        await engine.CancelAsync(inst);

        inst.Status.Should().Be(WorkflowInstanceStatus.CompensationFailed);
        inst.Error.Should().BeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task Suspend_CheckpointsResumable_ThenResumesToCompletion()
    {
        var t = new Tracker();
        var (engine, log) = NewEngine();   // need a snapshot store for suspend/resume
        var snapshots = new InMemorySnapshotStore();
        engine = new WorkflowEngine(eventLog: log, snapshotStore: snapshots);
        WorkflowInstance? inst = null;

        var net = new ActivityWorkflowBuilder("suspend-resume")
            .Activity(new TrackedActivity("A", t))
            .Activity(new HookActivity("H", t, () => engine.RequestSuspend(inst!)))
            .Activity(new TrackedActivity("B", t))
            .Build();

        inst = engine.CreateInstance(net, "sr-1");
        await engine.ExecuteToCompletion(inst);

        // Suspended at the boundary after H; B not yet run; a snapshot exists.
        inst.Status.Should().Be(WorkflowInstanceStatus.Suspended);
        t.Has("exec:H").Should().BeTrue();
        t.Has("exec:B").Should().BeFalse();
        var snap = await snapshots.LoadLatestAsync("sr-1");
        snap.Should().NotBeNull();

        // Resume from the durable checkpoint: B runs exactly once, instance completes.
        var resumed = engine.RestartFromSnapshot(net, snap!);
        await engine.ExecuteToCompletion(resumed);

        resumed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        t.Has("exec:B").Should().BeTrue();
        t.Entries.Count(e => e == "exec:A").Should().Be(1);   // not re-run on resume
        t.Entries.Count(e => e == "exec:H").Should().Be(1);
        t.Entries.Count(e => e == "exec:B").Should().Be(1);
    }
}
