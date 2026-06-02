using System.Collections.Generic;
using System.Threading;

namespace Marcato.WorkflowNet;

/// <summary>
/// Streaming consumption of every event flowing through the log, ordered by append. The audit /
/// analytics / dashboard side of event sourcing: subscribers want the firehose, not per-instance
/// queries.
///
/// Implementations:
///   - <c>InMemoryWorkflowEventLog</c>     — backed by an internal channel per subscriber
///   - <c>PostgresWorkflowEventStream</c>  — backed by Postgres LISTEN/NOTIFY (no extra service)
///   - Kafka-backed (Debezium or direct)   — natural fit; the stream IS the topic
///
/// Cursor: the <c>from</c> argument is a stream-global position (not the per-instance sequence
/// from <see cref="IWorkflowEventLog"/>). Subscribers pass <c>null</c> for tail-only, or their
/// last-processed position for at-least-once resume. Positions are opaque across stores — only
/// meaningful within the implementation that produced them.
///
/// Resource lifetime: a subscription owns real I/O (a Postgres LISTEN connection, a Kafka
/// consumer). It opens on first iteration and closes when the consumer stops iterating or
/// cancels the token. The <see cref="IWorkflowEventStream"/> itself is a process-lived singleton
/// factory — it holds no per-subscriber state.
/// </summary>
public interface IWorkflowEventStream
{
    /// <summary>
    /// Yield every event as it is appended to the log. If <paramref name="from"/> is given,
    /// catch up from that stream position first, then tail-follow.
    /// </summary>
    IAsyncEnumerable<WorkflowEvent> SubscribeAsync(
        long? from = null,
        CancellationToken cancellationToken = default);
}
