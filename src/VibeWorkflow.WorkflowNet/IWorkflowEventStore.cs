using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// Durable, ordered log of workflow execution events per instance.
///
/// Implementations swap the backing store without the engine caring:
///   - InMemoryWorkflowEventStore  — testing and simple single-process use
///   - KafkaWorkflowEventStore     — production; topic partitioned by instanceId
///   - SqlWorkflowEventStore       — relational stores with row-per-event tables
///
/// Ordering guarantee: events appended for a given instanceId must be returned
/// by LoadAsync in the order they were appended. SequenceNumber is assigned by
/// the store on each Append call and reflects that order.
/// </summary>
public interface IWorkflowEventStore
{
    /// <summary>
    /// Append a single event to the instance log. The store assigns SequenceNumber
    /// and returns it so the engine can track the log position a snapshot covers
    /// (the compensation replay bound). Stores that do not persist return 0.
    /// </summary>
    Task<long> AppendAsync(WorkflowEvent evt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Return all events for an instance in append order, optionally starting after
    /// a known sequence number (useful when combined with a snapshot).
    /// </summary>
    Task<IReadOnlyList<WorkflowEvent>> LoadAsync(
        string instanceId,
        long afterSequenceNumber = 0,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Thread-safe in-memory event store. Suitable for tests and single-process scenarios.
/// Events are lost when the process exits.
/// </summary>
public class InMemoryWorkflowEventStore : IWorkflowEventStore
{
    private readonly Dictionary<string, List<WorkflowEvent>> _store = new();
    private readonly Dictionary<string, long> _sequences = new();
    private readonly object _lock = new();

    public Task<long> AppendAsync(WorkflowEvent evt, CancellationToken cancellationToken = default)
    {
        long seq;
        lock (_lock)
        {
            if (!_store.TryGetValue(evt.WorkflowInstanceId, out var events))
            {
                events = new List<WorkflowEvent>();
                _store[evt.WorkflowInstanceId] = events;
                _sequences[evt.WorkflowInstanceId] = 0;
            }

            seq = ++_sequences[evt.WorkflowInstanceId];
            events.Add(evt with { SequenceNumber = seq });
        }

        return Task.FromResult(seq);
    }

    public Task<IReadOnlyList<WorkflowEvent>> LoadAsync(
        string instanceId,
        long afterSequenceNumber = 0,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_store.TryGetValue(instanceId, out var events))
                return Task.FromResult<IReadOnlyList<WorkflowEvent>>(Array.Empty<WorkflowEvent>());

            var result = afterSequenceNumber == 0
                ? events.AsReadOnly()
                : events.Where(e => e.SequenceNumber > afterSequenceNumber).ToList().AsReadOnly();

            return Task.FromResult<IReadOnlyList<WorkflowEvent>>(result);
        }
    }
}

/// <summary>
/// No-op event store. Used when no store is configured — engine runs normally
/// without persistence. Replace with a real implementation for durability.
/// </summary>
public class NullWorkflowEventStore : IWorkflowEventStore
{
    public static readonly NullWorkflowEventStore Instance = new();

    public Task<long> AppendAsync(WorkflowEvent evt, CancellationToken cancellationToken = default)
        => Task.FromResult(0L);

    public Task<IReadOnlyList<WorkflowEvent>> LoadAsync(
        string instanceId,
        long afterSequenceNumber = 0,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<WorkflowEvent>>(Array.Empty<WorkflowEvent>());
}
