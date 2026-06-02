using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;

namespace Marcato.WorkflowNet.Kafka;

/// <summary>
/// Confluent.Kafka-backed <see cref="IMessagePublisher"/>. Holds a long-lived producer (Kafka
/// producers are thread-safe and designed to be shared) and serializes payloads with
/// <see cref="WorkflowJson.Options"/> so the consumer side sees the original primitive types.
///
/// Lifetime: register as a singleton in DI. <see cref="Dispose"/> flushes any buffered messages.
/// </summary>
public sealed class KafkaMessagePublisher : IMessagePublisher, IDisposable
{
    private readonly IProducer<string, string> _producer;

    public KafkaMessagePublisher(KafkaConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var config = new ProducerConfig
        {
            BootstrapServers = options.BootstrapServers,
            ClientId = options.ClientId,
            // EnableIdempotence guarantees no duplicates inside a producer session — cheap and
            // matches the activity-is-idempotent guarantee the engine already expects.
            EnableIdempotence = true,
            Acks = Acks.All
        };
        _producer = new ProducerBuilder<string, string>(config).Build();
    }

    public async Task PublishAsync(
        string topic,
        string key,
        IReadOnlyDictionary<string, object> payload,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(payload);

        var json = JsonSerializer.Serialize(payload, WorkflowJson.Options);
        var msg = new Message<string, string> { Key = key, Value = json };

        if (headers is { Count: > 0 })
        {
            msg.Headers = new Headers();
            foreach (var (k, v) in headers)
                msg.Headers.Add(k, Encoding.UTF8.GetBytes(v));
        }

        await _producer.ProduceAsync(topic, msg, cancellationToken);
    }

    public void Dispose()
    {
        _producer.Flush(TimeSpan.FromSeconds(5));
        _producer.Dispose();
    }
}
