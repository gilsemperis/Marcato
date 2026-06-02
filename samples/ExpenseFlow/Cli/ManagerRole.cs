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
/// publishes the decision (or skips, leaving the message for redelivery).
///
/// Single active manager at a time. All invocations join the stable consumer group
/// <c>expenseflow-cli-manager-pool</c>, but the topic is auto-created with a single partition, so
/// exactly one terminal is ever assigned it and the others stand by. If the active manager exits,
/// the partition is reassigned to a standby, which then picks up where the group's committed offset
/// left off. (To make multiple managers process reviews concurrently, the topic would need more
/// partitions — out of scope for this demo.)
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
            GroupId = "expenseflow-cli-manager-pool",   // stable group: one active manager, rest stand by
            EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest
        };
        using var consumer = new ConsumerBuilder<string, string>(consumerConfig).Build();
        consumer.Subscribe(Messages.Topics.ManagerReviewNeeded);

        Console.WriteLine($"Manager role active — listening on {Messages.Topics.ManagerReviewNeeded}");
        Console.WriteLine("Press Ctrl-C to exit");
        Console.WriteLine();

        var warnedMissingTopic = false;
        while (!ct.IsCancellationRequested)
        {
            ConsumeResult<string, string>? result;
            try { result = consumer.Consume(ct); }
            catch (OperationCanceledException) { break; }
            catch (ConsumeException ex) when (ex.Error.Code == ErrorCode.UnknownTopicOrPart)
            {
                // The host creates the review topic lazily, on the first over-threshold submission.
                // Until then it doesn't exist — wait and retry rather than crashing the role.
                if (!warnedMissingTopic)
                {
                    Console.WriteLine($"(no reviews yet — waiting for '{Messages.Topics.ManagerReviewNeeded}' to appear)");
                    warnedMissingTopic = true;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                continue;
            }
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
