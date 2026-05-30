using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Marcato.WorkflowNet;

/// <summary>
/// Producer + per-instance reader for the workflow event log. This is the interface the engine
/// talks to: it appends every lifecycle event, and during recovery / compensation it reads the
/// ordered events for a single instance back.
///
/// Per-instance read is the access pattern that needs an index — Postgres serves it natively,
/// Kafka can't without a side index. That's why streaming consumption (audit feeds, dashboards)
/// lives on a separate <see cref="IWorkflowEventStream"/> interface; a single store may
/// implement both or just one.
///
/// Ordering guarantee: events appended for a given instance must be returned by
/// <see cref="ReadInstanceAsync"/> in the order they were appended. The returned
/// <c>SequenceNumber</c> is assigned by the store on each append and reflects that order.
/// </summary>
public interface IWorkflowEventLog
{
    /// <summary>
    /// Append one event to the instance log. The store assigns
    /// <see cref="WorkflowEvent.SequenceNumber"/> and returns it so the engine can mark the log
    /// position a snapshot covers (the compensation replay bound). Stores that do not persist
    /// return 0.
    /// </summary>
    Task<long> AppendAsync(WorkflowEvent evt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Return all events for an instance in append order, optionally starting after a known
    /// per-instance <paramref name="afterSequenceNumber"/> (used with a snapshot to read only
    /// the tail).
    /// </summary>
    Task<IReadOnlyList<WorkflowEvent>> ReadInstanceAsync(
        string instanceId,
        long afterSequenceNumber = 0,
        CancellationToken cancellationToken = default);
}
