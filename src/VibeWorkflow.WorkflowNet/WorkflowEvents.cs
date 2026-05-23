using System;
using System.Collections.Generic;

namespace VibeWorkflow.WorkflowNet;

/// <summary>
/// Base record for all workflow execution events.
/// Events are published by WorkflowEngine and consumed by IWorkflowEventStore implementations.
/// The ordered sequence of events for an instance is the authoritative audit trail and
/// the source of truth for recovery — replaying completed events reconstructs the marking.
/// </summary>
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
