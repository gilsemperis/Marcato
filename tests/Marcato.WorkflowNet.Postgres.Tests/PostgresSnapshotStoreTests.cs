using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Marcato.WorkflowNet.Postgres;
using Xunit;

namespace Marcato.WorkflowNet.Postgres.Tests;

/// <summary>
/// Round-trip tests for <see cref="PostgresSnapshotStore"/>: saves upsert, the latest snapshot
/// per instance is returned, and the marking + variables survive the JSON trip with primitive
/// identity intact.
/// </summary>
[Collection("Postgres")]
public sealed class PostgresSnapshotStoreTests
{
    private readonly PostgresFixture _fx;
    public PostgresSnapshotStoreTests(PostgresFixture fx) => _fx = fx;

    private static string NewInstanceId([System.Runtime.CompilerServices.CallerMemberName] string caller = "")
        => $"{caller}-{Guid.NewGuid():N}";

    [Fact]
    public async Task Save_Then_LoadLatest_ReturnsSameSnapshot()
    {
        var store = new PostgresSnapshotStore(_fx.Options);
        var id = NewInstanceId();

        var snapshot = MakeSnapshot(id, seq: 7);
        await store.SaveAsync(snapshot);

        var loaded = await store.LoadLatestAsync(id);

        loaded.Should().NotBeNull();
        loaded!.WorkflowInstanceId.Should().Be(id);
        loaded.EventSequenceNumber.Should().Be(7);
        loaded.Marking.Should().HaveCount(1);
        loaded.Marking[0].PlaceId.Should().Be("p-charge");
        loaded.Marking[0].Tokens[0].Data["amount"].Should().BeOfType<decimal>().And.Be(99.95m);
    }

    [Fact]
    public async Task LoadLatest_ReturnsNull_WhenNothingSaved()
    {
        var store = new PostgresSnapshotStore(_fx.Options);
        var loaded = await store.LoadLatestAsync(NewInstanceId());
        loaded.Should().BeNull();
    }

    [Fact]
    public async Task Save_OverwritesPreviousSnapshot_ForSameInstance()
    {
        var store = new PostgresSnapshotStore(_fx.Options);
        var id = NewInstanceId();

        await store.SaveAsync(MakeSnapshot(id, seq: 3));
        await store.SaveAsync(MakeSnapshot(id, seq: 11));

        var loaded = await store.LoadLatestAsync(id);
        loaded!.EventSequenceNumber.Should().Be(11);
    }

    [Fact]
    public async Task ListWaiting_ReturnsOnlyWaitingSnapshots_WithOpenWaitsIntact()
    {
        var store = new PostgresSnapshotStore(_fx.Options);
        var waitingId = NewInstanceId();
        var runningId = NewInstanceId();
        var deadline = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        // A running snapshot (must be excluded) and a waiting one carrying open waits.
        await store.SaveAsync(MakeSnapshot(runningId, seq: 1));
        await store.SaveAsync(MakeSnapshot(waitingId, seq: 2) with
        {
            Status = WorkflowInstanceStatus.Waiting,
            OpenWaits = new[]
            {
                new SnapshotWait { TransitionId = "recv", MessageType = "manager-decision", CorrelationValue = waitingId },
                new SnapshotWait { TransitionId = "timeout", Deadline = deadline }
            }
        });

        var waiting = await store.ListWaitingAsync();

        // Only the waiting instance comes back (other tests' rows may also be waiting, so filter to ours).
        var mine = waiting.Should().ContainSingle(s => s.WorkflowInstanceId == waitingId).Subject;
        waiting.Should().NotContain(s => s.WorkflowInstanceId == runningId);

        mine.Status.Should().Be(WorkflowInstanceStatus.Waiting);
        mine.OpenWaits.Should().HaveCount(2);
        mine.OpenWaits.Should().ContainSingle(w => w.MessageType == "manager-decision")
            .Which.CorrelationValue.Should().Be(waitingId);
        mine.OpenWaits.Should().ContainSingle(w => w.Deadline != null)
            .Which.Deadline.Should().Be(deadline);
    }

    private static WorkflowSnapshot MakeSnapshot(string id, long seq) => new()
    {
        WorkflowInstanceId = id,
        WorkflowName = "demo",
        EventSequenceNumber = seq,
        Status = WorkflowInstanceStatus.Running,
        Variables = new Dictionary<string, object> { ["orderId"] = id },
        Marking = new[]
        {
            new PlaceMarking
            {
                PlaceId = "p-charge",
                Tokens = new[]
                {
                    new TokenSnapshot
                    {
                        Data = new Dictionary<string, object> { ["amount"] = 99.95m, ["count"] = 2 }
                    }
                }
            }
        }
    };
}
