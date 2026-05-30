using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Marcato.WorkflowNet.Kafka;

/// <summary>
/// Hosted-service wrapper that runs <see cref="WorkflowIndexRehydrator"/> once at startup, before
/// the resume bridge and deadline scheduler begin consuming. Lives in the Kafka package alongside
/// <see cref="DeadlinePoller"/> as a matter of convenience — it has no Kafka dependency, but it
/// pairs with the inbox bridge + deadline poller to complete the durable-restart story.
///
/// Registration order matters: register this <em>before</em> <see cref="KafkaInboxBridge"/> and
/// <see cref="DeadlinePoller"/> so the generic host awaits its <see cref="StartAsync"/> (the
/// rehydrate pass) before those services start — guaranteeing the correlation and deadline indexes
/// are warm before any message or deadline tick can hit them.
/// </summary>
public sealed class IndexRehydrationService : IHostedService
{
    private readonly WorkflowIndexRehydrator _rehydrator;
    private readonly ILogger<IndexRehydrationService> _logger;

    public IndexRehydrationService(
        WorkflowIndexRehydrator rehydrator,
        ILogger<IndexRehydrationService> logger)
    {
        _rehydrator = rehydrator ?? throw new ArgumentNullException(nameof(rehydrator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _rehydrator.RehydrateAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            // Don't take the host down over a rehydrate failure: live parks register correctly
            // regardless, and the deadline poller's stale-entry handling tolerates a cold index.
            // Surface it loudly — in-flight waits from before the restart may not re-arm.
            _logger.LogError(ex, "Index rehydration failed; in-flight waits from before restart may not re-arm");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
