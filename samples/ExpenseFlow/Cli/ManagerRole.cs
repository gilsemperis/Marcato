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
/// Manager role: subscribes to <c>expense.manager-review-needed</c>, prompts for each submission,
/// publishes the decision (or skips, leaving the message for redelivery). Each invocation joins
/// a stable consumer group so multiple manager terminals load-balance across pending reviews.
/// </summary>
public static class ManagerRole
{
    public static async Task<int> RunAsync(string kafkaBootstrap, CancellationToken ct)
    {
        var producerConfig = new ProducerConfig
        {
            BootstrapServers = kafkaBootstrap,
            ClientId = "expenseflow-cli-manager",
            EnableIdempotence = true,
            Acks = Acks.All
        };
        using var producer = new ProducerBuilder<string, string>(producerConfig).Build();

        var consumerConfig = new ConsumerConfig
        {
            BootstrapServers = kafkaBootstrap,
            ClientId = "expenseflow-cli-manager",
            GroupId = "expenseflow-cli-manager-pool",   // shared so multiple managers share work
            EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest
        };
        using var consumer = new ConsumerBuilder<string, string>(consumerConfig).Build();
        consumer.Subscribe(Messages.Topics.ManagerReviewNeeded);

        Console.WriteLine($"Manager role active — listening on {Messages.Topics.ManagerReviewNeeded}");
        Console.WriteLine("Press Ctrl-C to exit");
        Console.WriteLine();

        while (!ct.IsCancellationRequested)
        {
            ConsumeResult<string, string>? result;
            try { result = consumer.Consume(ct); }
            catch (OperationCanceledException) { break; }
            if (result?.Message == null) continue;

            var payload = JsonSerializer.Deserialize<Dictionary<string, object>>(
                result.Message.Value, WorkflowJson.Options)!;

            Console.WriteLine($"Review needed — {payload[Messages.Fields.InstanceId]}");
            Console.WriteLine($"  Employee:    {payload[Messages.Fields.EmployeeId]}");
            Console.WriteLine($"  Amount:      ${payload[Messages.Fields.Amount]}");
            Console.WriteLine($"  Description: {payload[Messages.Fields.Description]}");
            Console.Write("  [a]pprove  [r]eject  [s]kip > ");
            var choice = Console.ReadLine()?.Trim().ToLowerInvariant() ?? "s";

            if (choice == "s")
            {
                // Don't commit — message returns on next poll (or for another manager).
                Console.WriteLine("  (skipped — left for redelivery)");
                Console.WriteLine();
                continue;
            }

            var decision = choice == "a" ? Messages.Decisions.Approve : Messages.Decisions.Reject;
            Console.Write("  Comment (optional): ");
            var comment = Console.ReadLine();

            var reply = new Dictionary<string, object>
            {
                [Messages.Fields.InstanceId] = result.Message.Key,
                [Messages.Fields.Decision]   = decision
            };
            if (!string.IsNullOrWhiteSpace(comment))
                reply[Messages.Fields.Comment] = comment;

            await producer.ProduceAsync(Messages.Topics.ManagerDecision, new Message<string, string>
            {
                Key = result.Message.Key,
                Value = JsonSerializer.Serialize(reply, WorkflowJson.Options)
            }, ct);
            consumer.Commit(result);

            Console.WriteLine($"  -> published {decision}");
            Console.WriteLine();
        }

        consumer.Close();
        return 0;
    }
}
