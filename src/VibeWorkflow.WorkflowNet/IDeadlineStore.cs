using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// Tracks the deadlines of parked timed-wait transitions so an external scheduler can fire
/// <see cref="WorkflowEngine.ExpireWait"/> when one elapses. Keyed by (instanceId, transitionId)
/// — a deadline belongs to a specific timed transition in a specific instance.
///
/// The engine has no internal scheduler; it only records deadlines here at park and consumes them
/// on expiry. A host wires a scheduler (cron, delay queue, a poll loop over
/// <see cref="DueBeforeAsync"/>) that calls <c>ExpireWait</c> for each due entry.
///
/// Access pattern is a time-ordered scan (<see cref="DueBeforeAsync"/>), unlike the exact-key
/// lookup of <see cref="ICorrelationStore"/> — hence a separate interface. A single backing store
/// (SQL/Redis) may implement both.
///
/// Implementations:
///   - InMemoryDeadlineStore — tests and single-process use; lost on process exit
///   - NullDeadlineStore      — default; records nothing, so timeouts never fire
/// </summary>
public interface IDeadlineStore
{
    /// <summary>
    /// Record that the timed transition <paramref name="transitionId"/> in
    /// <paramref name="instanceId"/> fires at <paramref name="dueUtc"/>. Overwrites any prior entry
    /// for the same key (the engine only registers when none exists, to anchor across re-parks).
    /// </summary>
    Task RegisterAsync(string instanceId, string transitionId, DateTimeOffset dueUtc,
        CancellationToken cancellationToken = default);

    /// <summary>The recorded deadline for (instanceId, transitionId), or null if none is registered.</summary>
    Task<DateTimeOffset?> GetAsync(string instanceId, string transitionId,
        CancellationToken cancellationToken = default);

    /// <summary>Remove the deadline for (instanceId, transitionId). No-op if absent.</summary>
    Task RemoveAsync(string instanceId, string transitionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// All deadlines due at or before <paramref name="asOfUtc"/> — what a scheduler polls to find
    /// timeouts to fire.
    /// </summary>
    Task<IReadOnlyList<DueDeadline>> DueBeforeAsync(DateTimeOffset asOfUtc,
        CancellationToken cancellationToken = default);
}

/// <summary>A registered deadline that is due to fire.</summary>
public sealed record DueDeadline(string InstanceId, string TransitionId, DateTimeOffset DueUtc);

/// <summary>
/// Thread-safe in-memory deadline store. Suitable for tests and single-process scenarios;
/// registrations are lost when the process exits.
/// </summary>
public sealed class InMemoryDeadlineStore : IDeadlineStore
{
    private readonly Dictionary<(string Instance, string Transition), DateTimeOffset> _store = new();
    private readonly object _lock = new();

    public Task RegisterAsync(string instanceId, string transitionId, DateTimeOffset dueUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_lock) _store[(instanceId, transitionId)] = dueUtc;
        return Task.CompletedTask;
    }

    public Task<DateTimeOffset?> GetAsync(string instanceId, string transitionId,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
            return Task.FromResult(
                _store.TryGetValue((instanceId, transitionId), out var due) ? due : (DateTimeOffset?)null);
    }

    public Task RemoveAsync(string instanceId, string transitionId,
        CancellationToken cancellationToken = default)
    {
        lock (_lock) _store.Remove((instanceId, transitionId));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DueDeadline>> DueBeforeAsync(DateTimeOffset asOfUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            IReadOnlyList<DueDeadline> due = _store
                .Where(kvp => kvp.Value <= asOfUtc)
                .Select(kvp => new DueDeadline(kvp.Key.Instance, kvp.Key.Transition, kvp.Value))
                .ToList();
            return Task.FromResult(due);
        }
    }
}

/// <summary>
/// No-op deadline store. Records nothing, so timed waits never fire (the instance simply waits for
/// its message, if any). Default when deadline support is not configured.
/// </summary>
public sealed class NullDeadlineStore : IDeadlineStore
{
    public static readonly NullDeadlineStore Instance = new();

    public Task RegisterAsync(string instanceId, string transitionId, DateTimeOffset dueUtc,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<DateTimeOffset?> GetAsync(string instanceId, string transitionId,
        CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);

    public Task RemoveAsync(string instanceId, string transitionId,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<DueDeadline>> DueBeforeAsync(DateTimeOffset asOfUtc,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<DueDeadline>>(Array.Empty<DueDeadline>());
}
