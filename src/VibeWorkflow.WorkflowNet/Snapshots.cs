using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VibeWorkflow.PetriNet;

namespace VibeWorkflow.WorkflowNet;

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
}

// ─── Snapshot helpers ────────────────────────────────────────────────────────

internal static class SnapshotHelper
{
    /// <summary>Capture current instance marking and variables into a snapshot.</summary>
    internal static WorkflowSnapshot Capture(WorkflowInstance instance, long eventSequenceNumber)
    {
        var marking = instance.Workflow.Places
            .Where(p => p.TokenCount > 0)
            .Select(p => new PlaceMarking
            {
                PlaceId = p.Id,
                Tokens = p.Tokens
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
            Marking = marking
        };
    }
}
