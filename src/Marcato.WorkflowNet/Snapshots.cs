using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Marcato.PetriNet;

namespace Marcato.WorkflowNet;

// ─── Snapshot data model ────────────────────────────────────────────────────

/// <summary>
/// Point-in-time capture of a workflow instance's complete runtime state.
/// Sufficient to reconstruct the active marking without replaying the full event log.
/// On recovery: load the latest snapshot, then replay events with SequenceNumber
/// greater than EventSequenceNumber to bring the instance fully up to date.
/// </summary>
public record WorkflowSnapshot
{
    public required string WorkflowInstanceId { get; init; }
    public required string WorkflowName { get; init; }

    /// <summary>The event store sequence number that this snapshot covers up to.</summary>
    public long EventSequenceNumber { get; init; }

    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public WorkflowInstanceStatus Status { get; init; }
    public required IReadOnlyDictionary<string, object> Variables { get; init; }

    /// <summary>Token distribution across places at snapshot time.</summary>
    public required IReadOnlyList<PlaceMarking> Marking { get; init; }

    /// <summary>
    /// The external-trigger waits this instance is parked on, captured so the correlation and
    /// deadline indexes can be rehydrated on restart without recomputing. Empty unless
    /// <see cref="Status"/> is <see cref="WorkflowInstanceStatus.Waiting"/>. The absolute deadline
    /// is recorded here because it is anchored at park and is <em>not</em> re-derivable from the
    /// marking (a relative <c>Delay</c> would resolve to a different instant at reconstruction time).
    /// </summary>
    public IReadOnlyList<SnapshotWait> OpenWaits { get; init; } = Array.Empty<SnapshotWait>();
}

/// <summary>
/// A single external-trigger wait a parked instance is registered for — the durable record from
/// which the correlation and deadline indexes are rehydrated. Mirrors the registrations the engine
/// makes at park (<see cref="ICorrelationStore"/> and <see cref="IDeadlineStore"/>).
/// </summary>
public record SnapshotWait
{
    /// <summary>The transition the instance is parked on.</summary>
    public required string TransitionId { get; init; }

    /// <summary>Message type awaited, or empty for a pure timed wait.</summary>
    public string MessageType { get; init; } = string.Empty;

    /// <summary>Correlation value awaited, or empty if this wait has no correlated message.</summary>
    public string CorrelationValue { get; init; } = string.Empty;

    /// <summary>Absolute UTC instant this wait times out at, or null if it has no deadline.</summary>
    public DateTimeOffset? Deadline { get; init; }
}

/// <summary>Tokens present in a single place at snapshot time.</summary>
public record PlaceMarking
{
    public required string PlaceId { get; init; }
    public required IReadOnlyList<TokenSnapshot> Tokens { get; init; }
}

/// <summary>Data payload of a single token at snapshot time.</summary>
public record TokenSnapshot
{
    public string? TypeName { get; init; }
    public required IReadOnlyDictionary<string, object> Data { get; init; }
}

// ─── ISnapshotStore ─────────────────────────────────────────────────────────

/// <summary>
/// Persistence layer for workflow snapshots.
///
/// Implementations:
///   - InMemorySnapshotStore   — testing and single-process use
///   - RedisSnapshotStore      — fast key/value store, suitable for high-throughput
///   - SqlSnapshotStore        — relational store with per-instance latest-snapshot row
/// </summary>
public interface ISnapshotStore
{
    /// <summary>Persist a snapshot, replacing any previous one for the same instance.</summary>
    Task SaveAsync(WorkflowSnapshot snapshot, CancellationToken cancellationToken = default);

    /// <summary>Return the most recent snapshot for an instance, or null if none exists.</summary>
    Task<WorkflowSnapshot?> LoadLatestAsync(string instanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Return the latest snapshot of every instance currently parked on an external trigger
    /// (<see cref="WorkflowSnapshot.Status"/> == <see cref="WorkflowInstanceStatus.Waiting"/>).
    /// Used at startup to rehydrate the correlation and deadline indexes from durable state, so a
    /// host restart re-arms in-flight waits instead of silently dropping them. Stores that cannot
    /// enumerate (e.g. <see cref="NullSnapshotStore"/>) return empty.
    /// </summary>
    Task<IReadOnlyList<WorkflowSnapshot>> ListWaitingAsync(CancellationToken cancellationToken = default);
}

// ─── ISnapshotPolicy ────────────────────────────────────────────────────────

/// <summary>
/// Decides whether a snapshot should be taken after a given step.
/// Inject a policy into WorkflowEngine to control snapshotting frequency.
/// </summary>
public interface ISnapshotPolicy
{
    /// <summary>
    /// Called after each completed step.
    /// </summary>
    /// <param name="instance">Current instance state.</param>
    /// <param name="stepsSinceLastSnapshot">Steps executed since the last snapshot was taken (or since start).</param>
    /// <returns>True if a snapshot should be taken now.</returns>
    bool ShouldSnapshot(WorkflowInstance instance, int stepsSinceLastSnapshot);
}

// ─── Policy implementations ─────────────────────────────────────────────────

/// <summary>Never takes a snapshot. Default when no policy is configured.</summary>
public sealed class NeverSnapshotPolicy : ISnapshotPolicy
{
    public static readonly NeverSnapshotPolicy Instance = new();
    public bool ShouldSnapshot(WorkflowInstance instance, int stepsSinceLastSnapshot) => false;
}

/// <summary>Snapshots after every completed step. Maximises recovery granularity at higher write cost.</summary>
public sealed class AlwaysSnapshotPolicy : ISnapshotPolicy
{
    public static readonly AlwaysSnapshotPolicy Instance = new();
    public bool ShouldSnapshot(WorkflowInstance instance, int stepsSinceLastSnapshot) => true;
}

/// <summary>Snapshots once every N completed steps.</summary>
public sealed class EveryNStepsSnapshotPolicy : ISnapshotPolicy
{
    private readonly int _n;

    public EveryNStepsSnapshotPolicy(int n)
    {
        if (n < 1) throw new ArgumentOutOfRangeException(nameof(n), "Step interval must be at least 1.");
        _n = n;
    }

    public bool ShouldSnapshot(WorkflowInstance instance, int stepsSinceLastSnapshot)
        => stepsSinceLastSnapshot >= _n;
}

// ─── Store implementations ───────────────────────────────────────────────────

/// <summary>
/// Thread-safe in-memory snapshot store. Retains only the latest snapshot per instance.
/// Suitable for tests and single-process scenarios; state is lost on process exit.
/// </summary>
public class InMemorySnapshotStore : ISnapshotStore
{
    private readonly Dictionary<string, WorkflowSnapshot> _store = new();
    private readonly object _lock = new();

    public Task SaveAsync(WorkflowSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        lock (_lock)
            _store[snapshot.WorkflowInstanceId] = snapshot;
        return Task.CompletedTask;
    }

    public Task<WorkflowSnapshot?> LoadLatestAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
            return Task.FromResult(_store.TryGetValue(instanceId, out var s) ? s : null);
    }

    public Task<IReadOnlyList<WorkflowSnapshot>> ListWaitingAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            IReadOnlyList<WorkflowSnapshot> waiting = _store.Values
                .Where(s => s.Status == WorkflowInstanceStatus.Waiting)
                .ToList();
            return Task.FromResult(waiting);
        }
    }
}

/// <summary>
/// No-op snapshot store. Used when snapshots are not required.
/// </summary>
public class NullSnapshotStore : ISnapshotStore
{
    public static readonly NullSnapshotStore Instance = new();

    public Task SaveAsync(WorkflowSnapshot snapshot, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task<WorkflowSnapshot?> LoadLatestAsync(string instanceId, CancellationToken cancellationToken = default)
        => Task.FromResult<WorkflowSnapshot?>(null);

    public Task<IReadOnlyList<WorkflowSnapshot>> ListWaitingAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<WorkflowSnapshot>>(Array.Empty<WorkflowSnapshot>());
}

// ─── Snapshot helpers ────────────────────────────────────────────────────────

internal static class SnapshotHelper
{
    /// <summary>
    /// Capture current instance marking and variables into a snapshot. <paramref name="openWaits"/>
    /// records the external-trigger waits the instance is parked on (supplied only by the park path);
    /// it is empty for ordinary mid-execution snapshots.
    /// </summary>
    internal static WorkflowSnapshot Capture(WorkflowInstance instance, long eventSequenceNumber,
        IReadOnlyList<SnapshotWait>? openWaits = null)
    {
        var marking = instance.Marking.OccupiedPlaces()
            .Select(p => new PlaceMarking
            {
                PlaceId = p.Id,
                Tokens = instance.Marking.TokensAt(p)
                    .Select(t => new TokenSnapshot
                    {
                        TypeName = t.Data.TypeName,
                        Data = t.Data.Keys
                            .ToDictionary(k => k, k => t.Data.GetValue<object>(k))
                    })
                    .ToList()
            })
            .ToList();

        return new WorkflowSnapshot
        {
            WorkflowInstanceId = instance.Id,
            WorkflowName = instance.Workflow.Name ?? string.Empty,
            EventSequenceNumber = eventSequenceNumber,
            Status = instance.Status,
            Variables = new Dictionary<string, object>(instance.Variables),
            Marking = marking,
            OpenWaits = openWaits ?? Array.Empty<SnapshotWait>()
        };
    }
}
