using System.Collections.Generic;

namespace Marcato.WorkflowNet.Kafka;

/// <summary>Connection settings shared by the publisher and the inbox bridge.</summary>
public sealed class KafkaConnectionOptions
{
    /// <summary>Comma-separated <c>host:port</c> list, e.g. <c>"localhost:9092"</c>.</summary>
    public required string BootstrapServers { get; init; }

    /// <summary>Optional client id used for log/metrics tagging.</summary>
    public string ClientId { get; init; } = "marcato";
}

/// <summary>
/// One inbound subscription: which Kafka topic to consume, what <see cref="MessageType"/> to pass
/// to <see cref="WorkflowEngine.Resume"/>, and which name → <see cref="WorkflowNet"/> to look up.
/// The correlation value comes from either a header (<see cref="CorrelationHeader"/>) or the
/// Kafka message <c>Key</c> — that's the workflow author's choice, but Key is the conventional
/// pick because it also partitions inbound traffic per instance.
/// </summary>
public sealed class KafkaInboxSubscription
{
    public required string Topic { get; init; }
    public required string MessageType { get; init; }
    public required string WorkflowName { get; init; }

    /// <summary>
    /// Header to read the correlation value from. If null, the Kafka message key is used. Most
    /// callers leave this null and put the instance id (or other correlation token) in the key.
    /// </summary>
    public string? CorrelationHeader { get; init; }
}

/// <summary>Configuration for the <see cref="KafkaInboxBridge"/> background service.</summary>
public sealed class KafkaInboxOptions
{
    public required KafkaConnectionOptions Connection { get; init; }

    /// <summary>Kafka consumer group. All hosts in the same group share partitions.</summary>
    public required string ConsumerGroup { get; init; }

    /// <summary>One entry per topic the bridge should consume.</summary>
    public List<KafkaInboxSubscription> Subscriptions { get; init; } = new();
}
