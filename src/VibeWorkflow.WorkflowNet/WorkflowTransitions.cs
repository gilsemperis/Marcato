using System;
using VibeWorkflow.PetriNet;

namespace VibeWorkflow.WorkflowNet;

// ─── Workflow-orchestration transition kinds ─────────────────────────────────
//
// These specialize the formal Petri-net Transition with orchestration semantics — waiting for
// an external message, a user action, a timer, or a nested workflow. They live in the WorkflowNet
// layer (not the PetriNet core) because their behaviour is interpreted by the WorkflowEngine, not
// by the formal net. The core stays pure: a transition is either abstract or AutomaticTransition.

/// <summary>
/// Per-instance runtime information a triggered transition consults to decide whether it may fire
/// and what extra input it contributes. Supplied by the engine on each firing decision so that
/// transition kinds can specialize behaviour without the engine type-querying them (and without
/// the transition definition — which is shared across instances — holding per-instance state).
/// </summary>
public interface ITransitionFiringContext
{
    /// <summary>
    /// Data delivered to this transition out-of-band (e.g. an external message payload staged
    /// by the engine before stepping), or null if none has been delivered.
    /// </summary>
    TokenData? DeliveredData { get; }
}

/// <summary>
/// Describes the correlated external message a transition is waiting for: the message type and
/// the correlation value read from the transition's resting token. The engine registers this so
/// an inbound message can later be matched back to the parked instance.
/// </summary>
public sealed record CorrelatedWait(string MessageType, string CorrelationValue);

/// <summary>
/// Capability implemented by transition kinds whose firing is gated on an external trigger.
/// The engine dispatches through this interface instead of type-querying concrete kinds, so a
/// new triggered kind needs no engine changes — it just implements this.
/// </summary>
public interface ITriggeredTransition
{
    /// <summary>
    /// Whether the engine may fire this transition as part of normal stepping, given the current
    /// firing context. Distinct from <see cref="Transition.IsEnabled"/> (purely token-based): an
    /// enabled transition that waits for an external trigger is not auto-fire-eligible until the
    /// trigger arrives, and the engine parks on it.
    ///
    /// Default: fires once a trigger has been delivered (a payload staged by the engine). Both the
    /// message and timer kinds share this — a message delivery and a fired timer are both "a
    /// trigger arrived." Override only for a kind with different gating.
    /// </summary>
    bool CanAutoFire(ITransitionFiringContext context) => context.DeliveredData is not null;

    /// <summary>
    /// Contribute extra input data to the merged token data just before the guard check and
    /// reservation — e.g. fold in a delivered message payload so the activity sees it on its
    /// incoming token. Default: no-op.
    /// </summary>
    void AugmentInputData(ITransitionFiringContext context, TokenData mergedInputData) { }

    /// <summary>
    /// If this transition is waiting on a correlated external message, describe it (message type
    /// plus the correlation value extracted from its <paramref name="restingToken"/>) so the
    /// engine can register and later match the message. Default: null (not a message wait).
    /// </summary>
    CorrelatedWait? AwaitedMessage(TokenData? restingToken) => null;

    /// <summary>
    /// If this transition is waiting on a deadline, return the absolute UTC instant it fires at,
    /// given <paramref name="nowUtc"/> (for resolving a relative delay). The engine records this so
    /// an external scheduler can fire <c>ExpireWait</c> when it elapses. Default: null (not a
    /// deadline wait). The engine anchors the value at first park, so it is stable across re-parks.
    /// </summary>
    DateTimeOffset? AwaitedDeadline(TokenData? restingToken, DateTimeOffset nowUtc) => null;
}

/// <summary>
/// Message transition — waits for an external message/event.
///
/// Not auto-fire-eligible until a message has been delivered (the engine parks on it otherwise);
/// folds the delivered payload into its input data; and reports the correlated message it awaits
/// so the engine can register the wait.
/// </summary>
public class MessageTransition : Transition, ITriggeredTransition
{
    /// <summary>Type of message to wait for.</summary>
    public string MessageType { get; set; } = string.Empty;

    /// <summary>Correlation key (a token-data field name) used to match incoming messages.</summary>
    public string? CorrelationKey { get; set; }

    // CanAutoFire and AwaitedDeadline use the interface defaults (fires when a trigger is
    // delivered; not a deadline wait).

    /// <inheritdoc />
    public void AugmentInputData(ITransitionFiringContext context, TokenData mergedInputData)
    {
        if (context.DeliveredData is { } payload)
            foreach (var key in payload.Keys)
                mergedInputData.SetValue(key, payload.GetValue<object>(key));
    }

    /// <inheritdoc />
    public CorrelatedWait? AwaitedMessage(TokenData? restingToken)
    {
        var correlationValue = string.Empty;
        if (!string.IsNullOrEmpty(CorrelationKey)
            && restingToken != null
            && restingToken.HasValue(CorrelationKey))
        {
            correlationValue = restingToken.GetValue<object>(CorrelationKey)?.ToString() ?? string.Empty;
        }
        return new CorrelatedWait(MessageType, correlationValue);
    }
}

/// <summary>
/// Manual transition — requires explicit user action. Today this is metadata only; when the
/// human-task trigger is wired it will implement <see cref="ITriggeredTransition"/>.
/// </summary>
public class ManualTransition : Transition
{
    /// <summary>Required role/permission to execute this transition.</summary>
    public string? RequiredRole { get; set; }
}

/// <summary>
/// Timed transition — fires when its deadline elapses.
///
/// Not auto-fire-eligible until the engine stages a timer trigger (via <c>ExpireWait</c>), so the
/// instance parks on it. It reports its absolute deadline so an external scheduler knows when to
/// fire <c>ExpireWait</c>; the engine never evaluates the clock during stepping.
/// </summary>
public class TimedTransition : Transition, ITriggeredTransition
{
    /// <summary>Delay before the transition fires, measured from when the wait is first armed.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>Absolute time the transition fires at. Takes precedence over <see cref="Delay"/>.</summary>
    public DateTimeOffset? ScheduledTime { get; set; }

    // CanAutoFire and AugmentInputData use the interface defaults (fires when the timer trigger is
    // delivered; no extra input). AwaitedMessage is null (not a message wait).

    /// <inheritdoc />
    public DateTimeOffset? AwaitedDeadline(TokenData? restingToken, DateTimeOffset nowUtc)
        => ScheduledTime ?? (Delay > TimeSpan.Zero ? nowUtc + Delay : (DateTimeOffset?)null);
}

/// <summary>
/// Sub-workflow transition — executes a nested workflow.
/// </summary>
public class SubWorkflowTransition : Transition
{
    /// <summary>ID of the sub-workflow to execute.</summary>
    public string SubWorkflowId { get; set; } = string.Empty;

    /// <summary>Whether to wait for sub-workflow completion.</summary>
    public bool WaitForCompletion { get; set; } = true;
}
