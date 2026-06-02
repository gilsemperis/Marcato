using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using ExpenseFlow.Workflow;
using Marcato.WorkflowNet;

namespace ExpenseFlow.Cli;

/// <summary>
/// Employee role: submits one expense report, then tails the outcome topic until the workflow
/// finishes for that specific instance id (or until interrupted).
/// </summary>
public static class EmployeeRole
{
    public static async Task<int> RunAsync(
        string kafkaBootstrap, string employeeId, decimal amount, string description, CancellationToken ct)
    {
        var instanceId = $"EXP-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}";

        var payload = new Dictionary<string, object>
        {
            [Messages.Fields.InstanceId]  = instanceId,
            [Messages.Fields.EmployeeId]  = employeeId,
            [Messages.Fields.Amount]      = amount,
            [Messages.Fields.Description] = description
        };

        // --- Submit ---
        var producerConfig = new ProducerConfig
        {
            BootstrapServers = kafkaBootstrap,
            ClientId = $"expenseflow-cli-employee-{employeeId}",
            EnableIdempotence = true,
            Acks = Acks.All
        };
        using (var producer = new ProducerBuilder<string, string>(producerConfig).Build())
        {
            await producer.ProduceAsync(Messages.Topics.Submitted, new Message<string, string>
            {
                Key = instanceId,
                Value = JsonSerializer.Serialize(payload, WorkflowJson.Options)
            }, ct);
        }

        Console.WriteLine($"Submitted: {instanceId}");
        Console.WriteLine($"  Employee:    {employeeId}");
        Console.WriteLine($"  Amount:      ${amount:F2}");
        Console.WriteLine($"  Description: {description}");
        Console.WriteLine();
        Console.WriteLine("Waiting for outcome... (Ctrl-C to detach without affecting the workflow)");

        // --- Wait for the outcome ---
        // Unique consumer group per CLI invocation so each employee terminal gets the full topic
        // — these are short-lived consumers, not load-balancing across replicas.
        var consumerConfig = new ConsumerConfig
        {
            BootstrapServers = kafkaBootstrap,
            ClientId = $"expenseflow-cli-employee-{employeeId}",
            GroupId = $"expenseflow-cli-employee-{Guid.NewGuid():N}",
            EnableAutoCommit = false,
            // Earliest, not Latest: expense.completed is created lazily when the host publishes the
            // first outcome, and the outcome for THIS instance can land at offset 0 before this
            // brand-new group is assigned the partition. With Latest the consumer resets to the
            // high-water mark and skips offset 0 — so the employee would wait forever. We filter by
            // instance id below, so replaying earlier outcomes is harmless.
            AutoOffsetReset = AutoOffsetReset.Earliest
        };
        using var consumer = new ConsumerBuilder<string, string>(consumerConfig).Build();
        consumer.Subscribe(Messages.Topics.Completed);

        while (!ct.IsCancellationRequested)
        {
            ConsumeResult<string, string>? result;
            try { result = consumer.Consume(ct); }
            catch (OperationCanceledException) { break; }
            catch (ConsumeException ex) when (ex.Error.Code == ErrorCode.UnknownTopicOrPart)
            {
                // expense.completed is created lazily when the host publishes the first outcome.
                // On a fresh stack it won't exist yet — wait and retry rather than crashing.
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                continue;
            }
            if (result?.Message == null || result.Message.Key != instanceId) continue;

            var outcome = JsonSerializer.Deserialize<Dictionary<string, object>>(
                result.Message.Value, WorkflowJson.Options)!;
            Console.WriteLine();
            Console.WriteLine($"  Outcome:  {outcome[Messages.Fields.Outcome]}");
            if (outcome.TryGetValue(Messages.Fields.Comment, out var comment))
                Console.WriteLine($"  Comment:  {comment}");
            return 0;
        }
        return 0;
    }
}
