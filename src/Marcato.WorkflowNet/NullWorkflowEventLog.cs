using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Marcato.WorkflowNet;

/// <summary>
/// No-op log and stream. Used when no persistence/streaming is configured — the engine runs
/// normally, every read returns empty, every subscription yields nothing. Replace with a real
/// implementation for durability or audit.
/// </summary>
public sealed class NullWorkflowEventLog : IWorkflowEventLog, IWorkflowEventStream
{
    public static readonly NullWorkflowEventLog Instance = new();

    public Task<long> AppendAsync(WorkflowEvent evt, CancellationToken cancellationToken = default)
        => Task.FromResult(0L);

    public Task<IReadOnlyList<WorkflowEvent>> ReadInstanceAsync(
        string instanceId,
        long afterSequenceNumber = 0,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<WorkflowEvent>>(Array.Empty<WorkflowEvent>());

    public async IAsyncEnumerable<WorkflowEvent> SubscribeAsync(
        long? from = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Never yields — but honors cancellation so callers can `await foreach` without leaking.
        await Task.CompletedTask;
        yield break;
    }
}
