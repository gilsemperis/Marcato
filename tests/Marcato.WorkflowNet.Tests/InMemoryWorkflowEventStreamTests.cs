using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

/// <summary>
/// Subscription tests for <see cref="InMemoryWorkflowEventLog"/>'s <see cref="IWorkflowEventStream"/>
/// implementation. Validates the catch-up / tail seam, tail-only mode, and clean cancellation.
/// </summary>
public class InMemoryWorkflowEventStreamTests
{
    [Fact]
    public async Task Subscribe_TailOnly_YieldsEventsAppendedAfterSubscribe()
    {
        var log = new InMemoryWorkflowEventLog();

        // Pre-existing events that should NOT be yielded (tail-only).
        await log.AppendAsync(MakeEvent("pre-1"));
        await log.AppendAsync(MakeEvent("pre-2"));

        using var cts = new CancellationTokenSource();
        var received = new List<string>();
        var consumer = Task.Run(async () =>
        {
            await foreach (var evt in log.SubscribeAsync(cancellationToken: cts.Token))
            {
                received.Add(evt.WorkflowInstanceId);
                if (received.Count == 2) cts.Cancel();
            }
        });

        // Give the subscriber a moment to attach.
        await Task.Delay(50);
        await log.AppendAsync(MakeEvent("post-1"));
        await log.AppendAsync(MakeEvent("post-2"));

        await SafelyAwait(consumer);
        received.Should().BeEquivalentTo(new[] { "post-1", "post-2" });
    }

    [Fact]
    public async Task Subscribe_WithFromZero_YieldsAllEventsFromBeginning_PlusNewOnes()
    {
        var log = new InMemoryWorkflowEventLog();

        await log.AppendAsync(MakeEvent("pre-1"));
        await log.AppendAsync(MakeEvent("pre-2"));

        using var cts = new CancellationTokenSource();
        var received = new List<string>();
        var consumer = Task.Run(async () =>
        {
            await foreach (var evt in log.SubscribeAsync(from: 0, cancellationToken: cts.Token))
            {
                received.Add(evt.WorkflowInstanceId);
                if (received.Count == 4) cts.Cancel();
            }
        });

        await Task.Delay(50);
        await log.AppendAsync(MakeEvent("post-1"));
        await log.AppendAsync(MakeEvent("post-2"));

        await SafelyAwait(consumer);
        received.Should().Equal("pre-1", "pre-2", "post-1", "post-2");
    }

    [Fact]
    public async Task Cancellation_CompletesSubscriberCleanly()
    {
        var log = new InMemoryWorkflowEventLog();
        using var cts = new CancellationTokenSource();

        var consumer = Task.Run(async () =>
        {
            var count = 0;
            await foreach (var _ in log.SubscribeAsync(cancellationToken: cts.Token))
                count++;
            return count;
        });

        cts.CancelAfter(50);
        await SafelyAwait(consumer);
        // No assertion on count — just that the loop exits without hanging or throwing.
    }

    [Fact]
    public async Task MultipleSubscribers_EachReceiveEveryEvent()
    {
        var log = new InMemoryWorkflowEventLog();
        using var cts = new CancellationTokenSource();

        var a = new List<string>();
        var b = new List<string>();

        var subA = Task.Run(async () =>
        {
            await foreach (var evt in log.SubscribeAsync(cancellationToken: cts.Token))
            {
                a.Add(evt.WorkflowInstanceId);
                if (a.Count == 3) break;
            }
        });
        var subB = Task.Run(async () =>
        {
            await foreach (var evt in log.SubscribeAsync(cancellationToken: cts.Token))
            {
                b.Add(evt.WorkflowInstanceId);
                if (b.Count == 3) break;
            }
        });

        await Task.Delay(50);
        await log.AppendAsync(MakeEvent("x"));
        await log.AppendAsync(MakeEvent("y"));
        await log.AppendAsync(MakeEvent("z"));

        await Task.WhenAll(subA, subB).WaitAsync(TimeSpan.FromSeconds(2));
        a.Should().Equal("x", "y", "z");
        b.Should().Equal("x", "y", "z");
    }

    private static WorkflowStartedEvent MakeEvent(string id) => new()
    {
        WorkflowInstanceId = id,
        WorkflowName = "demo",
        InitialData = new Dictionary<string, object>()
    };

    // The await-foreach loop ends via cancellation, which surfaces as TaskCanceledException
    // out of the consumer task — that's the expected shutdown path, not a test failure.
    private static async Task SafelyAwait(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (OperationCanceledException) { }
    }
}
