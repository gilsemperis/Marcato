using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Marcato.WorkflowNet.Kafka;

/// <summary>
/// Outbound message publisher activities resolve from <see cref="IActivityContext.ServiceProvider"/>.
/// Decoupled from any specific transport so the same activity code works whether the host wires
/// the Kafka implementation (production) or an in-memory fake (tests).
///
/// Payload is a token-data-shaped dictionary; the publisher serializes it with the shared
/// <see cref="WorkflowJson.Options"/> so primitive types round-trip cleanly on the consumer side.
/// </summary>
public interface IMessagePublisher
{
    /// <summary>
    /// Publish <paramref name="payload"/> to <paramref name="topic"/>, keyed by
    /// <paramref name="key"/> so all messages for the same workflow instance land on the same
    /// partition (preserves per-instance order on the consumer).
    /// </summary>
    Task PublishAsync(
        string topic,
        string key,
        IReadOnlyDictionary<string, object> payload,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default);
}
