using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Marcato.WorkflowNet;

/// <summary>
/// Rebuilds the correlation and deadline indexes from durable snapshots at startup.
///
/// The engine registers a parked instance's waits in <see cref="ICorrelationStore"/> and
/// <see cref="IDeadlineStore"/> at park time, but those stores can be volatile (the in-memory
/// implementations are lost on process exit). On a fresh process they start empty, so a message
/// arriving after a restart would resolve to nothing (silent no-op) and a deadline would never
/// fire — the instance is durably parked in the snapshot store but invisible to the resume bridge
/// and the deadline scheduler.
///
/// This rehydrator closes that gap: it reads every waiting instance's latest snapshot
/// (<see cref="ISnapshotStore.ListWaitingAsync"/>) and re-registers each
/// <see cref="SnapshotWait"/> into both indexes. The indexes are thus a pure projection of the
/// durable snapshots — there is no second source of truth to drift.
///
/// Run this <em>before</em> the resume bridge and deadline scheduler begin consuming, so the
/// indexes are warm before live traffic can hit them. Re-registration is idempotent (the stores
/// overwrite by key), so a rehydrate that overlaps the engine's own live writes cannot conflict.
/// </summary>
public sealed class WorkflowIndexRehydrator
{
    private readonly ISnapshotStore _snapshots;
    private readonly ICorrelationStore _correlations;
    private readonly IDeadlineStore _deadlines;
    private readonly ILogger _logger;

    public WorkflowIndexRehydrator(
        ISnapshotStore snapshots,
        ICorrelationStore correlations,
        IDeadlineStore deadlines,
        ILogger<WorkflowIndexRehydrator>? logger = null)
    {
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
        _correlations = correlations ?? throw new ArgumentNullException(nameof(correlations));
        _deadlines = deadlines ?? throw new ArgumentNullException(nameof(deadlines));
        _logger = logger ?? NullLogger<WorkflowIndexRehydrator>.Instance;
    }

    /// <summary>The number of registrations re-armed by a rehydrate pass.</summary>
    public readonly record struct RehydrationResult(int Instances, int Correlations, int Deadlines);

    /// <summary>
    /// Re-register the waits of every currently-waiting instance into the correlation and deadline
    /// indexes. Idempotent: safe to call once at startup (or again after a store flush).
    /// </summary>
    public async Task<RehydrationResult> RehydrateAsync(CancellationToken cancellationToken = default)
    {
        var waiting = await _snapshots.ListWaitingAsync(cancellationToken);

        int correlations = 0, deadlines = 0;
        foreach (var snapshot in waiting)
        {
            foreach (var wait in snapshot.OpenWaits)
            {
                if (!string.IsNullOrEmpty(wait.MessageType) && !string.IsNullOrEmpty(wait.CorrelationValue))
                {
                    await _correlations.RegisterAsync(
                        wait.MessageType, wait.CorrelationValue, snapshot.WorkflowInstanceId, cancellationToken);
                    correlations++;
                }

                if (wait.Deadline is { } due)
                {
                    await _deadlines.RegisterAsync(
                        snapshot.WorkflowInstanceId, wait.TransitionId, due, cancellationToken);
                    deadlines++;
                }
            }
        }

        _logger.LogInformation(
            "WorkflowIndexRehydrator: re-armed {Correlations} correlation(s) and {Deadlines} deadline(s) " +
            "from {Instances} waiting instance(s)",
            correlations, deadlines, waiting.Count);

        return new RehydrationResult(waiting.Count, correlations, deadlines);
    }
}
