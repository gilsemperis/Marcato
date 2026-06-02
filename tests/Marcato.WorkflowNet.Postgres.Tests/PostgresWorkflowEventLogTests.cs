using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Marcato.WorkflowNet.Postgres;
using Xunit;

namespace Marcato.WorkflowNet.Postgres.Tests;

/// <summary>
/// Round-trip tests for <see cref="PostgresWorkflowEventLog"/>. Each test isolates itself with
/// a unique instance id, so they're parallel-safe inside the shared container.
/// </summary>
[Collection("Postgres")]
public sealed class PostgresWorkflowEventLogTests
{
    private readonly PostgresFixture _fx;
    public PostgresWorkflowEventLogTests(PostgresFixture fx) => _fx = fx;

    private static string NewInstanceId([System.Runtime.CompilerServices.CallerMemberName] string caller = "")
        => $"{caller}-{Guid.NewGuid():N}";

    [Fact]
    public async Task Append_AssignsMonotonicSequence_PerInstance()
    {
        var store = new PostgresWorkflowEventLog(_fx.Options);
        var id = NewInstanceId();

        var s1 = await store.AppendAsync(NewStarted(id));
        var s2 = await store.AppendAsync(NewTransitionStarted(id, "t1"));
        var s3 = await store.AppendAsync(NewTransitionStarted(id, "t2"));

        s1.Should().Be(1);
        s2.Should().Be(2);
        s3.Should().Be(3);
    }

    [Fact]
    public async Task Load_ReturnsEventsInAppendOrder_AsConcreteSubtypes()
    {
        var store = new PostgresWorkflowEventLog(_fx.Options);
        var id = NewInstanceId();

        await store.AppendAsync(NewStarted(id));
        await store.AppendAsync(NewTransitionStarted(id, "validate"));
        await store.AppendAsync(NewCompleted(id));

        var loaded = await store.ReadInstanceAsync(id);

        loaded.Should().HaveCount(3);
        loaded[0].Should().BeOfType<WorkflowStartedEvent>();
        loaded[1].Should().BeOfType<TransitionStartedEvent>();
        loaded[2].Should().BeOfType<WorkflowCompletedEvent>();

        loaded[0].SequenceNumber.Should().Be(1);
        loaded[1].SequenceNumber.Should().Be(2);
        loaded[2].SequenceNumber.Should().Be(3);
    }

    [Fact]
    public async Task Load_AfterSequenceNumber_SkipsEarlierEvents()
    {
        var store = new PostgresWorkflowEventLog(_fx.Options);
        var id = NewInstanceId();

        await store.AppendAsync(NewStarted(id));
        await store.AppendAsync(NewTransitionStarted(id, "a"));
        await store.AppendAsync(NewTransitionStarted(id, "b"));

        var tail = await store.ReadInstanceAsync(id, afterSequenceNumber: 2);

        tail.Should().HaveCount(1);
        tail[0].SequenceNumber.Should().Be(3);
        ((TransitionStartedEvent)tail[0]).ActivityId.Should().Be("b");
    }

    [Fact]
    public async Task ConcurrentAppends_ToSameInstance_ProduceContiguousSequences()
    {
        var store = new PostgresWorkflowEventLog(_fx.Options);
        var id = NewInstanceId();

        // Fire 20 appends in parallel; advisory lock should serialize them per instance.
        var tasks = new List<Task<long>>();
        for (int i = 0; i < 20; i++)
            tasks.Add(store.AppendAsync(NewTransitionStarted(id, $"t{i}")));

        var seqs = await Task.WhenAll(tasks);

        seqs.OrderBy(s => s).Should().Equal(Enumerable.Range(1, 20).Select(i => (long)i));
    }

    [Fact]
    public async Task TokenDataValues_RoundTrip_AsOriginalPrimitiveTypes()
    {
        // ObjectValueConverter has to give activities back int/decimal/bool/string — not JsonElement —
        // otherwise the existing cast pattern in activities breaks.
        var store = new PostgresWorkflowEventLog(_fx.Options);
        var id = NewInstanceId();

        var evt = new TransitionCompletedEvent
        {
            WorkflowInstanceId = id,
            WorkflowName = "demo",
            TransitionId = "t",
            ActivityId = "a",
            ActivityType = "T",
            OutputData = new Dictionary<string, object>
            {
                ["quantity"] = 3,
                ["amount"] = 299.00m,
                ["isValid"] = true,
                ["customer"] = "alice"
            }
        };

        await store.AppendAsync(evt);
        var loaded = (TransitionCompletedEvent)(await store.ReadInstanceAsync(id))[0];

        loaded.OutputData["quantity"].Should().BeOfType<int>().And.Be(3);
        loaded.OutputData["amount"].Should().BeOfType<decimal>().And.Be(299.00m);
        loaded.OutputData["isValid"].Should().BeOfType<bool>().And.Be(true);
        loaded.OutputData["customer"].Should().BeOfType<string>().And.Be("alice");
    }

    // --- helpers ---------------------------------------------------------------

    private static WorkflowStartedEvent NewStarted(string id) => new()
    {
        WorkflowInstanceId = id, WorkflowName = "demo",
        InitialData = new Dictionary<string, object>()
    };

    private static TransitionStartedEvent NewTransitionStarted(string id, string activityId) => new()
    {
        WorkflowInstanceId = id, WorkflowName = "demo",
        TransitionId = activityId, ActivityId = activityId, ActivityType = "T",
        InputData = new Dictionary<string, object>()
    };

    private static WorkflowCompletedEvent NewCompleted(string id) => new()
    {
        WorkflowInstanceId = id, WorkflowName = "demo",
        TotalDuration = TimeSpan.FromMilliseconds(50)
    };
}
