using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Marcato.WorkflowNet;

/// <summary>
/// Thread-safe in-memory implementation of both <see cref="IWorkflowEventLog"/> and
/// <see cref="IWorkflowEventStream"/>. Suitable for tests and single-process scenarios; the log
/// is lost when the process exits.
///
/// One class implements both interfaces because they share the same backing list. Register the
/// same singleton twice in DI (or once for each service type).
/// </summary>
public sealed class InMemoryWorkflowEventLog : IWorkflowEventLog, IWorkflowEventStream
{
    private readonly List<WorkflowEvent> _allEvents = new();
    private readonly Dictionary<string, long> _sequences = new();
    private readonly List<ChannelWriter<WorkflowEvent>> _subscribers = new();
    private readonly object _lock = new();

    public Task<long> AppendAsync(WorkflowEvent evt, CancellationToken cancellationToken = default)
    {
        long seq;
        WorkflowEvent stamped;
        ChannelWriter<WorkflowEvent>[] snapshot;
        lock (_lock)
        {
            seq = _sequences.TryGetValue(evt.WorkflowInstanceId, out var prior) ? prior + 1 : 1;
            _sequences[evt.WorkflowInstanceId] = seq;
            stamped = evt with { SequenceNumber = seq };
            _allEvents.Add(stamped);
            snapshot = _subscribers.ToArray();
        }
        // Broadcast outside the lock — TryWrite is non-blocking on unbounded channels but it's
        // still hygienic not to hold the append lock across foreign writers.
        foreach (var writer in snapshot)
            writer.TryWrite(stamped);
        return Task.FromResult(seq);
    }

    public Task<IReadOnlyList<WorkflowEvent>> ReadInstanceAsync(
        string instanceId,
        long afterSequenceNumber = 0,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            IReadOnlyList<WorkflowEvent> result = _allEvents
                .Where(e => e.WorkflowInstanceId == instanceId && e.SequenceNumber > afterSequenceNumber)
                .ToList();
            return Task.FromResult(result);
        }
    }

    public async IAsyncEnumerable<WorkflowEvent> SubscribeAsync(
        long? from = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<WorkflowEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        // Snapshot catch-up + register subscriber atomically so we don't drop or duplicate the
        // events appended around the seam.
        List<WorkflowEvent> catchUp;
        lock (_lock)
        {
            var startIdx = from is null ? _allEvents.Count : (int)from.Value;
            if (startIdx < 0) startIdx = 0;
            catchUp = startIdx < _allEvents.Count
                ? _allEvents.GetRange(startIdx, _allEvents.Count - startIdx)
                : new List<WorkflowEvent>();
            _subscribers.Add(channel.Writer);
        }

        try
        {
            foreach (var e in catchUp)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return e;
            }
            await foreach (var e in channel.Reader.ReadAllAsync(cancellationToken))
                yield return e;
        }
        finally
        {
            lock (_lock) _subscribers.Remove(channel.Writer);
            channel.Writer.TryComplete();
        }
    }
}
