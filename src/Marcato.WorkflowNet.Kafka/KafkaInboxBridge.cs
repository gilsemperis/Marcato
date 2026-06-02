using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Marcato.WorkflowNet.Kafka;

/// <summary>
/// Hosted service that bridges inbound Kafka messages into <see cref="WorkflowEngine.Resume"/>.
///
/// For each subscription it consumes one topic and, per message, extracts a correlation value
/// (from the configured header or the message key) and the JSON payload, then calls Resume with
/// the (workflow, messageType, correlationValue, payload) tuple. If no instance is waiting the
/// engine no-ops; if Resume throws the message is left uncommitted so it is redelivered.
///
/// Offset commit is manual and post-success so a process crash mid-handler resumes the message
/// on restart — combined with activity idempotency, this is the at-least-once delivery semantic
/// the rest of the engine assumes.
/// </summary>
public sealed class KafkaInboxBridge : IHostedService
{
    private readonly KafkaInboxOptions _options;
    private readonly WorkflowEngine _engine;
    private readonly IWorkflowRegistry _registry;
    private readonly ILogger<KafkaInboxBridge> _logger;

    private CancellationTokenSource? _cts;
    private Task? _loop;

    public KafkaInboxBridge(
        KafkaInboxOptions options,
        WorkflowEngine engine,
        IWorkflowRegistry registry,
        ILogger<KafkaInboxBridge> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        if (_options.Subscriptions.Count == 0)
            throw new ArgumentException("KafkaInboxOptions.Subscriptions is empty — nothing to bridge.");
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loop = Task.Run(() => ConsumeLoop(_cts.Token), CancellationToken.None);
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

    private async Task ConsumeLoop(CancellationToken ct)
    {
        var bySubscription = _options.Subscriptions.ToDictionary(s => s.Topic);

        var config = new ConsumerConfig
        {
            BootstrapServers = _options.Connection.BootstrapServers,
            ClientId = _options.Connection.ClientId,
            GroupId = _options.ConsumerGroup,
            EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest
        };

        using var consumer = new ConsumerBuilder<string, string>(config).Build();
        consumer.Subscribe(bySubscription.Keys);
        _logger.LogInformation(
            "KafkaInboxBridge subscribed to topics: {Topics}",
            string.Join(", ", bySubscription.Keys));

        while (!ct.IsCancellationRequested)
        {
            ConsumeResult<string, string>? result;
            try
            {
                result = consumer.Consume(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ConsumeException ex)
            {
                _logger.LogError(ex, "Kafka consume error: {Reason}", ex.Error.Reason);
                continue;
            }
            if (result?.Message == null) continue;

            try
            {
                await DispatchAsync(bySubscription[result.Topic], result.Message, ct);
                consumer.Commit(result);
            }
            catch (Exception ex)
            {
                // Don't commit — message will be redelivered. Combined with activity idempotency
                // this is the at-least-once contract.
                _logger.LogError(ex,
                    "Resume failed for topic {Topic} key {Key}; leaving uncommitted for redelivery",
                    result.Topic, result.Message.Key);
            }
        }

        consumer.Close();
    }

    private async Task DispatchAsync(
        KafkaInboxSubscription sub, Message<string, string> msg, CancellationToken ct)
    {
        var correlationValue = ResolveCorrelation(sub, msg);
        if (string.IsNullOrEmpty(correlationValue))
        {
            _logger.LogWarning(
                "Topic {Topic}: empty correlation value (key={Key}, header={Header}); skipping",
                sub.Topic, msg.Key, sub.CorrelationHeader ?? "<key>");
            return;
        }

        var workflow = _registry.Get(sub.WorkflowName);

        var payload = string.IsNullOrEmpty(msg.Value)
            ? (IReadOnlyDictionary<string, object>)new Dictionary<string, object>()
            : JsonSerializer.Deserialize<Dictionary<string, object>>(msg.Value, WorkflowJson.Options)!;

        var resumed = await _engine.Resume(workflow, sub.MessageType, correlationValue, payload, ct);
        if (resumed == null)
            // A delivered message that matches no waiting instance: a duplicate/stale redelivery,
            // or a reply that lost the race to a timeout that already completed the instance. The
            // engine treats it as an idempotent no-op; log at Information so it's observable that
            // the message was received and intentionally ignored, rather than silently dropped.
            _logger.LogInformation(
                "Resume no-op for ({MessageType}, {CorrelationValue}) — no waiting instance (stale/duplicate delivery or lost to timeout)",
                sub.MessageType, correlationValue);
    }

    private static string ResolveCorrelation(KafkaInboxSubscription sub, Message<string, string> msg)
    {
        if (sub.CorrelationHeader == null) return msg.Key ?? string.Empty;

        if (msg.Headers != null
            && msg.Headers.TryGetLastBytes(sub.CorrelationHeader, out var bytes)
            && bytes != null)
        {
            return Encoding.UTF8.GetString(bytes);
        }
        return string.Empty;
    }
}
