using System;

namespace Marcato.WorkflowNet;

/// <summary>
/// Describes the unhandled activity failure that triggered compensation.
/// Passed to each <see cref="Activity.Compensate"/> call so a compensator can adapt
/// its undo to the cause (for example, skip work that the failure already prevented).
/// </summary>
public sealed record WorkflowError
{
    public required string WorkflowInstanceId { get; init; }

    /// <summary>Transition whose activity threw. Empty when the cause is a cancellation, not a failure.</summary>
    public required string FailedTransitionId { get; init; }

    /// <summary>Id of the activity that threw. Empty when the cause is a cancellation.</summary>
    public required string FailedActivityId { get; init; }

    /// <summary>Runtime type name of the activity that threw. Empty when the cause is a cancellation.</summary>
    public required string FailedActivityType { get; init; }

    /// <summary>
    /// The original exception thrown by the failing activity. For a cancellation, an
    /// <see cref="OperationCanceledException"/> carrying the cancellation reason.
    /// </summary>
    public required Exception Exception { get; init; }

    /// <summary>
    /// Why compensation is running. <see cref="WorkflowErrorKind.ActivityFailure"/> for an unhandled
    /// activity exception (the default — existing behaviour); <see cref="WorkflowErrorKind.Cancelled"/>
    /// when the engine is unwinding a deliberately cancelled instance. A compensator can branch on
    /// this to adapt its undo (e.g. suppress an alert it would raise on a real failure).
    /// </summary>
    public WorkflowErrorKind Kind { get; init; } = WorkflowErrorKind.ActivityFailure;
}

/// <summary>Distinguishes the cause that triggered a compensation pass.</summary>
public enum WorkflowErrorKind
{
    /// <summary>An activity's Execute() threw (or a per-step timeout fired).</summary>
    ActivityFailure,

    /// <summary>The instance was deliberately cancelled via the control plane.</summary>
    Cancelled
}

/// <summary>
/// Thrown by the engine when an activity's Execute() fails, carrying the identity of the
/// failing transition so the failure can be turned into a <see cref="WorkflowError"/>.
/// The original activity exception is preserved as <see cref="Exception.InnerException"/>.
/// </summary>
public sealed class ActivityFailureException : Exception
{
    public string TransitionId { get; }
    public string ActivityId { get; }
    public string ActivityType { get; }

    public ActivityFailureException(string transitionId, string activityId, string activityType, Exception inner)
        : base(inner.Message, inner)
    {
        TransitionId = transitionId;
        ActivityId = activityId;
        ActivityType = activityType;
    }
}
