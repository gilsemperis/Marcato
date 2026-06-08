using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Marcato.WorkflowNet;

/// <summary>
/// Base record for all workflow execution events.
/// Events are published by WorkflowEngine and consumed by IWorkflowEventLog implementations.
/// The ordered sequence of events for an instance is the authoritative audit trail and
/// the source of truth for recovery — replaying completed events reconstructs the marking.
///
/// The [JsonPolymorphic] / [JsonDerivedType] registration lets a durable event store
/// (e.g. <c>PostgresWorkflowEventLog</c>) serialize the concrete event type into a single
/// <c>event_json</c> column and reconstruct it on load. The <c>$kind</c> discriminator stays
/// human-readable in Postgres rows for ops/inspection. Adding a new event subtype is a
/// two-line change: declare the record and register it here.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$kind")]
[JsonDerivedType(typeof(WorkflowStartedEvent),         "workflow-started")]
[JsonDerivedType(typeof(WorkflowCompletedEvent),       "workflow-completed")]
[JsonDerivedType(typeof(WorkflowFailedEvent),          "workflow-failed")]
[JsonDerivedType(typeof(TransitionStartedEvent),       "transition-started")]
[JsonDerivedType(typeof(TransitionCompletedEvent),     "transition-completed")]
[JsonDerivedType(typeof(TransitionFailedEvent),        "transition-failed")]
[JsonDerivedType(typeof(CompensationStartedEvent),     "compensation-started")]
[JsonDerivedType(typeof(CompensatedEvent),             "compensated")]
[JsonDerivedType(typeof(CompensationFailedEvent),      "compensation-failed")]
[JsonDerivedType(typeof(RecoveryPointEnteredEvent),    "recovery-point-entered")]
[JsonDerivedType(typeof(RecoveryPointExitedEvent),     "recovery-point-exited")]
[JsonDerivedType(typeof(RecoveryPointRolledBackEvent), "recovery-point-rolled-back")]
[JsonDerivedType(typeof(RecoveryPointEscalatedEvent),  "recovery-point-escalated")]
[JsonDerivedType(typeof(WorkflowSuspendedEvent),       "workflow-suspended")]
[JsonDerivedType(typeof(WorkflowResumedEvent),         "workflow-resumed")]
[JsonDerivedType(typeof(WaitTimedOutEvent),            "wait-timed-out")]
[JsonDerivedType(typeof(WorkflowCancellationRequestedEvent), "workflow-cancellation-requested")]
[JsonDerivedType(typeof(WorkflowCancelledEvent),       "workflow-cancelled")]
public abstract record WorkflowEvent
{
    public required string WorkflowInstanceId { get; init; }
    public required string WorkflowName { get; init; }
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// Monotonically increasing position within the instance event log.
    /// Assigned by the event store on append.
    /// </summary>
    public long SequenceNumber { get; init; }
}

/// <summary>Published when a new workflow instance is created and the initial token is placed.</summary>
public record WorkflowStartedEvent : WorkflowEvent
{
    public required IReadOnlyDictionary<string, object> InitialData { get; init; }
}

/// <summary>Published when all steps have completed and the token has reached the sink place.</summary>
public record WorkflowCompletedEvent : WorkflowEvent
{
    public TimeSpan TotalDuration { get; init; }
}

/// <summary>Published when the workflow terminates due to an unhandled activity exception or deadlock.</summary>
public record WorkflowFailedEvent : WorkflowEvent
{
    public required string ErrorMessage { get; init; }
    public string? ErrorType { get; init; }
}

/// <summary>
/// Published when the engine begins honouring a control-plane cancellation, before any compensation.
/// Marks the deliberate stop in the audit trail (distinct from a failure).
/// </summary>
public record WorkflowCancellationRequestedEvent : WorkflowEvent
{
    /// <summary>Caller-supplied reason for the cancellation (may be empty).</summary>
    public required string Reason { get; init; }

    /// <summary>Whether completed activities will be compensated (false = hard kill).</summary>
    public bool Compensate { get; init; }
}

/// <summary>
/// Published when a cancelled instance reaches its terminal <c>Cancelled</c> state, after any
/// compensation pass. The closing bookend of the cancellation sequence.
/// </summary>
public record WorkflowCancelledEvent : WorkflowEvent
{
    /// <summary>Caller-supplied reason for the cancellation (may be empty).</summary>
    public required string Reason { get; init; }

    /// <summary>True if at least one compensator ran during the cancellation.</summary>
    public bool Compensated { get; init; }
}

/// <summary>
/// Published immediately before an activity's Execute() is called.
/// On recovery, a TransitionStarted with no matching TransitionCompleted identifies
/// the crash point. Because activities are idempotent the transition can be safely re-fired.
/// </summary>
public record TransitionStartedEvent : WorkflowEvent
{
    public required string TransitionId { get; init; }
    public required string ActivityId { get; init; }
    public required string ActivityType { get; init; }
    public required IReadOnlyDictionary<string, object> InputData { get; init; }
}

/// <summary>Published after an activity's Execute() returns successfully and output tokens are placed.</summary>
public record TransitionCompletedEvent : WorkflowEvent
{
    public required string TransitionId { get; init; }
    public required string ActivityId { get; init; }
    public required string ActivityType { get; init; }
    public required IReadOnlyDictionary<string, object> OutputData { get; init; }
    public TimeSpan Duration { get; init; }
}

/// <summary>Published when an activity's Execute() throws. The engine then begins compensation.</summary>
public record TransitionFailedEvent : WorkflowEvent
{
    public required string TransitionId { get; init; }
    public required string ActivityId { get; init; }
    public required string ActivityType { get; init; }
    public required string ErrorMessage { get; init; }
    public string? ErrorType { get; init; }
    public TimeSpan Duration { get; init; }
}

/// <summary>
/// Published when the engine begins compensating after an unhandled activity failure.
/// Marks the start of the backward (undo) pass over the event log.
/// </summary>
public record CompensationStartedEvent : WorkflowEvent
{
    /// <summary>Identity of the activity whose failure triggered compensation.</summary>
    public required string FailedActivityId { get; init; }
    public required string FailedTransitionId { get; init; }
    public required string ErrorMessage { get; init; }
    public string? ErrorType { get; init; }
}

/// <summary>Published after a single activity's Compensate() returns successfully.</summary>
public record CompensatedEvent : WorkflowEvent
{
    public required string TransitionId { get; init; }
    public required string ActivityId { get; init; }
    public required string ActivityType { get; init; }
}

/// <summary>
/// Published when a compensator itself throws. Compensation halts and the instance
/// is left in CompensationFailed status for manual intervention.
/// </summary>
public record CompensationFailedEvent : WorkflowEvent
{
    public required string TransitionId { get; init; }
    public required string ActivityId { get; init; }
    public required string ActivityType { get; init; }
    public required string ErrorMessage { get; init; }
    public string? ErrorType { get; init; }
}

// ─── Recovery-point bracket events ───────────────────────────────────────────
// These bracket the active recovery scopes over the log. The innermost unmatched
// RecoveryPointEntered is the rollback anchor; a clean exit emits RecoveryPointExited.

/// <summary>
/// Published when a recovery scope is entered and the engine has captured its entry snapshot.
/// EntrySequence is the log position the snapshot covers — the bound rollback compensates back to.
/// </summary>
public record RecoveryPointEnteredEvent : WorkflowEvent
{
    public required string ScopeId { get; init; }
    public long EntrySequence { get; init; }
}

/// <summary>Published when a recovery scope is exited cleanly and its frame is popped.</summary>
public record RecoveryPointExitedEvent : WorkflowEvent
{
    public required string ScopeId { get; init; }
}

/// <summary>
/// Published when a failure inside a recovery scope is handled by rolling back to its entry
/// snapshot (marking repaired, in-scope effects compensated) and resuming the scope body.
/// </summary>
public record RecoveryPointRolledBackEvent : WorkflowEvent
{
    public required string ScopeId { get; init; }
    public required string FailedActivityId { get; init; }

    /// <summary>1-based number of the resume attempt this rollback begins.</summary>
    public int AttemptNumber { get; init; }

    /// <summary>Resume attempts still allowed after this one.</summary>
    public int RemainingRetries { get; init; }

    /// <summary>Backoff delay (ms) the policy waited before this attempt.</summary>
    public long BackoffMs { get; init; }

    public required string ErrorMessage { get; init; }
    public string? ErrorType { get; init; }
}

/// <summary>
/// Published when a recovery scope has exhausted its retry budget and the failure is escalated
/// to the enclosing scope (or to a total abort if this was the outermost scope).
/// </summary>
public record RecoveryPointEscalatedEvent : WorkflowEvent
{
    public required string ScopeId { get; init; }
    public required string FailedActivityId { get; init; }
    public required string ErrorMessage { get; init; }
    public string? ErrorType { get; init; }
}

// ─── Message-wait / suspension events ────────────────────────────────────────
// Published when an instance parks on a message-wait transition (no auto-fire-eligible
// transitions remain). One event per waiting transition so the log captures every
// registered correlation. The engine reconstitutes the instance on Resume() and fires
// the matched transition, then publishes WorkflowResumedEvent.

/// <summary>
/// Published when the instance parks on a message-wait transition.
/// The instance is snapshotted and its correlation registered; it will be
/// reconstituted by engine.Resume() when a matching message arrives.
/// </summary>
public record WorkflowSuspendedEvent : WorkflowEvent
{
    /// <summary>Id of the transition the instance is waiting on.</summary>
    public required string WaitingTransitionId { get; init; }

    /// <summary>The message type the transition is listening for (empty for a pure timed wait).</summary>
    public required string MessageType { get; init; }

    /// <summary>
    /// The correlation value read from the parked token's CorrelationKey field (empty for a pure
    /// timed wait). Used with MessageType to look up this instance in the correlation store.
    /// </summary>
    public required string CorrelationValue { get; init; }

    /// <summary>
    /// Absolute UTC instant this wait times out at, or null if it has no deadline. Recorded so an
    /// external scheduler can fire <see cref="WorkflowEngine.ExpireWait"/> when it elapses.
    /// </summary>
    public DateTimeOffset? Deadline { get; init; }
}

/// <summary>
/// Published at the start of Resume(), after the correlation is consumed and before
/// the matched message transition fires.
/// </summary>
public record WorkflowResumedEvent : WorkflowEvent
{
    public required string MessageType { get; init; }
    public required string CorrelationValue { get; init; }
}

/// <summary>
/// Published when a timed wait's deadline elapses and the engine fires its timed transition
/// (the timeout branch of a message/timeout race), before stepping the instance forward.
/// </summary>
public record WaitTimedOutEvent : WorkflowEvent
{
    /// <summary>Id of the TimedTransition that fired.</summary>
    public required string TransitionId { get; init; }

    /// <summary>The deadline that elapsed.</summary>
    public DateTimeOffset DueUtc { get; init; }
}
