using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using ExpenseFlow.Workflow;
using Marcato.WorkflowNet;
using Marcato.WorkflowNet.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ExpenseFlow.Host;

/// <summary>
/// Hosted service that watches the <c>expense.submitted</c> topic for new expense reports and
/// creates a workflow instance for each one. Distinct from <see cref="KafkaInboxBridge"/>:
/// the bridge resumes *existing* instances on message arrival, but no instance exists yet for a
/// brand-new submission, so the initiator path lives here in the host.
///
/// Per-instance execution drives forward via <c>engine.ExecuteToCompletion</c>, which returns
/// when the instance parks on the manager-review wait — the consumer loop then immediately
/// commits the offset and moves to the next submission. Resume from the manager's reply happens
/// later via the bridge.
/// </summary>
public sealed class ExpenseSubmittedConsumer : IHostedService
{
    private readonly KafkaConnectionOptions _kafka;
    private readonly WorkflowEngine _engine;
    private readonly WorkflowNet _workflow;
    private readonly ILogger<ExpenseSubmittedConsumer> _logger;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public ExpenseSubmittedConsumer(
        KafkaConnectionOptions kafka,
        WorkflowEngine engine,
        IWorkflowRegistry registry,
        ILogger<ExpenseSubmittedConsumer> logger)
    {
        _kafka = kafka;
        _engine = engine;
        _workflow = registry.Get(ExpenseFlowWorkflow.WorkflowName);
        _logger = logger;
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
            try { await _loop.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { /* expected */ }
    }

    private async Task ConsumeLoop(CancellationToken ct)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = _kafka.BootstrapServers,
            ClientId = _kafka.ClientId + "-initiator",
            GroupId = "expenseflow-initiator",
            EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest
        };
        using var consumer = new ConsumerBuilder<string, string>(config).Build();
        consumer.Subscribe(Messages.Topics.Submitted);
        _logger.LogInformation("ExpenseSubmittedConsumer subscribed to {Topic}", Messages.Topics.Submitted);

        while (!ct.IsCancellationRequested)
        {
            ConsumeResult<string, string>? result;
            try { result = consumer.Consume(ct); }
            catch (OperationCanceledException) { break; }
            catch (ConsumeException ex)
            {
                _logger.LogError(ex, "Kafka consume error: {Reason}", ex.Error.Reason);
                continue;
            }
            if (result?.Message == null) continue;

            try
            {
                await StartInstanceAsync(result.Message, ct);
                consumer.Commit(result);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to start workflow for submission key={Key}; leaving uncommitted for redelivery",
                    result.Message.Key);
            }
        }
        consumer.Close();
    }

    private async Task StartInstanceAsync(Message<string, string> msg, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<Dictionary<string, object>>(msg.Value, WorkflowJson.Options)
            ?? new Dictionary<string, object>();

        // The Kafka key is the canonical instance id (also embedded in payload). If a duplicate
        // submission lands on the same key the engine will refuse to recreate the instance and
        // we'll just log + skip — at-least-once delivery, idempotent at the instance level.
        var instanceId = msg.Key
            ?? (payload.TryGetValue(Messages.Fields.InstanceId, out var id) ? id?.ToString() : null)
            ?? throw new InvalidOperationException(
                $"expense.submitted message has no key and no '{Messages.Fields.InstanceId}' field");

        payload[Messages.Fields.InstanceId] = instanceId;

        _logger.LogInformation(
            "Starting workflow for expense {InstanceId} (employee={Employee}, amount=${Amount})",
            instanceId,
            payload.GetValueOrDefault(Messages.Fields.EmployeeId),
            payload.GetValueOrDefault(Messages.Fields.Amount));

        var instance = _engine.CreateInstance(_workflow, instanceId, payload);

        // ExecuteToCompletion runs synchronously until the instance either completes or parks on
        // a message wait. For the over-threshold path it parks at the manager-review
        // ReceiveOrTimeout — then resume happens later via the KafkaInboxBridge.
        await _engine.ExecuteToCompletion(instance);
        _logger.LogDebug("Instance {InstanceId} returned from ExecuteToCompletion in state {Status}",
            instanceId, instance.Status);
    }
}
