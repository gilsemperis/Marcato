using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Marcato.WorkflowNet.Kafka;

/// <summary>Configuration for <see cref="DeadlinePoller"/>.</summary>
public sealed class DeadlinePollerOptions
{
    /// <summary>How often to scan the deadline store for due entries. Default 5s.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Hosted service that polls <see cref="IDeadlineStore.DueBeforeAsync"/> on an interval and fires
/// <see cref="WorkflowEngine.ExpireWait"/> for each due entry. Lives in the Kafka package as a
/// matter of convenience — it has no Kafka dependency, but it pairs with the inbox bridge to
/// complete the messaging story (message arrival vs. timeout race).
///
/// To find the right workflow for each due instance it loads the latest snapshot — the snapshot's
/// <c>WorkflowName</c> drives the registry lookup. If the snapshot is gone (instance completed,
/// snapshot pruned) the deadline is dropped from the store and skipped.
/// </summary>
public sealed class DeadlinePoller : IHostedService
{
    private readonly DeadlinePollerOptions _options;
    private readonly IDeadlineStore _deadlines;
    private readonly ISnapshotStore _snapshots;
    private readonly IWorkflowRegistry _registry;
    private readonly WorkflowEngine _engine;
    private readonly ILogger<DeadlinePoller> _logger;

    private CancellationTokenSource? _cts;
    private Task? _loop;

    public DeadlinePoller(
        DeadlinePollerOptions options,
        IDeadlineStore deadlines,
        ISnapshotStore snapshots,
        IWorkflowRegistry registry,
        WorkflowEngine engine,
        ILogger<DeadlinePoller> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _deadlines = deadlines ?? throw new ArgumentNullException(nameof(deadlines));
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loop = Task.Run(() => PollLoop(_cts.Token), CancellationToken.None);
        _logger.LogInformation("DeadlinePoller started (interval = {Interval})", _options.PollInterval);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        if (_loop != null)
        {
            try { await _loop.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { /* expected on shutdown */ }
        }
    }

    private async Task PollLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Tick(ct); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "DeadlinePoller tick failed; continuing");
            }
            try { await Task.Delay(_options.PollInterval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task Tick(CancellationToken ct)
    {
        var due = await _deadlines.DueBeforeAsync(DateTimeOffset.UtcNow, ct);
        if (due.Count == 0) return;

        foreach (var entry in due)
        {
            if (ct.IsCancellationRequested) return;

            var snapshot = await _snapshots.LoadLatestAsync(entry.InstanceId, ct);
            if (snapshot == null)
            {
                _logger.LogInformation(
                    "Deadline {Instance}/{Transition}: instance has no snapshot — removing stale entry",
                    entry.InstanceId, entry.TransitionId);
                await _deadlines.RemoveAsync(entry.InstanceId, entry.TransitionId, ct);
                continue;
            }

            var workflow = _registry.TryGet(snapshot.WorkflowName);
            if (workflow == null)
            {
                _logger.LogWarning(
                    "Deadline {Instance}/{Transition}: workflow '{Name}' not registered; skipping",
                    entry.InstanceId, entry.TransitionId, snapshot.WorkflowName);
                continue;
            }

            try
            {
                await _engine.ExpireWait(workflow, entry.InstanceId, entry.TransitionId, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "ExpireWait failed for {Instance}/{Transition} — will retry on next tick",
                    entry.InstanceId, entry.TransitionId);
            }
        }
    }
}
