using System;
using System.Collections.Generic;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

/// <summary>
/// Verifies the polymorphic JSON contract on <see cref="WorkflowEvent"/>: derived events serialize
/// with a "$kind" discriminator, and deserializing against the base type reconstructs the concrete
/// subtype with its fields intact. This is the foundation durable event stores
/// (Postgres, eventually Kafka) build on — one column / one topic, many event shapes.
/// </summary>
public class WorkflowEventJsonTests
{
    [Fact]
    public void TransitionStartedEvent_RoundTrips_AsBaseWorkflowEvent()
    {
        var original = new TransitionStartedEvent
        {
            WorkflowInstanceId = "inst-1",
            WorkflowName = "demo",
            SequenceNumber = 7,
            TransitionId = "t1",
            ActivityId = "validate",
            ActivityType = "ValidateOrderActivity",
            InputData = new Dictionary<string, object> { ["orderId"] = "ORD-1" }
        };

        var json = JsonSerializer.Serialize<WorkflowEvent>(original);
        json.Should().Contain("\"$kind\":\"transition-started\"");

        var loaded = JsonSerializer.Deserialize<WorkflowEvent>(json);
        loaded.Should().BeOfType<TransitionStartedEvent>();

        var typed = (TransitionStartedEvent)loaded!;
        typed.WorkflowInstanceId.Should().Be("inst-1");
        typed.SequenceNumber.Should().Be(7);
        typed.TransitionId.Should().Be("t1");
        typed.ActivityId.Should().Be("validate");
    }

    [Fact]
    public void WaitTimedOutEvent_RoundTrips_WithDateTimeOffsetField()
    {
        var due = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var original = new WaitTimedOutEvent
        {
            WorkflowInstanceId = "inst-2",
            WorkflowName = "demo",
            TransitionId = "timeout-1",
            DueUtc = due
        };

        var json = JsonSerializer.Serialize<WorkflowEvent>(original);
        var loaded = JsonSerializer.Deserialize<WorkflowEvent>(json) as WaitTimedOutEvent;

        loaded.Should().NotBeNull();
        loaded!.TransitionId.Should().Be("timeout-1");
        loaded.DueUtc.Should().Be(due);
    }

    [Fact]
    public void HeterogeneousEvents_RoundTrip_ThroughBaseTypeArray()
    {
        // Mirrors what a Postgres store does on load: pulls a list of rows for an instance,
        // deserializes each as WorkflowEvent, and yields a concrete-typed sequence.
        WorkflowEvent[] events =
        {
            new WorkflowStartedEvent
            {
                WorkflowInstanceId = "i", WorkflowName = "w",
                InitialData = new Dictionary<string, object>()
            },
            new RecoveryPointEnteredEvent
            {
                WorkflowInstanceId = "i", WorkflowName = "w",
                ScopeId = "charge-scope", EntrySequence = 4
            },
            new WorkflowCompletedEvent
            {
                WorkflowInstanceId = "i", WorkflowName = "w",
                TotalDuration = TimeSpan.FromSeconds(3)
            }
        };

        var serialized = events.Select(e => JsonSerializer.Serialize<WorkflowEvent>(e)).ToArray();
        var loaded = serialized.Select(j => JsonSerializer.Deserialize<WorkflowEvent>(j)!).ToArray();

        loaded[0].Should().BeOfType<WorkflowStartedEvent>();
        loaded[1].Should().BeOfType<RecoveryPointEnteredEvent>();
        loaded[2].Should().BeOfType<WorkflowCompletedEvent>();

        ((RecoveryPointEnteredEvent)loaded[1]).ScopeId.Should().Be("charge-scope");
        ((RecoveryPointEnteredEvent)loaded[1]).EntrySequence.Should().Be(4);
    }
}
