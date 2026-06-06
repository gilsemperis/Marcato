using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Marcato.PetriNet;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

/// <summary>
/// Per-step timeout cancels and fails the step; an uncooperative activity can't wedge the step; and
/// host/instance cancellation stops the run rather than routing through recovery.
/// </summary>
public class CancellationTimeoutTests
{
    // Honors cancellation — forwards the token to its async wait.
    private sealed class DelayActivity : Activity
    {
        private readonly TimeSpan _delay;
        public DelayActivity(string id, TimeSpan delay) { Id = id; _delay = delay; }
        public override async Task<TokenData> Execute(IActivityContext ctx, IToken token)
        {
            await Task.Delay(_delay, ctx.CancellationToken);
            return CopyData(token);
        }
    }

    // Ignores cancellation entirely (uncooperative blocking-ish work).
    private sealed class StubbornDelayActivity : Activity
    {
        private readonly TimeSpan _delay;
        public StubbornDelayActivity(string id, TimeSpan delay) { Id = id; _delay = delay; }
        public override async Task<TokenData> Execute(IActivityContext ctx, IToken token)
        {
            await Task.Delay(_delay);   // never observes ctx.CancellationToken
            return CopyData(token);
        }
    }

    private static (WorkflowEngine Engine, InMemoryWorkflowEventLog Log) NewEngine()
    {
        var log = new InMemoryWorkflowEventLog();
        return (new WorkflowEngine(eventLog: log), log);
    }

    [Fact]
    public async Task PerStepTimeout_FailsTheStep_WithTimeoutError()
    {
        var net = new ActivityWorkflowBuilder("timeout")
            .Activity(new DelayActivity("slow", TimeSpan.FromSeconds(5)), TimeSpan.FromMilliseconds(100))
            .Build();
        var (engine, log) = NewEngine();
        var instance = engine.CreateInstance(net, "to-1");

        await engine.ExecuteToCompletion(instance);

        instance.Status.Should().NotBe(WorkflowInstanceStatus.Completed);
        (await log.ReadInstanceAsync("to-1")).OfType<TransitionFailedEvent>()
            .Should().Contain(e => e.ErrorType == nameof(TimeoutException));
    }

    [Fact]
    public async Task UncooperativeActivity_DoesNotWedgeTheStep()
    {
        var net = new ActivityWorkflowBuilder("nowedge")
            .Activity(new StubbornDelayActivity("stuck", TimeSpan.FromSeconds(30)), TimeSpan.FromMilliseconds(150))
            .Build();
        var (engine, _) = NewEngine();
        var instance = engine.CreateInstance(net, "nw-1");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await engine.ExecuteToCompletion(instance);
        sw.Stop();

        // The engine stopped waiting at the timeout instead of blocking for the 30s activity.
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        instance.Status.Should().NotBe(WorkflowInstanceStatus.Completed);
    }

    [Fact]
    public async Task HostCancellation_StopsExecution()
    {
        var net = new ActivityWorkflowBuilder("cancel")
            .Activity(new DelayActivity("a", TimeSpan.FromMilliseconds(50)))
            .Build();
        var (engine, _) = NewEngine();
        var instance = engine.CreateInstance(net, "cx-1");

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => engine.ExecuteToCompletion(instance, 1000, cts.Token));
    }

    [Fact]
    public async Task NoTimeout_RunsToCompletion()
    {
        var net = new ActivityWorkflowBuilder("ok")
            .Activity(new DelayActivity("quick", TimeSpan.FromMilliseconds(10)))
            .Build();
        var (engine, _) = NewEngine();
        var instance = engine.CreateInstance(net, "ok-1");

        await engine.ExecuteToCompletion(instance);

        instance.Status.Should().Be(WorkflowInstanceStatus.Completed);
    }
}
