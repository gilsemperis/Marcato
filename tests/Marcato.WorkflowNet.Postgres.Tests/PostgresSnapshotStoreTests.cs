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
