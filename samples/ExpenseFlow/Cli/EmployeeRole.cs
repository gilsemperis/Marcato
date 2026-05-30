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
            AutoOffsetReset = AutoOffsetReset.Latest   // only events from now onward
        };
        using var consumer = new ConsumerBuilder<string, string>(consumerConfig).Build();
        consumer.Subscribe(Messages.Topics.Completed);

        while (!ct.IsCancellationRequested)
        {
            ConsumeResult<string, string>? result;
            try { result = consumer.Consume(ct); }
            catch (OperationCanceledException) { break; }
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
