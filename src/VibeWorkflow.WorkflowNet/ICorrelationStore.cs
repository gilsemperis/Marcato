using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// Maps (messageType, correlationValue) pairs to the workflow instance id that is
/// parked waiting for that message. Called by the engine at park time (RegisterAsync)
/// and at resume time (ResolveAsync / RemoveAsync).
///
/// The correlation value is whatever the workflow author chose to embed in the outbound
/// message and extract from the inbound reply — e.g. a plus-address instance id, a
/// provider-assigned Message-ID, or a custom reference token.
///
/// Implementations:
///   - InMemoryCorrelationStore  — tests and single-process use; lost on process exit
///   - NullCorrelationStore      — default; makes Resume a no-op (no-persistence mode)
///   - (user-provided)           — Redis, SQL, or any durable KV store for production
/// </summary>
public interface ICorrelationStore
{
    /// <summary>
    /// Record that <paramref name="instanceId"/> is waiting for a message of
    /// <paramref name="messageType"/> whose correlation value matches
    /// <paramref name="correlationValue"/>. Overwrites any prior registration for the
    /// same key (idempotent on retry from a re-armed wait).
    /// </summary>
    Task RegisterAsync(string messageType, string correlationValue, string instanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Return the instance id registered for (<paramref name="messageType"/>,
    /// <paramref name="correlationValue"/>), or null if none is registered.
    /// </summary>
    Task<string?> ResolveAsync(string messageType, string correlationValue,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Remove the registration for (<paramref name="messageType"/>,
    /// <paramref name="correlationValue"/>). No-op if the key does not exist.
    /// </summary>
    Task RemoveAsync(string messageType, string correlationValue,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Thread-safe in-memory correlation store. Suitable for tests and single-process
/// scenarios; registrations are lost when the process exits.
/// </summary>
public sealed class InMemoryCorrelationStore : ICorrelationStore
{
    private readonly Dictionary<(string, string), string> _store = new();
    private readonly object _lock = new();

    public Task RegisterAsync(string messageType, string correlationValue, string instanceId,
        CancellationToken cancellationToken = default)
    {
        lock (_lock) _store[(messageType, correlationValue)] = instanceId;
        return Task.CompletedTask;
    }

    public Task<string?> ResolveAsync(string messageType, string correlationValue,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
            return Task.FromResult(
                _store.TryGetValue((messageType, correlationValue), out var id) ? id : null);
    }

    public Task RemoveAsync(string messageType, string correlationValue,
        CancellationToken cancellationToken = default)
    {
        lock (_lock) _store.Remove((messageType, correlationValue));
        return Task.CompletedTask;
    }
}

/// <summary>
/// No-op correlation store. Resume() will always find nothing and return null.
/// Use when message-wait suspension is not required.
/// </summary>
public sealed class NullCorrelationStore : ICorrelationStore
{
    public static readonly NullCorrelationStore Instance = new();

    public Task RegisterAsync(string messageType, string correlationValue, string instanceId,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<string?> ResolveAsync(string messageType, string correlationValue,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    public Task RemoveAsync(string messageType, string correlationValue,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
}
